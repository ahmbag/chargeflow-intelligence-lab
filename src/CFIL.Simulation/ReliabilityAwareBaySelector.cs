using CFIL.Domain;

namespace CFIL.Simulation;

public sealed record BayReliabilityEvidence(string State, bool QualifiedFault, double? Score, string[] SourceReferences)
{
    public static BayReliabilityEvidence From(ConnectorReliability state) =>
        new(state.InferredState, ReliabilitySignals.FailureLevel(state) > 0, state.ReliabilityScore, state.SourceReferences);
}

public sealed record BayCandidate(string BayId, string PortId, int PreparationSeconds, BayReliabilityEvidence Evidence);
public sealed record BayRanking(ConnectorAccess Selected, BayCandidate[] Candidates);

public static class ReliabilityAwareBaySelector
{
    public static BayRanking Select(VehicleDefinition vehicle, ConnectorAccess[] assignable,
        Func<ConnectorAccess, BayReliabilityEvidence> evidence)
    {
        var candidates = assignable.Select(access => new BayCandidate(access.Bay.Id, access.Port.Id,
            FailureProcedures.PreparationSeconds(vehicle, access), evidence(access))).ToArray();
        var selected = 0;
        if (candidates[0].Evidence.QualifiedFault)
        {
            // Missing observations alone leave the FIFO resource choice intact.
            // Among assignable alternatives to a flagged port, prefer the one
            // requiring the least preparation. Stable order breaks ties.
            var alternative = candidates.Where(c => !c.Evidence.QualifiedFault).MinBy(c => c.PreparationSeconds);
            if (alternative is not null) selected = Array.IndexOf(candidates, alternative);
        }
        return new(assignable[selected], candidates);
    }
}

public static class ReliabilitySignals
{
    public static void RequireAsOf(ReliabilityFrame frame, long now)
    {
        if (frame.TimeMs != now || frame.Entities.Any(e => e.EvidenceCutoff != now ||
            e.LastEvidenceAvailableAt > now || e.LastQualifiedFailure > now || e.LastSuccessfulCharge > now))
            throw new InvalidDataException("Infrastructure decisions require an as-of evidence frame.");
    }

    public static int FailureLevel(ConnectorReliability? state)
    {
        if (state?.LastQualifiedFailure is null || state.SourceReferences.Length == 0) return 0;
        return state.InferredState switch
        {
            "LIKELY_UNUSABLE" => 2,
            "SUSPECTED_FAILURE" or "RECOVERY_PENDING" => 1,
            _ => 0
        };
    }

    public static Dictionary<(string Park, string Port), ConnectorReliability> ConnectorStates(ReliabilityFrame frame)
    {
        var states = frame.Entities.Where(e => e.Level == "CONNECTOR").ToDictionary(e => (e.ParkId, e.EntityId));
        foreach (var scope in frame.Entities.Where(e => e.Level != "CONNECTOR" && FailureLevel(e) > 0))
            foreach (var port in scope.AffectedPorts)
                if (states.TryGetValue((scope.ParkId, port), out var connector) && FailureLevel(scope) > FailureLevel(connector))
                    states[(scope.ParkId, port)] = scope;
        return states;
    }

    public static string? Transition(ConnectorReliability? previous, ConnectorReliability current)
    {
        if (FailureLevel(current) > FailureLevel(previous)) return "QUALIFIED_FAILURE";
        if (FailureLevel(previous) > 0 && current.InferredState == "HEALTHY" &&
            current.LastSuccessfulCharge > previous!.LastQualifiedFailure)
            return "CONFIRMED_RECOVERY";
        return null;
    }
}
