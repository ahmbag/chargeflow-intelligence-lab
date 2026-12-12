using System.Security.Cryptography;
using System.Text;
using CFIL.Domain;

namespace CFIL.Simulation;

public sealed partial class SimulationEngine
{
    private sealed class InfrastructureVisit(string id)
    {
        public string Id { get; } = id;
        public int Attempts { get; set; }
        public HashSet<string> TriedPorts { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FaultedPorts { get; } = new(StringComparer.Ordinal);
        public InfrastructureAttempt? Current { get; set; }
        public ConnectorAccess? TransferTarget { get; set; }
        public long TransferStartedAt { get; set; }
        public bool UpgradeUsed { get; set; }
        public int Failures { get; set; }
        public bool CompletedCharge { get; set; }
    }

    private sealed class InfrastructureAttempt(string id, ConnectorAccess access, ChargingSession session, string? previous)
    {
        public string Id { get; } = id;
        public ConnectorAccess Access { get; } = access;
        public ChargingSession Session { get; } = session;
        public string? PreviousPortId { get; } = previous;
        public long? ArrivedAt { get; set; }
        public long? ReadyAt { get; set; }
        public int Ordinal { get; set; }
        public string? Terminal { get; set; }
        public bool EnergyReported { get; set; }
        public int PreparationSeconds { get; set; }
        public RecoveryProgress? Recovery { get; set; }
    }

    private readonly IInfrastructureObserver? infrastructureObserver;
    private readonly Dictionary<string, InfrastructureVisit> infrastructureVisits = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Park, string Port), int> attemptOrdinals = [];
    private long visitCount;
    private HashSet<long>? operatorBoundaries;

    private async Task UpdateOperatorReports(CancellationToken ct)
    {
        var config = scenario.Infrastructure!;
        operatorBoundaries ??= config.Reports.SelectMany(r => new[] { r.StartSeconds * 1000L, r.EndSeconds * 1000L }).ToHashSet();
        if (!operatorBoundaries.Contains(TimeMs)) return;
        foreach (var park in Parks)
        {
            var reported = config.Reports.Where(r => r.ParkId == park.Definition.Id &&
                r.StartSeconds * 1000L <= TimeMs && TimeMs < r.EndSeconds * 1000L).Select(r => r.PortId).ToHashSet();
            var changed = reported.Except(park.ReportedOutOfService).Concat(park.ReportedOutOfService.Except(reported))
                .Order(StringComparer.Ordinal).ToArray();
            foreach (var portId in changed)
            {
                var result = reported.Contains(portId) ? "OUT_OF_SERVICE" : "AVAILABLE";
                await Emit("InfrastructureOperatorReport", park.Definition.Id, new { portId, reportedState = result }, ct);
                if (infrastructureObserver is not null)
                    await infrastructureObserver.RecordAsync(new(new("REPORT", TimeMs, park.Definition.Id,
                        PortId: portId, Result: result, SourceSequence: sequence), 0, 0), ct);
            }
            park.ReportedOutOfService.Clear();
            park.ReportedOutOfService.UnionWith(reported);
        }
    }

    private Task InfrastructureActivity(string kind, Vehicle v, ChargingParkState park, InfrastructureVisit visit,
        InfrastructureAttempt? a, CancellationToken ct, string? result = null, double? energyKwh = null,
        string? paymentRoute = null) => infrastructureObserver?.RecordAsync(new(
            new(kind, TimeMs, park.Definition.Id, visit.Id, v.Id, v.Definition.Kind.ToString(), FailureProcedures.Profile(v.Definition),
                a?.Id, a?.Access.Port.Id, a?.Access.Bay.Id, a?.PreviousPortId, result, energyKwh, paymentRoute, sequence),
            v.DistanceM, v.ConsumedKwh, a?.PreparationSeconds ?? 0), ct) ?? Task.CompletedTask;

    private async Task StartInfrastructureVisit(Vehicle v, ChargingParkState park, CancellationToken ct)
    {
        var visit = new InfrastructureVisit($"{run.RunId}:visit:{++visitCount:D6}");
        infrastructureVisits.Add(v.Id, visit);
        await EmitVehicle("ChargingVisitStarted", v, new { visitId = visit.Id, v.ParkId }, ct);
        await InfrastructureActivity("VISIT_STARTED", v, park, visit, null, ct);
    }

    private InfrastructureAttempt StartInfrastructureAttempt(Vehicle v, ChargingParkState park, ConnectorAccess access,
        InfrastructureVisit visit, long reservedMs, string? previousPortId)
    {
        var session = new ChargingSession($"{run.RunId}:session:{sessions.Count + 1:D6}", v.Id, park.Definition.Id,
            access.Bay.Id, v.DecisionId!, v.QueueArrivalMs, reservedMs) { InfrastructurePort = access.Port };
        sessions.Add(session);
        activeSessions.Add(v.Id, session);
        var attempt = new InfrastructureAttempt($"{visit.Id}:connector:{++visit.Attempts:D2}", access, session, previousPortId);
        visit.Current = attempt;
        visit.TriedPorts.Add(access.Port.Id);
        v.BayId = access.Bay.Id;
        v.ConnectedAtMs = 0;
        return attempt;
    }

    private async Task ReserveInfrastructureBay(Vehicle v, ChargingParkState park, ConnectorAccess access, QueueEntry entry, CancellationToken ct)
    {
        if (!park.CanUseAccess(v, access)) throw new InvalidOperationException("Charging bay is no longer assignable.");
        var visit = infrastructureVisits[v.Id];
        park.BayOccupants.Add(access.Bay.Id, v.Id);
        park.ActivePorts.Add(access.Port.Id, v.Id);
        ReserveTrailerArea(v, park, access);
        v.Transition(VehicleStatus.Connecting);
        StartInfrastructureAttempt(v, park, access, visit, TimeMs, null);
        commands.Add(new("bay", v.Id, v.ParkId, access.Bay.Id));
        await EmitVehicle("VehicleStateObserved", v, new { state = "Connecting", v.ParkId, v.BayId,
            chargingAttemptId = entry.DecisionId }, ct);
    }

    private static void ReserveTrailerArea(Vehicle v, ChargingParkState park, ConnectorAccess access)
    {
        if (v.ParkedTrailer is { } parked)
        {
            // A connector switch can reuse the same parked trailer. The slot
            // remains occupied while the tractor travels to the next bay.
            if (parked.ParkId != park.Definition.Id || parked.AreaId != access.Procedure.TrailerArea)
                throw new InvalidOperationException("Recoupling is required before changing trailer areas.");
            return;
        }
        if (v.Definition.TrailerLengthM > 0 && access.Procedure.TrailerArea is { } area)
        {
            if (!park.CanStoreTrailer(v.Id, area)) throw new InvalidOperationException("Trailer area is no longer assignable.");
            park.TrailerAreaReservations[v.Id] = area;
        }
        else park.TrailerAreaReservations.Remove(v.Id);
    }

    private async Task ObserveConnectorMovement(Vehicle v, ChargingParkState park, TrafficObservation position, CancellationToken ct)
    {
        var visit = infrastructureVisits[v.Id];
        var a = visit.Current!;
        if (visit.TransferTarget is { } target)
        {
            // SUMO may wait to reinsert a parked vehicle. Retain the old physical
            // bay until the odometer/road reaches its exit edge; the destination
            // is reserved for the whole motion but is not yet a charging session.
            if (position.EdgeId != $"{park.Definition.Id}-{a.Access.Bay.Id}-out") return;
            await ReleaseInfrastructureConnector(v, park, visit, a, ct);
            park.TransferReservations.Remove(target.Bay.Id);
            park.BayOccupants.Add(target.Bay.Id, v.Id);
            park.ActivePorts.Add(target.Port.Id, v.Id);
            visit.TransferTarget = null;
            StartInfrastructureAttempt(v, park, target, visit, visit.TransferStartedAt, a.Access.Port.Id);
            await EmitVehicle("ChargingBayTransferred", v, new { v.ParkId, previousBayId = a.Access.Bay.Id, v.BayId }, ct);
            return;
        }
        if (position.StoppedAt != $"{park.Definition.Id}-{a.Access.Bay.Id}") return;
        if (a.ArrivedAt is null)
        {
            a.ArrivedAt = TimeMs;
            v.ConnectedAtMs = TimeMs;
            var key = (park.Definition.Id, a.Access.Port.Id);
            a.Ordinal = attemptOrdinals[key] = attemptOrdinals.GetValueOrDefault(key) + 1;
            await EmitVehicle("ChargingConnectorApproached", v, new { visitId = visit.Id, attemptId = a.Id,
                connectorId = a.Access.Port.Id, v.ParkId, v.BayId, a.PreviousPortId }, ct);
            await InfrastructureActivity("APPROACHED", v, park, visit, a, ct);
        }
        if (a.Terminal is not null)
        {
            await RecoverFromAttempt(v, park, visit, a, ct);
            return;
        }
        if (TimeMs < a.ArrivedAt.Value + FailureProcedures.InspectSeconds * 1000L) return;
        if (park.ReportedOutOfService.Contains(a.Access.Port.Id))
        {
            // A report may arrive after reservation. This is visible operator
            // information and must not count as qualified evidence of a fault.
            await FailInfrastructureAttempt(v, park, visit, a, "OPERATOR_CLOSED", ct);
            return;
        }
        if (a.ReadyAt is null)
        {
            if (PhysicalFault(park, a, FaultStage.VISUAL))
            {
                await FailInfrastructureAttempt(v, park, visit, a, "VISIBLE_CONNECTOR_DAMAGE", ct);
                return;
            }
            if (await TryAvoidSuspectBeforeHandshake(v, park, visit, a, "QUALIFIED_SUSPICION_BEFORE_PREPARATION", ct)) return;
            // The synthetic noise stream deliberately supplies plausible false
            // signals. Its latent assignment never crosses the observer boundary.
            if (!visit.UpgradeUsed && Noise(v) == "UPGRADE" && ChooseAlternative(v, park, visit, a, fasterOnly: true) is not null)
            {
                visit.UpgradeUsed = true;
                a.Terminal = "PREFERENCE_SWITCH";
                a.Session.Outcome = "aborted-preference-switch";
                await InfrastructureActivity("NO_ATTEMPT", v, park, visit, a, ct, a.Terminal);
                return;
            }
            a.PreparationSeconds = FailureProcedures.PreparationSeconds(v.Definition, a.Access, v.ParkedTrailer?.AreaId);
            a.ReadyAt = TimeMs + a.PreparationSeconds * 1000L;
        }
        if (TimeMs < a.ReadyAt) return;
        if (v.Definition.TrailerLengthM > 0 && a.Access.Procedure.TrailerArea is { } area && v.ParkedTrailer is null)
        {
            if (!park.TrailerAreaReservations.Remove(v.Id, out var reservedArea) || reservedArea != area ||
                !park.StoredTrailers.TryAdd(v.Id, area))
                throw new InvalidOperationException("Uncoupling requires a valid trailer-area reservation.");
            v.ParkedTrailer = new(park.Definition.Id, area, TimeMs);
            await EmitVehicle("TrailerUncoupled", v, new { visitId = visit.Id, area, v.ParkId }, ct);
            await InfrastructureActivity("TRAILER_UNCOUPLED", v, park, visit, a, ct);
        }
        if (TimeMs == a.ReadyAt)
        {
            // Evidence can become available during preparation. An uncoupled
            // trailer is already parked at this barrier, making its spent
            // preparation a sunk cost if the tractor changes connectors.
            var avoidanceReason = v.ParkedTrailer?.UncoupledAtMs == TimeMs
                ? "QUALIFIED_SUSPICION_AFTER_UNCOUPLING" : "QUALIFIED_SUSPICION_AFTER_PREPARATION";
            if (await TryAvoidSuspectBeforeHandshake(v, park, visit, a, avoidanceReason, ct)) return;
            await EmitVehicle("ConnectorAttemptStarted", v, new { visitId = visit.Id, attemptId = a.Id, connectorId = a.Access.Port.Id }, ct);
            await InfrastructureActivity("ATTEMPT_STARTED", v, park, visit, a, ct);
        }
        if (TimeMs - a.ReadyAt < scenario.ConnectingSeconds * 1000L) return;
        var paymentRoute = economics?.ObservedPaymentRoute(v, park.Definition.Id, a.Access.Port.Type, TimeMs);
        var rejection = PhysicalFault(park, a, FaultStage.INITIALIZATION) ? "NO_ENERGY_HANDSHAKE" : Noise(v) switch
        {
            "VEHICLE" => "VEHICLE_DIAGNOSTIC",
            "PAYMENT" when paymentRoute is not null => "PAYMENT_DENIED",
            "COMPATIBILITY" when visit.Attempts == 1 => "NEGOTIATION_INCOMPATIBLE",
            _ => null
        };
        if (rejection is not null)
        {
            await FailInfrastructureAttempt(v, park, visit, a, rejection, ct, paymentRoute);
            return;
        }
        v.Transition(VehicleStatus.Charging);
        a.Session.StartedMs = TimeMs;
        var alreadyLabeled = !pendingDecisions.ContainsKey(v.DecisionId!);
        await EmitVehicle("ChargingStarted", v, new { a.Session.Id, v.ParkId, v.BayId, chargingAttemptId = v.DecisionId,
            soc = v.Battery.Soc, maneuveringSeconds = (a.ArrivedAt.Value - a.Session.BayReservedMs) / 1000d,
            connectingSeconds = scenario.ConnectingSeconds, additionalSession = alreadyLabeled }, ct);
        if (!alreadyLabeled) await Outcome(v, "observed", (TimeMs - v.QueueArrivalMs) / 1000d, a.Session.Id, ct);
    }

    private bool PhysicalFault(ChargingParkState park, InfrastructureAttempt attempt, FaultStage stage) =>
        scenario.Infrastructure!.Faults.Any(f => f.Stage == stage && ActivePhysicalFault(f, park.Definition.Id, attempt.Access.Port) &&
            (attempt.Ordinal - 1) % f.EveryNthAttempt == 0);

    private bool ActivePhysicalFault(InfrastructureFault fault, string parkId, InfrastructurePort port) =>
        fault.ParkId == parkId && TimeMs >= fault.StartSeconds * 1000L && TimeMs < fault.EndSeconds * 1000L &&
        scenario.Infrastructure!.Targets(fault, port);

    private string? Noise(Vehicle v)
    {
        var rates = scenario.Infrastructure!.Noise;
        var n = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{run.Seed}/driver-behavior/{v.Id}"))) % 1000;
        if (n < rates.VehicleFaultPerMille) return "VEHICLE";
        if (n < rates.VehicleFaultPerMille + rates.PaymentFaultPerMille) return "PAYMENT";
        if (n < rates.VehicleFaultPerMille + rates.PaymentFaultPerMille + rates.CompatibilityFaultPerMille) return "COMPATIBILITY";
        if (n < rates.VehicleFaultPerMille + rates.PaymentFaultPerMille + rates.CompatibilityFaultPerMille + rates.UpgradeSwitchPerMille)
            return "UPGRADE";
        return null;
    }

    private async Task AssessChargingInterruptions(ChargingParkState park, CancellationToken ct)
    {
        foreach (var id in park.BayOccupants.Values.Order(StringComparer.Ordinal).ToArray())
        {
            var v = Vehicles[id];
            if (v.Status != VehicleStatus.Charging) continue;
            var visit = infrastructureVisits[id];
            var a = visit.Current!;
            if (a.Session.EndedMs is not null ||
                TimeMs - a.Session.StartedMs!.Value < FailureProcedures.InterruptedAfterSeconds * 1000L ||
                !PhysicalFault(park, a, FaultStage.SESSION_INTERRUPTION)) continue;
            a.Session.EndedMs = TimeMs; a.Session.AssignedGridKw = 0;
            v.Transition(VehicleStatus.Connecting);
            await EmitVehicle("ChargingInterrupted", v, new { a.Session.Id, v.ParkId, v.BayId, visitId = visit.Id }, ct);
            await FailInfrastructureAttempt(v, park, visit, a, "SESSION_INTERRUPTED", ct);
        }
    }

    private async Task ObserveEnergy(Vehicle v, ChargingParkState park, ChargingSession session, CancellationToken ct)
    {
        var visit = infrastructureVisits[v.Id];
        var a = visit.Current!;
        var atTarget = v.Battery.Soc + 1e-10 >= v.Definition.Energy.TargetSoc;
        if (atTarget) visit.CompletedCharge |= session.BatteryEnergyKwh > 0;
        if (a.EnergyReported || session.BatteryEnergyKwh <= 0 ||
            (!atTarget && TimeMs - session.StartedMs!.Value < FailureProcedures.ConfirmEnergyAfterSeconds * 1000L)) return;
        a.EnergyReported = true;
        await EmitVehicle("ConnectorEnergyConfirmed", v, new { visitId = visit.Id, attemptId = a.Id,
            connectorId = a.Access.Port.Id, session.BatteryEnergyKwh }, ct);
        await InfrastructureActivity("ENERGY_CONFIRMED", v, park, visit, a, ct, "METERED_ENERGY", session.BatteryEnergyKwh);
    }

    private async Task FailInfrastructureAttempt(Vehicle v, ChargingParkState park, InfrastructureVisit visit,
        InfrastructureAttempt a, string result, CancellationToken ct, string? paymentRoute = null)
    {
        visit.Failures++;
        a.Terminal = result;
        if (result is "VISIBLE_CONNECTOR_DAMAGE" or "NO_ENERGY_HANDSHAKE" or "SESSION_INTERRUPTED")
            visit.FaultedPorts.Add(a.Access.Port.Id);
        a.Session.Outcome = "aborted-connector-attempt";
        await EmitVehicle("ConnectorAttemptFailed", v, new { visitId = visit.Id, attemptId = a.Id,
            connectorId = a.Access.Port.Id, observedResult = result, a.Session.BatteryEnergyKwh }, ct);
        await InfrastructureActivity("FAILED", v, park, visit, a, ct, result, a.Session.BatteryEnergyKwh, paymentRoute);
    }

    private ConnectorAccess? ChooseAlternative(Vehicle v, ChargingParkState park, InfrastructureVisit visit,
        InfrastructureAttempt a, bool fasterOnly = false)
    {
        // Two accessible connectors can share a bay; unplugging at the same
        // stopped position changes neither SUMO's route nor physical occupancy.
        var candidates = park.Access.Where(b =>
            !visit.TriedPorts.Contains(b.Port.Id) && (!fasterOnly || b.Port.MaxGridKw > a.Access.Port.MaxGridKw * 1.15) &&
            (b.Bay.Id == a.Access.Bay.Id
                ? park.CompatibleAccess(v.Definition).Contains(b) && park.ReportedAccessible(b) &&
                    !park.ActivePorts.ContainsKey(b.Port.Id) && !park.TransferReservations.Values.Any(r => r.PortId == b.Port.Id) &&
                    (v.Definition.TrailerLengthM == 0 || b.Procedure.TrailerArea is not { } area || park.CanStoreTrailer(v.Id, area))
                : park.CanUseAccess(v, b)));
        var parkedArea = v.ParkedTrailer?.AreaId;
        return parkedArea is null ? candidates.FirstOrDefault() :
            candidates.OrderBy(b => b.Procedure.TrailerArea != parkedArea).FirstOrDefault();
    }

    private async Task RecoverFromAttempt(Vehicle v, ChargingParkState park, InfrastructureVisit visit, InfrastructureAttempt a, CancellationToken ct)
    {
        var reserve = RecoveryReserve(v);
        ConnectorAccess? next;
        var dynamicRecovery = scenario.Infrastructure?.Recovery;
        var useDynamicRecovery = dynamicRecovery is not null && v.Definition.Kind == VehicleKind.Truck &&
            a.Terminal != "PREFERENCE_SWITCH";
        if (useDynamicRecovery)
        {
            var decision = await PlanRecovery(v, park, visit, a, dynamicRecovery!, reserve, ct)
                ?? throw new InvalidOperationException("Post-failure recovery requires a decision.");
            if (decision.Action is "WAIT_LOCAL" or "WAIT_FOR_SAFE_EXIT") return;
            if (decision.Action == "STRAND")
            {
                await Strand(v, "NO_SAFE_LOCAL_OR_FORWARD_CHARGING_RECOVERY", ct);
                return;
            }
            next = decision.Local;
        }
        else
        {
            next = visit.Attempts < FailureProcedures.MaximumAttemptsPerVisit
                ? ChooseAlternative(v, park, visit, a, a.Terminal == "PREFERENCE_SWITCH") : null;
            if (next is not null && v.Battery.EnergyKwh < reserve + TransferEnergy(v, FailureProcedures.TransferDistanceKm, 600))
                next = null;
            // Legacy scenarios retain the same-connector retry and historical event stream.
            if (next is null && visit.Attempts == 1 && a.Terminal == "NO_ENERGY_HANDSHAKE" && park.ReportedAccessible(a.Access) &&
                v.Battery.EnergyKwh >= reserve + TransferEnergy(v, 0, 600))
                next = a.Access;
        }
        if (next is null)
        {
            if (!useDynamicRecovery)
            {
                var onwardKm = Parks.Where(p => p.Definition.PositionKm > park.Definition.PositionKm && p.Definition.PositionKm < v.Definition.RouteEndKm &&
                        p.CompatibleAccess(v.Definition).Any(p.ReportedAccessible)).Select(p => p.Definition.PositionKm)
                    .Append(v.Definition.RouteEndKm).Min() - park.Definition.PositionKm + FailureProcedures.EgressDistanceKm;
                if (v.Battery.EnergyKwh < reserve + TransferEnergy(v, onwardKm, 600))
                {
                    await Strand(v, "NO_SAFE_LOCAL_OR_FORWARD_CHARGING_RECOVERY", ct);
                    return;
                }
            }
            if (!park.CanExit(a.Access.Bay.Id) || !await RecoupleIfNeeded(v, park, visit, null, ct)) return;
            if (pendingDecisions.ContainsKey(v.DecisionId!)) await Outcome(v, "censored-abandoned", null, null, ct);
            park.TrailerAreaReservations.Remove(v.Id);
            v.Transition(VehicleStatus.Departing);
            commands.Add(new("release", v.Id));
            await EmitVehicle("VehicleStateObserved", v, new { state = "Departing", v.ParkId, v.BayId }, ct);
            await InfrastructureActivity("RECOVERY_DEPARTURE", v, park, visit, a, ct, "FORWARD_WITH_RESERVE");
            return;
        }
        if (next.Bay.Id != a.Access.Bay.Id && !park.CanExit(a.Access.Bay.Id)) return;
        if (!await RecoupleIfNeeded(v, park, visit, next.Procedure.TrailerArea, ct)) return;
        if (next.Bay.Id == a.Access.Bay.Id)
        {
            await ReleaseInfrastructureConnector(v, park, visit, a, ct);
            park.BayOccupants.Add(next.Bay.Id, v.Id); park.ActivePorts.Add(next.Port.Id, v.Id);
            ReserveTrailerArea(v, park, next);
            StartInfrastructureAttempt(v, park, next, visit, TimeMs, a.Access.Port.Id);
            return;
        }
        ReserveTrailerArea(v, park, next);
        park.TransferReservations.Add(next.Bay.Id, (v.Id, next.Port.Id));
        visit.TransferTarget = next;
        visit.TransferStartedAt = TimeMs;
        commands.Add(new("switch-bay", v.Id, park.Definition.Id, next.Bay.Id, a.Access.Bay.Id));
        await EmitVehicle("ChargingConnectorTransferStarted", v, new { visitId = visit.Id, fromBayId = a.Access.Bay.Id,
            toBayId = next.Bay.Id, fromConnectorId = a.Access.Port.Id, toConnectorId = next.Port.Id }, ct);
        await InfrastructureActivity("TRANSFER_STARTED", v, park, visit, a, ct);
    }

    private static double TransferEnergy(Vehicle v, double km, int stationarySeconds) =>
        km * (v.Definition.Energy.ConsumptionAt(v.Definition.DesiredSpeedMps, v.Definition.GrossMassKg) +
            v.Definition.Energy.AuxiliaryKw / (v.Definition.DesiredSpeedMps * 3.6)) +
        v.Definition.Energy.AuxiliaryKw * stationarySeconds / 3600d;

    private async Task<bool> RecoupleIfNeeded(Vehicle v, ChargingParkState park, InfrastructureVisit visit,
        string? keepArea, CancellationToken ct)
    {
        if (v.ParkedTrailer is not { } parked) return true;
        if (parked.AreaId == keepArea)
        {
            // Until the timed manoeuvre completes, the trailer stays in its
            // slot. A newly free compatible bay can supersede the pending move.
            if (parked.RecoupleAtMs is not null) v.ParkedTrailer = parked with { RecoupleAtMs = null };
            return true;
        }
        if (parked.RecoupleAtMs is not { } readyAt)
        {
            v.ParkedTrailer = parked with { RecoupleAtMs = TimeMs + FailureProcedures.RecoupleSeconds * 1000L };
            return false;
        }
        if (TimeMs < readyAt) return false;
        if (!park.StoredTrailers.Remove(v.Id, out var area) || area != parked.AreaId || parked.ParkId != park.Definition.Id)
            throw new InvalidOperationException("Recoupling requires the parked trailer's original resource.");
        v.ParkedTrailer = null;
        await EmitVehicle("TrailerRecoupled", v, new { visitId = visit.Id, area, v.ParkId }, ct);
        await InfrastructureActivity("TRAILER_RECOUPLED", v, park, visit, visit.Current, ct);
        return true;
    }

    private Task<bool> PrepareInfrastructureExit(Vehicle v, ChargingParkState park, CancellationToken ct) =>
        RecoupleIfNeeded(v, park, infrastructureVisits[v.Id], null, ct);

    private async Task ReleaseInfrastructureConnector(Vehicle v, ChargingParkState park, InfrastructureVisit visit,
        InfrastructureAttempt a, CancellationToken ct)
    {
        park.BayOccupants.Remove(a.Access.Bay.Id);
        park.ActivePorts.Remove(a.Access.Port.Id);
        a.Session.ReleasedMs = TimeMs;
        activeSessions.Remove(v.Id);
        await InfrastructureActivity("RELEASED", v, park, visit, a, ct);
    }

    private async Task LeaveInfrastructureVisit(Vehicle v, ChargingParkState park, CancellationToken ct)
    {
        if (!infrastructureVisits.TryGetValue(v.Id, out var visit)) return;
        if (v.ParkedTrailer is not null) throw new InvalidOperationException("Vehicle left the park without its trailer.");
        if (visit.Current is { } a) await ReleaseInfrastructureConnector(v, park, visit, a, ct);
        await CloseInfrastructureVisit(v, park, visit.CompletedCharge ? "CHARGED" :
            visit.Failures > 0 ? "FAILED_VISIT" : "LEFT_WITHOUT_ATTEMPT", ct);
    }

    private async Task CloseInfrastructureVisit(Vehicle v, ChargingParkState park, string outcome, CancellationToken ct)
    {
        var visit = infrastructureVisits[v.Id];
        if (visit.Current?.Recovery is { } recovery) await EndRecoveryWait(v, recovery, outcome, ct);
        if (outcome != "HORIZON_CENSORED") park.TrailerAreaReservations.Remove(v.Id);
        if (outcome == "STRANDED")
        {
            if (visit.TransferTarget is { } target) park.TransferReservations.Remove(target.Bay.Id);
            // An immobilized tractor cannot finish an ongoing coupling. Its
            // parked trailer still claims the same resource after visit closure.
            if (v.ParkedTrailer is { } parked) v.ParkedTrailer = parked with { RecoupleAtMs = null };
        }
        await EmitVehicle("ChargingVisitCompleted", v, new { visitId = visit.Id, v.ParkId, outcome, visit.Attempts, visit.Failures }, ct);
        await InfrastructureActivity("VISIT_COMPLETED", v, park, visit, visit.Current, ct, outcome);
        infrastructureVisits.Remove(v.Id);
    }

    private void ValidateInfrastructureReservations(ChargingParkState park)
    {
        if (park.ActivePorts.Count != park.BayOccupants.Count ||
            park.ActivePorts.Values.Distinct().Count() != park.ActivePorts.Count ||
            !park.ActivePorts.Values.ToHashSet().SetEquals(park.BayOccupants.Values) ||
            park.TransferReservations.Any(r => park.BayOccupants.ContainsKey(r.Key) || park.ActivePorts.ContainsKey(r.Value.PortId)) ||
            park.TransferReservations.Values.Select(r => r.PortId).Distinct().Count() != park.TransferReservations.Count ||
            park.StoredTrailers.Keys.Any(park.TrailerAreaReservations.ContainsKey) ||
            park.StoredTrailers.Any(t => Vehicles[t.Key].ParkedTrailer is not { } trailer ||
                trailer.ParkId != park.Definition.Id || trailer.AreaId != t.Value) ||
            park.TrailerAreaReservations.Concat(park.StoredTrailers).GroupBy(t => t.Value)
                .Any(g => g.Count() > park.Infrastructure!.TrailerAreas.Single(a => a.Id == g.Key).Capacity))
            throw new InvalidOperationException("Connector, local transfer or trailer-area reservation invariant violated.");
    }
}
