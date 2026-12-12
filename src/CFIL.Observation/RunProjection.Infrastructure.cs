using System.Text.Json;
using CFIL.Domain;
using CFIL.Infrastructure;
using CFIL.Simulation;

namespace CFIL.Observation;

public sealed record InfrastructureVisitSummary(string Id, string VehicleId, string Profile, long FirstAvailableAtMs);
public sealed record ConnectorRevision(string Id, long TimeMs, long Watermark, string State, double Strength, string[] Patterns);
public sealed record VehicleParkAccess(string VehicleId, string Profile, int TotalConnectors, int CompatibleConnectors,
    string[] SuspectedUnusable, int EstimatedUsable, int UnknownOptions, string[] LocalRecoveryOptions, string[] Procedures);
public sealed record ConnectorAttemptEvidence(string AttemptId, string ConnectorId, string UnitId, string BayId,
    long? ArrivalTimeMs, long? AttemptStartedAtMs, string? Outcome, double? EnergyDeliveredKwh, long? DepartureTimeMs,
    long ObservationAvailableAtMs);
public sealed record ChargingVisitEvidence(string Version, string VisitId, string VehicleId, string VehicleClass, string ParkId,
    ConnectorAttemptEvidence[] Attempts, int ConnectorSwitchCount, string? SuccessfulAlternativeConnector,
    string? FinalVisitOutcome, string[] EvidenceClassification, long EvidenceRevision, long EvidenceAvailableAtMs);
public sealed record ChargingRecoveryView(long DecisionTimeMs, long DecisionSequence, ChargingRecoveryEvaluation Decision,
    ChargingRecoveryWait? Wait, RecoveryDecision? Comparison, string? ParkedTrailerArea);
public sealed record InfrastructureView(string? ParkId, string[] Parks, long CursorMs, long? FrameTimeMs, long Watermark,
    string? Version, ConnectorReliability[] Entities, InfrastructureException[] Lifecycle, VehicleParkAccess? Access,
    InfrastructureVisitSummary[] Visits, string? VisitId, AvailableInfrastructureObservation[] Timeline, ConnectorRevision[] Revisions,
    ChargingVisitEvidence? VisitEvidence = null, ChargingRecoveryView? Recovery = null);

public sealed partial class RunProjection
{
    private readonly SourceReader infrastructureFrames, infrastructureObservations;
    private readonly List<LinePointer> reliabilityPointers = [];
    private readonly Dictionary<long, ReliabilityFrame> reliabilityCache = [];
    private readonly Dictionary<string, List<AvailableInfrastructureObservation>> visitEvidence = new(StringComparer.Ordinal);
    private readonly List<(long TimeMs, InfrastructureException Event)> reliabilityLifecycle = [];
    private long observationWatermark, latestAvailableAt;

    private void ReadInfrastructure(long time)
    {
        // Index append-only public records. A complete frame can arrive before
        // the next telemetry frame; the caller still selects by replay time.
        while (infrastructureFrames.HasMore && (reliabilityPointers.Count == 0 || reliabilityPointers[^1].TimeMs <= time) &&
            infrastructureFrames.ReadBatch((value, pointer) =>
            {
                var sequence = value.Long("watermark");
                if (reliabilityPointers.Count > 0 && (pointer.TimeMs < reliabilityPointers[^1].TimeMs || sequence < reliabilityPointers[^1].Sequence))
                    throw new InvalidDataException("Infrastructure frame order regressed.");
                reliabilityPointers.Add(pointer with { Sequence = sequence });
                foreach (var item in value.GetProperty("exceptions").EnumerateArray())
                    reliabilityLifecycle.Add((pointer.TimeMs, item.Deserialize<InfrastructureException>(JsonDefaults.Options)!));
                if (reliabilityPointers.Count > 25000) throw new InvalidDataException("Infrastructure frame index budget exceeded.");
            }) > 0) { }
        while (latestAvailableAt <= time && infrastructureObservations.ReadBatch((value, _) =>
        {
            var row = value.Deserialize<AvailableInfrastructureObservation>(JsonDefaults.Options)!;
            if (row.Sequence != observationWatermark + 1 || row.AvailableAtMs < latestAvailableAt ||
                row.Observation.ObservedAtMs > row.AvailableAtMs || row.Sequence > 100000)
                throw new InvalidDataException("Infrastructure observation order or budget violated.");
            observationWatermark = row.Sequence;
            latestAvailableAt = row.AvailableAtMs;
            if (row.Observation.VisitId is not { } id) return;
            if (!visitEvidence.TryGetValue(id, out var visit)) visitEvidence.Add(id, visit = []);
            visit.Add(row);
        }) > 0) { }
    }

    public InfrastructureView Infrastructure(long cursor, string? parkId, string? visitId, string? vehicleId)
    {
        var time = Math.Clamp(cursor, 0, ProducerTimeMs);
        var topology = Scenario.Infrastructure?.Parks ?? [];
        if (topology.Length == 0) return new(null, [], time, null, 0, null, [], [], null, [], null, [], []);
        ReadInfrastructure(time);
        var park = topology.FirstOrDefault(p => p.ParkId == parkId) ?? topology[0];
        var index = AtOrBefore(reliabilityPointers, time, p => p.TimeMs);
        var frame = index >= 0 ? Frame(reliabilityCache, reliabilityPointers[index], infrastructureFrames) : null;
        var reports = events.Where(e => e.TimeMs <= time && e.Type == "InfrastructureOperatorReport" && e.Vehicle == park.ParkId)
            .GroupBy(e => e.Payload.Text("portId")).ToDictionary(g => g.Key, g => g.Last().Payload.Text("reportedState"));
        var entities = frame?.Entities.Where(e => e.ParkId == park.ParkId)
            .Select(e => e with { ReportedState = PublishedState(e, park, reports) }).ToArray() ?? [];
        var lifecycle = reliabilityLifecycle.Where(e => e.TimeMs <= time && e.Event.ParkId == park.ParkId).TakeLast(24).Select(e => e.Event).ToArray();
        var summaries = visitEvidence.Values.Select(list => list[0]).Where(row => row.AvailableAtMs <= time && row.Observation.ParkId == park.ParkId)
            .OrderByDescending(row => row.AvailableAtMs).Take(100).Select(row => new InfrastructureVisitSummary(row.Observation.VisitId!,
                row.Observation.VehicleId!, row.Observation.VehicleProfile!, row.AvailableAtMs)).ToList();
        var timeline = visitId is not null && visitEvidence.TryGetValue(visitId, out var visit) && visit[0].Observation.ParkId == park.ParkId
            ? visit.TakeWhile(row => row.AvailableAtMs <= time).ToArray() : [];
        if (timeline.Length > 0 && summaries.All(s => s.Id != visitId))
            summaries.Add(new(visitId!, timeline[0].Observation.VehicleId!, timeline[0].Observation.VehicleProfile!, timeline[0].AvailableAtMs));
        var revisions = new List<ConnectorRevision>();
        if (timeline.Length > 0)
        {
            var ports = timeline.Select(e => e.Observation.PortId).ToHashSet();
            var first = timeline[0].AvailableAtMs;
            var last = timeline[^1].AvailableAtMs;
            var references = timeline.Select(e => e.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
            var startIndex = Math.Max(0, AtOrBefore(reliabilityPointers, first - 1, p => p.TimeMs));
            // Read only frames around the visit. Keep the two-frame cache for
            // normal viewing and deduplicate unchanged sequence revisions.
            var states = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = startIndex; i <= index && reliabilityPointers[i].TimeMs <= last + 600000; i++)
            {
                var detail = Frame(reliabilityCache, reliabilityPointers[i], infrastructureFrames);
                foreach (var entity in detail.Entities.Where(e => e.ParkId == park.ParkId && e.Level == "CONNECTOR" && ports.Contains(e.EntityId)))
                {
                    var identity = entity.InferredState + ":" + string.Join(",", entity.SourceReferences);
                    if (states.GetValueOrDefault(entity.EntityId) != identity && (i == startIndex || entity.SourceReferences.Any(references.Contains)))
                        revisions.Add(new(entity.EntityId, detail.TimeMs, detail.Watermark, entity.InferredState, entity.EvidenceStrength, entity.Patterns));
                    states[entity.EntityId] = identity;
                }
            }
        }
        var vehicle = Population.FirstOrDefault(v => v.Id == vehicleId);
        var access = vehicle is null ? null : VehicleAccess(park, vehicle, entities);
        return new(park.ParkId, topology.Select(p => p.ParkId).ToArray(), time, frame?.TimeMs, frame?.Watermark ?? 0, frame?.Version,
            entities, lifecycle, access, summaries.ToArray(), timeline.Length == 0 ? null : visitId, timeline, revisions.Take(100).ToArray(),
            timeline.Length == 0 ? null : CompileVisit(park, timeline, revisions),
            vehicle is null || Scenario.Infrastructure?.Recovery is null ? null : RecoveryAt(time, park.ParkId, vehicle.Id));
    }

    private ChargingRecoveryView? RecoveryAt(long cursor, string parkId, string vehicleId)
    {
        // A recovery quote records the evidence available when issued. Keep it
        // distinct from the current reliability frame and subsequent wait outcome.
        var source = events.FindLast(e => e.TimeMs <= cursor && e.Vehicle == vehicleId &&
            e.Type == "ChargingRecoveryEvaluated" && e.Payload.Text("parkId") == parkId);
        if (source is null) return null;
        var decision = source.Payload.Deserialize<ChargingRecoveryEvaluation>(JsonDefaults.Options)!;
        var waitSource = events.FindLast(e => e.TimeMs <= cursor && e.Vehicle == vehicleId &&
            (e.Type is "ChargingRecoveryWaitStarted" or "ChargingRecoveryWaitEnded") &&
            e.Payload.Text("attemptId") == decision.AttemptId);
        var wait = waitSource?.Payload.Deserialize<ChargingRecoveryWait>(JsonDefaults.Options);
        // A release can lead straight to a local transfer. Retain the earlier
        // economic quote for that wait, even after the bay is available.
        var comparison = decision.Economics ?? events.FindLast(e => e.Sequence < source.Sequence && e.Vehicle == vehicleId &&
            e.Type == "ChargingRecoveryEvaluated" && e.Payload.Text("attemptId") == decision.AttemptId &&
            e.Payload.Get("economics") is { ValueKind: JsonValueKind.Object })?.Payload.GetProperty("economics")
            .Deserialize<RecoveryDecision>(JsonDefaults.Options);
        var coupling = events.FindLast(e => e.Sequence < source.Sequence && e.Vehicle == vehicleId &&
            (e.Type is "TrailerUncoupled" or "TrailerRecoupled") && e.Payload.Text("visitId") == decision.VisitId);
        var trailerArea = coupling?.Type == "TrailerUncoupled" ? coupling.Payload.Text("area") : null;
        return new(source.TimeMs, source.Sequence, decision, wait, comparison, trailerArea);
    }

    private static ChargingVisitEvidence CompileVisit(ParkInfrastructure park, AvailableInfrastructureObservation[] timeline,
        List<ConnectorRevision> revisions)
    {
        var first = timeline[0].Observation;
        var attempts = timeline.Where(row => row.Observation.AttemptId is not null).GroupBy(row => row.Observation.AttemptId).Select(group =>
        {
            var contact = group.First().Observation;
            var outcome = group.LastOrDefault(row => row.Observation.Kind is "FAILED" or "ENERGY_CONFIRMED" or "NO_ATTEMPT");
            return new ConnectorAttemptEvidence(group.Key!, contact.PortId!, park.Ports.Single(p => p.Id == contact.PortId).UnitId,
                contact.BayId!, group.FirstOrDefault(row => row.Observation.Kind == "APPROACHED")?.Observation.ObservedAtMs,
                group.FirstOrDefault(row => row.Observation.Kind == "ATTEMPT_STARTED")?.Observation.ObservedAtMs,
                outcome?.Observation.Result, group.Max(row => row.Observation.EnergyKwh),
                group.LastOrDefault(row => row.Observation.Kind == "RELEASED")?.Observation.ObservedAtMs, group.Last().AvailableAtMs);
        }).ToArray();
        var successfulSwitch = timeline.FirstOrDefault(row => row.Observation is
            { Kind: "ENERGY_CONFIRMED", PreviousPortId: not null } o && o.PortId != o.PreviousPortId);
        return new("CFIL08-CHARGING-VISIT-EVIDENCE-V1", first.VisitId!, first.VehicleId!, first.VehicleClass!, park.ParkId,
            attempts, timeline.Count(row => row.Observation is { Kind: "APPROACHED", PreviousPortId: not null } o &&
                o.PortId != o.PreviousPortId), successfulSwitch?.Observation.PortId,
            timeline.LastOrDefault(row => row.Observation.Kind == "VISIT_COMPLETED")?.Observation.Result,
            revisions.SelectMany(r => r.Patterns).Distinct().Order(StringComparer.Ordinal).ToArray(),
            revisions.LastOrDefault()?.Watermark ?? 0, timeline[^1].AvailableAtMs);
    }

    private static string PublishedState(ConnectorReliability entity, ParkInfrastructure park, Dictionary<string, string> reports)
    {
        // The operator event clock and the learner frame clock are independent.
        // Display current reports even while inferred state awaits its next frame.
        var ports = park.Ports.Where(p => entity.Level switch
        {
            "CONNECTOR" => p.Id == entity.EntityId,
            "UNIT" => p.UnitId == entity.EntityId,
            "COMPONENT" => p.Components.Contains(entity.EntityId),
            _ => true
        }).ToArray();
        var unavailable = ports.Count(p => reports.GetValueOrDefault(p.Id) == "OUT_OF_SERVICE");
        return unavailable == 0 ? "AVAILABLE" : unavailable == ports.Length ? "OUT_OF_SERVICE" : "PARTIALLY_REPORTED_UNAVAILABLE";
    }

    private VehicleParkAccess VehicleAccess(ParkInfrastructure park, VehicleDefinition vehicle, ConnectorReliability[] states)
    {
        var accesses = new ChargingParkState(Scenario.Parks.Single(p => p.Id == park.ParkId), park).CompatibleAccess(vehicle);
        var ids = accesses.Select(a => a.Port.Id).Distinct().ToArray();
        var alerts = states.Where(s => s.InferredState is "LIKELY_UNUSABLE" or "SUSPECTED_FAILURE").SelectMany(s => s.AffectedPorts).ToHashSet();
        var open = states.Where(s => s.Level == "CONNECTOR" && s.ReportedState == "AVAILABLE" && ids.Contains(s.EntityId)).ToArray();
        var usable = open.Where(s => s.InferredState == "HEALTHY" && !alerts.Contains(s.EntityId)).Select(s => s.EntityId).ToArray();
        var primary = accesses.FirstOrDefault(a => open.Any(s => s.EntityId == a.Port.Id));
        var alternates = primary is null ? [] : accesses.Where(a => a.Port.Id != primary.Port.Id && !alerts.Contains(a.Port.Id) &&
            open.Any(s => s.EntityId == a.Port.Id)).Select(a => $"{a.Port.Id} ({(InfrastructureRiskRules.SameFailureDomain(primary.Port, a.Port) ? "shared" : "independent")})").Distinct().ToArray();
        return new(vehicle.Id, FailureProcedures.Profile(vehicle), park.Ports.Length, ids.Length, ids.Where(alerts.Contains).ToArray(),
            usable.Length, open.Count(a => a.InferredState is "UNKNOWN" or "RECOVERY_PENDING"), alternates,
            accesses.Select(a => $"{a.Bay.Id} · {a.Procedure.Profile}{(vehicle.TrailerLengthM > 0 && a.Procedure.TrailerArea is { } area ? $" · {area}" : "")}").Distinct().ToArray());
    }
}
