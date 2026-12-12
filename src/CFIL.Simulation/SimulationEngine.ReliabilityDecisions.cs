using CFIL.Domain;

namespace CFIL.Simulation;

public sealed partial class SimulationEngine
{
    private const string ReliabilityReplanTrigger = "INFRASTRUCTURE_RELIABILITY_CHANGED";
    private readonly BaySelectionMode baySelection;
    private readonly bool reliabilityReplanning;
    private readonly IInfrastructureReliabilityRead? reliabilityRead;
    private Dictionary<(string Park, string Port), ConnectorReliability> connectorStates = [];
    private readonly Dictionary<(string Park, string Port), ConnectorReliability> outstandingFaults = [];
    private readonly Dictionary<string, PendingReliabilityReplan> reliabilityReplans = new(StringComparer.Ordinal);

    private sealed record PortChange(string PortId, string Kind, string PreviousState, string State, string[] SourceReferences);
    private sealed record ReliabilityChange(string ParkId, long EvidenceCutoff, long EvidenceRevision, PortChange[] Ports);
    private sealed record PendingReliabilityReplan(string? ChargingDecisionId, ReliabilityChange Change);

    private async Task<bool> TryAvoidSuspectBeforeHandshake(Vehicle vehicle, ChargingParkState park,
        InfrastructureVisit visit, InfrastructureAttempt attempt, string reason, CancellationToken ct)
    {
        if (baySelection != BaySelectionMode.RELIABILITY_AWARE || vehicle.Definition.Kind != VehicleKind.Truck ||
            scenario.Infrastructure?.Recovery is not { } options) return false;

        // A qualified observation can arrive after bay reservation or while the
        // truck is preparing. The same recovery planner must confirm a feasible
        // alternative before changing course at either boundary.
        var frame = await reliabilityRead!.GetFrameAsync(TimeMs, ct);
        ReliabilitySignals.RequireAsOf(frame, TimeMs);
        var state = ReliabilitySignals.ConnectorStates(frame).GetValueOrDefault((park.Definition.Id, attempt.Access.Port.Id));
        if (ReliabilitySignals.FailureLevel(state) == 0) return false;

        return await PlanRecovery(vehicle, park, visit, attempt, options, RecoveryReserve(vehicle), ct,
            prospectiveReason: reason, prospectiveFrame: frame) is not null;
    }

    private async Task<ConnectorAccess?> SelectInfrastructureBay(Vehicle vehicle, ChargingParkState park, CancellationToken ct)
    {
        var assignable = park.Access.Where(a => park.CanUseAccess(vehicle, a)).ToArray();
        if (assignable.Length == 0) return null;

        var parkId = park.Definition.Id;
        ReliabilityFrame? frame = null;
        BayRanking ranking;
        if (baySelection == BaySelectionMode.CONNECTOR_ORACLE)
        {
            // Truth stays inside the physics engine. The comparison receives
            // only the candidate's current state, evaluated on this tick.
            ranking = ReliabilityAwareBaySelector.Select(vehicle.Definition, assignable, a =>
            {
                var failed = scenario.Infrastructure!.Faults.Any(f => ActivePhysicalFault(f, parkId, a.Port));
                return new(failed ? "ORACLE_UNUSABLE_NOW" : "ORACLE_USABLE_NOW", failed, null, []);
            });
        }
        else
        {
            frame = await reliabilityRead!.GetFrameAsync(TimeMs, ct);
            ReliabilitySignals.RequireAsOf(frame, TimeMs);
            var states = ReliabilitySignals.ConnectorStates(frame);
            ranking = ReliabilityAwareBaySelector.Select(vehicle.Definition, assignable,
                a => BayReliabilityEvidence.From(states[(parkId, a.Port.Id)]));
        }
        // The serialized engine step holds capacity during this decision.
        // ReserveInfrastructureBay still owns the actual reservation and move.
        await EmitVehicle("InfrastructureBayRanked", vehicle, new { parkId, mode = baySelection,
            evidenceCutoff = TimeMs, evidenceRevision = frame?.Watermark, visitId = infrastructureVisits[vehicle.Id].Id,
            legacyBayId = assignable[0].Bay.Id, legacyPortId = assignable[0].Port.Id,
            selectedBayId = ranking.Selected.Bay.Id, selectedPortId = ranking.Selected.Port.Id,
            ranking.Candidates }, ct);
        return ranking.Selected;
    }

    private async Task QueueReliabilityReplans(CancellationToken ct)
    {
        var frame = await reliabilityRead!.PollFrameAsync(TimeMs, ct);
        if (frame is null) return;
        ReliabilitySignals.RequireAsOf(frame, TimeMs);
        var current = ReliabilitySignals.ConnectorStates(frame);
        var changes = new Dictionary<string, List<PortChange>>(StringComparer.Ordinal);
        foreach (var (key, state) in current)
        {
            var previous = connectorStates.GetValueOrDefault(key);
            // Stale data retires the actionable alert, but a later confirmed
            // success can still close the known failure episode.
            var comparison = state.InferredState == "HEALTHY" && outstandingFaults.TryGetValue(key, out var lastFailure)
                ? lastFailure : previous;
            var kind = ReliabilitySignals.Transition(comparison, state);
            if (ReliabilitySignals.FailureLevel(state) > 0) outstandingFaults[key] = state;
            if (kind is null) continue;
            if (kind == "CONFIRMED_RECOVERY") outstandingFaults.Remove(key);
            if (!changes.TryGetValue(key.Park, out var ports)) changes.Add(key.Park, ports = []);
            ports.Add(new(key.Port, kind, previous?.InferredState ?? "UNKNOWN", state.InferredState, state.SourceReferences));
        }
        connectorStates = current;
        foreach (var (parkId, ports) in changes)
        {
            var change = new ReliabilityChange(parkId, TimeMs, frame.Watermark, ports.ToArray());
            await Emit("InfrastructureReliabilityChanged", parkId, change, ct);
            var park = Parks.Single(p => p.Definition.Id == parkId);
            foreach (var truck in Vehicles.Values.Where(v => v.Definition.Kind == VehicleKind.Truck &&
                v.Status == VehicleStatus.ApproachingPark && v.ParkId == parkId))
            {
                var compatible = park.CompatibleAccess(truck.Definition).Where(park.ReportedAccessible)
                    .Select(a => a.Port.Id).ToHashSet(StringComparer.Ordinal);
                var relevant = ports.Where(p => compatible.Contains(p.PortId)).ToArray();
                if (relevant.Length > 0) reliabilityReplans[truck.Id] = new(truck.DecisionId, change with { Ports = relevant });
            }
        }
    }

    private async Task<bool> TryReliabilityReplan(Vehicle vehicle, CancellationToken ct)
    {
        if (!reliabilityReplans.TryGetValue(vehicle.Id, out var pending)) return false;
        var change = pending.Change;
        if (vehicle.Status != VehicleStatus.ApproachingPark || vehicle.ParkId != change.ParkId ||
            vehicle.DecisionId != pending.ChargingDecisionId || !change.Ports.Any(p => IsStillRelevant(change.ParkId, p)))
        {
            // An intervening ordinary replan, arrival, or stale alert supersedes
            // the queued work. Fresh information targets only existing intents.
            reliabilityReplans.Remove(vehicle.Id);
            return false;
        }
        var onHighway = vehicle.EdgeId.StartsWith('H');
        if (!onHighway && !vehicle.EdgeId.StartsWith("PARK-", StringComparison.Ordinal)) return false;
        var park = Parks.Single(p => p.Definition.Id == change.ParkId);
        var block = onHighway ? planner!.ReliabilityReplanBlock(vehicle, park, TimeMs) : "PAST_PARK_EXIT";
        if (block == "COOLDOWN") return false;
        reliabilityReplans.Remove(vehicle.Id);
        await EmitVehicle("InfrastructureReplanEvaluated", vehicle, new { pending.ChargingDecisionId, change,
            reason = block ?? "REASSESS", vehicle.EdgeId, vehicle.Battery.EnergyKwh,
            distanceToExitM = (park.Definition.PositionKm - vehicle.PositionKm) * 1000,
            commitmentDistanceM = planner!.Options.CommitmentDistanceM }, ct);
        if (block is not null) return false;
        await Decide(vehicle, ct, ReliabilityReplanTrigger);
        return true;
    }

    private bool IsStillRelevant(string parkId, PortChange change)
    {
        var current = connectorStates[(parkId, change.PortId)];
        return change.Kind == "CONFIRMED_RECOVERY" ? current.InferredState == "HEALTHY" :
            ReliabilitySignals.FailureLevel(current) > 0;
    }
}
