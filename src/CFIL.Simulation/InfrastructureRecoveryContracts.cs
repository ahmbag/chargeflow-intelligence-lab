namespace CFIL.Simulation;

public sealed record RecoveryConnectorAvailability(string PortId, string BayId, bool PhysicallyCompatible,
    bool ReportedOutOfService, string InferredState, string PhysicalAccess, string Status, string? OccupantId,
    string? OccupantKind, double? EstimatedWaitSeconds);

public sealed record ChargingRecoveryEvaluation(string VisitId, string AttemptId, string ParkId, string SourcePortId,
    string FailureReason, long EvidenceCutoffMs, long SourceSequenceCutoff, long? ReliabilityWatermark, string Action,
    string Reason, string? SelectedParkId, string? SelectedPortId, RecoveryConnectorAvailability[] Connectors,
    RecoveryDecision? Economics, double BatteryEnergyKwh, double MinimumReserveKwh, RecoveryAlternative[] Alternatives);

public sealed record ChargingRecoveryWait(string VisitId, string AttemptId, string ParkId, string PortId,
    long StartedAtMs, long? EndedAtMs, string Reason);
