using CFIL.Domain;
using System.Text.Json.Serialization;

namespace CFIL.Simulation;

public enum ReliabilityArm { R0, R1, R2, R3 }
public enum BaySelectionMode { LEGACY, RELIABILITY_AWARE, CONNECTOR_ORACLE }

public sealed record ReliabilitySettings
{
    public string Version { get; init; } = "CFIL08-RELIABILITY-V1";
    public int SnapshotSeconds { get; init; } = 180;
    public int ObservationDelaySeconds { get; init; } = 0;
    public int ObservationJitterSeconds { get; init; } = 0;
    public int CarCoveragePerMille { get; init; } = 1000;
    public int TruckCoveragePerMille { get; init; } = 1000;
    public int MovementOnlyPerMille { get; init; } = 40;
    public int FailureWindowSeconds { get; init; } = 1800;
    public int EvidenceTtlSeconds { get; init; } = 3600;
    public int HalfLifeSeconds { get; init; } = 1200;
    public int RuleDistinctVehicles { get; init; } = 3;
    public int RecoveryDistinctVehicles { get; init; } = 3;
    public double StandardImpactEur { get; init; } = 25;

    public void Validate()
    {
        if (Version != "CFIL08-RELIABILITY-V1" || SnapshotSeconds is < 30 or > 600 ||
            ObservationDelaySeconds is < 0 or > 900 || ObservationJitterSeconds is < 0 or > 900 ||
            new[] { CarCoveragePerMille, TruckCoveragePerMille, MovementOnlyPerMille }.Any(n => n is < 0 or > 1000) ||
            FailureWindowSeconds is < 60 or > 3600 || EvidenceTtlSeconds < FailureWindowSeconds ||
            EvidenceTtlSeconds > 14400 || HalfLifeSeconds is < 60 or > 7200 ||
            RuleDistinctVehicles is < 2 or > 10 || RecoveryDistinctVehicles is < 2 or > 10 ||
            !double.IsFinite(StandardImpactEur) || StandardImpactEur is < 0 or > 1000)
            throw new ArgumentException("Invalid CFIL-08 reliability settings.");
    }
}

public sealed record ReliabilityOptions(ReliabilityArm Arm, ReliabilitySettings Settings)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BaySelectionMode BaySelection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReliabilityTriggeredReplanning { get; init; }

    public void Validate()
    {
        if (!Enum.IsDefined(Arm)) throw new ArgumentException("Unknown reliability arm.");
        if (!Enum.IsDefined(BaySelection) || Arm != ReliabilityArm.R3 &&
            (BaySelection != BaySelectionMode.LEGACY || ReliabilityTriggeredReplanning))
            throw new ArgumentException("The CFIL-08R interventions use the R3 policy.");
        Settings.Validate();
    }
}

// This explicit DTO is the only infrastructure payload the learner can read.
// Physical fault schedules, capacity reductions and equipment failure causes
// are absent. An observation can carry only information known to its reporter.
public sealed record InfrastructureObservation(string Kind, long ObservedAtMs, string ParkId, string? VisitId = null,
    string? VehicleId = null, string? VehicleClass = null, string? VehicleProfile = null, string? AttemptId = null,
    string? PortId = null, string? BayId = null, string? PreviousPortId = null, string? Result = null,
    double? EnergyKwh = null, string? PaymentRoute = null, long SourceSequence = 0);

public sealed record AvailableInfrastructureObservation(long Sequence, long AvailableAtMs, InfrastructureObservation Observation);
public sealed record InfrastructureActivity(InfrastructureObservation Observation, double DistanceM, double ConsumedKwh,
    double PreparationSeconds = 0);

public sealed record ConnectorReliability(string ParkId, string EntityId, string Level, string ReportedState,
    string InferredState, double ReliabilityScore, double EvidenceStrength, double Uncertainty,
    string LocalizationCategory, int SuccessfulObservations, int FailedObservations, int DistinctVehicleCount,
    int BehavioralSequenceObservations, long? LastSuccessfulCharge, long? LastQualifiedFailure,
    long? LastEvidenceAvailableAt, long ModelRevision, long EvidenceCutoff, string[] Patterns,
    string[] RelevantVehicleClasses, string[] VehicleProfiles, string[] SourceReferences, string[] AffectedPorts);

public sealed record ReliabilityFrame(string Version, long TimeMs, long Watermark, long ModelRevision,
    ConnectorReliability[] Entities, InfrastructureException[] Exceptions);

public sealed record InfrastructureException(string Version, string EventType, string ExceptionId, string ParkId,
    string EntityId, string? ChargingUnitId, string? ConnectorId, string SuspectedFailureScope, string ReportedState,
    string InferredState, string[] BehavioralEvidenceSummary, int DistinctVehicleCount, string[] RelevantVehicleProfiles,
    long FirstDetectedAt, long LastObservedAt, long EvidenceRevision, string ReliabilityModelVersion,
    string[] SourceReferences);

public interface IInfrastructureObserver
{
    Task RecordAsync(InfrastructureActivity activity, CancellationToken ct);
    Task AdvanceAsync(long now, CancellationToken ct);
    Task CompleteAsync(long now, CancellationToken ct);
}

public interface IInfrastructureReliabilityRead
{
    Task<ReliabilityFrame> GetFrameAsync(long now, CancellationToken ct);
    Task<ReliabilityFrame?> PollFrameAsync(long now, CancellationToken ct);
}

public interface IInfrastructureRisk
{
    Task<InfrastructureRiskDecision> AssessAsync(PlanProposal proposal, Vehicle vehicle, FleetEconomicProfile fleet,
        EconomicOption[] economicOptions, string? economicSelection, string economicReason,
        EconomicOptions economicRules, PlanningOptions planning, CancellationToken ct);
}

public static class FailureProcedures
{
    public const int InspectSeconds = 5, ReverseCarSeconds = 18, ReverseTruckSeconds = 45;
    public const int UncoupleSeconds = 180, RecoupleSeconds = 150;
    public const int InterruptedAfterSeconds = 12, ConfirmEnergyAfterSeconds = 20;
    public const int MaximumAttemptsPerVisit = 4;
    // Conservative, versioned upper bounds for the SUMO parking loop and egress.
    public const double TransferDistanceKm = 2.5, EgressDistanceKm = 2.0;
    public static int ManoeuvreSeconds(VehicleDefinition vehicle, ConnectorAccess access) =>
        access.Procedure.Profile == BayPreparation.DRIVE_THROUGH ? 0 :
        vehicle.Kind == VehicleKind.Car ? ReverseCarSeconds : ReverseTruckSeconds;
    public static int PreparationSeconds(VehicleDefinition vehicle, ConnectorAccess access, string? detachedArea = null) =>
        ManoeuvreSeconds(vehicle, access) + (vehicle.TrailerLengthM > 0 && access.Procedure.TrailerArea is { } area &&
            area != detachedArea ? UncoupleSeconds : 0);
    public static string Profile(VehicleDefinition definition) => definition.Kind == VehicleKind.Car ? "CAR" :
        definition.TrailerLengthM > 0 ? "TRACTOR_WITH_TRAILER" : "SOLO_TRUCK";
}
