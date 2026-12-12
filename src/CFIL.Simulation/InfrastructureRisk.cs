using CFIL.Domain;

namespace CFIL.Simulation;

public sealed record CompatibleConnectorRisk(string PortId, string BayId, string UnitId, string[] Components,
    string Procedure, string? TrailerArea, string ReportedState, string InferredState, double ReliabilityScore,
    double Severity, double EvidenceStrength, double Uncertainty, string LocalizationCategory, string[] SourceReferences);

public sealed record FailureConsequence(double AdditionalSeconds, double AdditionalDistanceKm, double AdditionalEnergyKwh,
    int AdditionalTrailerOperations, double EstimatedAdditionalCostEur, bool Safe, string? AlternativeId);

public sealed record RiskCandidateTrace(string ParkId, bool Eligible, string[] Rejections, string ReportedStatus,
    int TotalConnectors, int CompatibleConnectorCount, string[] SuspectedUnavailableConnectors, int EstimatedUsableOptions,
    int UnknownOptions, CompatibleConnectorRisk[] Compatible, double ReliabilitySeverity, string? FirstConnector,
    string[] InferredScopes, string[] BehavioralPatterns, string[] EvidenceReferences,
    string[] LocalRecoveryOptions, FailureConsequence? LocalRecovery, FailureConsequence? ForwardRecovery,
    decimal? EconomicBaseScore, decimal StandardRiskPenalty, decimal IndividualRiskPenalty, decimal AppliedRiskPenalty,
    decimal? RiskAdjustedScore);

public sealed record InfrastructureRiskDecision(string Version, ReliabilityArm Arm, string VehicleProfile, double TrailerLengthM,
    long TimeMs, long EvidenceCutoff, long EvidenceRevision, string ReliabilityModelVersion, string? EconomicParkId,
    string? StandardLearnedComparisonParkId, string? IndividualComparisonParkId, string? SelectedParkId, string Reason,
    RiskCandidateTrace[] Candidates);

/// <summary>Deterministic risk policy. Only public geometry, published reports and saved observations enter this calculation.</summary>
public static class InfrastructureRiskRules
{
    public const string Version = "CFIL08-RISK-POLICY-V2";
    private const string LegacyVersion = "CFIL08-RISK-POLICY-V1";
    private const int LocalFailureOverheadSeconds = 55;

    // Useful for explaining the documented hypothetical example. The score
    // produced by the actual learner has no probability interpretation.
    public static double HypotheticalTimeScore(double ordinaryMinutes, double failureProbability, double failureMinutes) =>
        ordinaryMinutes + failureProbability * failureMinutes;

    public static bool SameFailureDomain(InfrastructurePort first, InfrastructurePort second) =>
        first.UnitId == second.UnitId || first.Components.Intersect(second.Components, StringComparer.Ordinal).Any();

    public static InfrastructureRiskDecision Assess(PlanProposal plan, VehicleDefinition vehicle, FleetEconomicProfile fleet,
        EconomicOption[] prices, string? basePark, string baseReason, EconomicOptions economics, PlanningOptions planning,
        ChargingPark[] parks, ParkInfrastructure[] topology, ReliabilityOptions options, ReliabilityFrame frame,
        string policyVersion = Version)
    {
        var legacy = policyVersion switch
        {
            Version => false,
            LegacyVersion => true,
            _ => throw new InvalidDataException($"Unsupported infrastructure risk policy version: {policyVersion}.")
        };
        var context = plan.Context;
        if (frame.TimeMs != context.TimeMs ||
            frame.Entities.Any(e => e.EvidenceCutoff != frame.TimeMs || e.LastEvidenceAvailableAt > frame.TimeMs))
            throw new InvalidDataException("A risk decision requires an as-of evidence frame at its barrier.");
        var rows = new List<RiskCandidateTrace>();
        foreach (var candidate in plan.Candidates)
        {
            var geometry = parks.Single(p => p.Id == candidate.ParkId);
            var assets = topology.Single(p => p.ParkId == candidate.ParkId);
            var publicPark = context.Parks.Single(p => p.Id == candidate.ParkId);
            var features = frame.Entities.Where(e => e.ParkId == candidate.ParkId).ToArray();
            var populated = new ChargingParkState(geometry, assets);
            var access = populated.CompatibleAccess(vehicle);
            var physicallyCompatible = access.Select(a => a.Port.Id).Distinct().Count();
            var accessViews = access.Select(a => View(a, features, publicPark)).ToArray();
            var primaryOptions = accessViews.Where(v => v.ReportedState == "AVAILABLE").ToArray();
            var first = primaryOptions.FirstOrDefault();
            var firstAccess = first is null ? null : access.First(a => a.Bay.Id == first.BayId && a.Port.Id == first.PortId);
            var localViews = primaryOptions.Where(v => first is not null && v.PortId != first.PortId && v.Severity < .52)
                .DistinctBy(v => v.PortId).ToArray();
            var price = prices.SingleOrDefault(p => p.ParkId == candidate.ParkId);
            var reserve = candidate.MinimumReserveKwh + candidate.AuxiliaryReserveKwh;
            var arrivalEnergy = candidate.ArrivalSoc * vehicle.CapacityKwh;
            FailureConsequence? local = null;
            FailureConsequence? forward = null;
            double individualCost = 0;
            if (firstAccess is not null)
            {
                var localOptions = localViews.Select(v => access.First(a => a.Bay.Id == v.BayId && a.Port.Id == v.PortId))
                    .OrderBy(v => SameFailureDomain(firstAccess.Port, v.Port)).ThenBy(v => v.Bay.Id, StringComparer.Ordinal).ToArray();
                if (localOptions.FirstOrDefault() is { } alternative)
                {
                    var projected = price?.Estimate.RemainingValuedSeconds ?? 0;
                    local = legacy
                        ? LegacyLocalConsequence(vehicle, firstAccess, alternative, fleet, context.TimeMs, projected,
                            arrivalEnergy, reserve, economics.InventoryReferenceEurPerKwh)
                        : LocalConsequence(vehicle, firstAccess, alternative, fleet, context.TimeMs, projected,
                            arrivalEnergy, reserve, economics.InventoryReferenceEurPerKwh);
                }
                var next = plan.Candidates.Where(c => c.Feasible && c.ParkId != candidate.ParkId &&
                        context.Parks.Single(p => p.Id == c.ParkId).PositionKm > publicPark.PositionKm)
                    .OrderBy(c => c.Route.ApproachDistanceM).FirstOrDefault();
                var forwardDistance = next is null ? vehicle.RouteEndKm - publicPark.PositionKm :
                    Math.Max(0, next.Route.ApproachDistanceM - candidate.Route.ApproachDistanceM) / 1000;
                forward = ForwardConsequence(vehicle, firstAccess, forwardDistance, next?.ParkId, fleet, context.TimeMs,
                    price?.Estimate.RemainingValuedSeconds ?? 0, arrivalEnergy, reserve, economics.InventoryReferenceEurPerKwh);
                // A shared failure domain never earns an independent success
                // probability. Allow partial recovery credit only for a close
                // local route with its own plausible functioning connector.
                var reliance = local is { Safe: true } && localOptions.Length > 0
                    ? SameFailureDomain(firstAccess.Port, localOptions[0].Port) ? .45 : .85
                    : 0;
                individualCost = (local?.EstimatedAdditionalCostEur ?? 0) * reliance +
                    forward.EstimatedAdditionalCostEur * (1 - reliance);
            }
            var severity = first?.Severity ?? 0;
            var standard = decimal.Round((decimal)(options.Settings.StandardImpactEur * severity), 3);
            var individual = decimal.Round((decimal)(individualCost * severity), 3);
            var penalty = options.Arm switch { ReliabilityArm.R0 => 0, ReliabilityArm.R3 => individual, _ => standard };
            var baseScore = price?.Estimate.EconomicScore.Amount;
            var eligible = candidate.Feasible && price is { WithinAdditionalTimeBudget: true } && first is not null;
            var scopes = features.Where(s => s.AffectedPorts.Length > 0 &&
                s.AffectedPorts.Any(p => accessViews.Any(v => v.PortId == p))).ToArray();
            rows.Add(new(candidate.ParkId, eligible, candidate.Rejections.Concat(price is null ? ["NO_PRICED_OPTION"] :
                    price.WithinAdditionalTimeBudget ? [] : new[] { "OUTSIDE_ECONOMIC_TIME_BUDGET" }).ToArray(),
                first is not null ? "AVAILABLE" : physicallyCompatible > 0 ? "NO_REPORTED_ACCESS" : "NO_COMPATIBLE_CONNECTOR",
                assets.Ports.Length, physicallyCompatible, primaryOptions.Where(v => v.Severity >= .52).Select(v => v.PortId).Distinct().ToArray(),
                primaryOptions.Where(v => v.InferredState == "HEALTHY" && v.Severity < .52).Select(v => v.PortId).Distinct().Count(),
                primaryOptions.Where(v => v.InferredState == "UNKNOWN").Select(v => v.PortId).Distinct().Count(),
                accessViews, severity, first?.PortId, scopes.Select(s => s.LocalizationCategory).Distinct().ToArray(),
                features.Where(s => s.Level == "CONNECTOR" && accessViews.Any(v => v.PortId == s.EntityId))
                    .SelectMany(s => s.Patterns).Distinct().Order(StringComparer.Ordinal).ToArray(),
                accessViews.SelectMany(v => v.SourceReferences).Distinct().Take(24).ToArray(),
                localViews.Select(v => v.PortId).ToArray(), local, forward, baseScore, standard, individual, penalty,
                baseScore + penalty));
        }
        var compareStandard = Rank(rows, row => row.StandardRiskPenalty, context, basePark, baseReason, economics, planning);
        var compareIndividual = Rank(rows, row => row.IndividualRiskPenalty, context, basePark, baseReason, economics, planning);
        var selected = options.Arm switch
        {
            ReliabilityArm.R0 => basePark,
            ReliabilityArm.R3 => compareIndividual,
            _ => compareStandard
        };
        var reason = selected == basePark ? baseReason : options.Arm == ReliabilityArm.R3 ?
            "INDIVIDUAL_INFRASTRUCTURE_RISK_CHANGED_E2_RANKING" : "COLLECTIVE_INFRASTRUCTURE_RISK_CHANGED_E2_RANKING";
        return new(policyVersion, options.Arm, FailureProcedures.Profile(vehicle), vehicle.TrailerLengthM, context.TimeMs,
            frame.TimeMs, frame.Watermark, options.Arm == ReliabilityArm.R0 ? "REPORTED_STATUS_ONLY" : frame.Version,
            basePark, compareStandard, compareIndividual, selected, reason, rows.ToArray());
    }

    private static CompatibleConnectorRisk View(ConnectorAccess a, ConnectorReliability[] scopes, PlanningPark publicPark)
    {
        var connector = scopes.Single(s => s.Level == "CONNECTOR" && s.EntityId == a.Port.Id);
        var relevant = scopes.Where(s => s.AffectedPorts.Contains(a.Port.Id)).Append(connector).Distinct().ToArray();
        double Severity(ConnectorReliability s) => s.InferredState switch
        {
            "LIKELY_UNUSABLE" => Math.Max(.82, 1 - s.ReliabilityScore),
            "SUSPECTED_FAILURE" => Math.Max(.57, 1 - s.ReliabilityScore),
            "RECOVERY_PENDING" => .36,
            "HEALTHY" => Math.Clamp((1 - s.ReliabilityScore) * .32, .03, .14),
            _ => .18
        };
        var scope = relevant.OrderByDescending(Severity).ThenBy(s => s.Level == "CONNECTOR" ? 1 : 0).First();
        var reported = publicPark.PubliclyOpenBayIds?.Contains(a.Bay.Id) == true && connector.ReportedState == "AVAILABLE"
            ? "AVAILABLE" : "OUT_OF_SERVICE";
        return new(a.Port.Id, a.Bay.Id, a.Port.UnitId, a.Port.Components, a.Procedure.Profile.ToString(), a.Procedure.TrailerArea,
            reported, scope.InferredState, connector.ReliabilityScore, Severity(scope), connector.EvidenceStrength, connector.Uncertainty,
            scope.LocalizationCategory, relevant.SelectMany(s => s.SourceReferences).Distinct().Take(12).ToArray());
    }

    private static string? Rank(List<RiskCandidateTrace> rows, Func<RiskCandidateTrace, decimal> penalty,
        ChargingDecisionContext ctx, string? fallback, string reason, EconomicOptions economicRules, PlanningOptions planning)
    {
        if (reason is "RETAIN_TECHNICAL_COMMITMENT_GUARD" || ctx.Changes >= planning.MaxPlanChanges ||
            ctx.PreviousParkId is { } old && (ctx.Parks.Single(p => p.Id == old).PositionKm - ctx.Vehicle.PositionKm) * 1000 <= planning.CommitmentDistanceM)
            return fallback;
        var eligible = rows.Where(r => r.Eligible).ToArray();
        if (eligible.Length == 0) return fallback;
        // A likely unusable candidate with neither a safe local nor forward
        // path cannot outrank a candidate with a safer contingency on price.
        bool Unsafe(RiskCandidateTrace r) => r.ReliabilitySeverity >= .82 && r.LocalRecovery?.Safe != true && r.ForwardRecovery?.Safe != true;
        if (eligible.Any(r => !Unsafe(r))) eligible = eligible.Where(r => !Unsafe(r)).ToArray();
        decimal Value(RiskCandidateTrace r) => r.EconomicBaseScore!.Value + penalty(r);
        var winner = eligible.OrderBy(Value).ThenBy(r => r.ParkId, StringComparer.Ordinal).First();
        var current = eligible.SingleOrDefault(r => r.ParkId == ctx.PreviousParkId);
        return current is not null && Value(current) - Value(winner) < economicRules.ReplanImprovementEur ? current.ParkId : winner.ParkId;
    }

    public static FailureConsequence LocalConsequence(VehicleDefinition vehicle, ConnectorAccess source, ConnectorAccess target,
        FleetEconomicProfile fleet, long now, decimal projected, double arrivalEnergy, double reserve, decimal inventory)
    {
        var sameBay = source.Bay.Id == target.Bay.Id;
        var distance = sameBay ? 0 : FailureProcedures.TransferDistanceKm;
        var sourceArea = vehicle.TrailerLengthM > 0 ? source.Procedure.TrailerArea : null;
        var targetArea = vehicle.TrailerLengthM > 0 ? target.Procedure.TrailerArea : null;
        var wastedTrailerCycle = sourceArea is not null && sourceArea != targetArea;

        // Compare with using the target directly. The ordinary preparation at
        // that bay (including one trailer cycle if necessary) is common to both
        // paths. A shared area keeps the trailer parked across both attempts.
        // The failure stage is unknown here, so conservatively allow for the
        // source manoeuvre and any wasted coupling work already being done.
        var seconds = LocalFailureOverheadSeconds + FailureProcedures.ManoeuvreSeconds(vehicle, source) +
            (sameBay ? 0 : distance * 1000 / 5.56) +
            (wastedTrailerCycle ? FailureProcedures.UncoupleSeconds + FailureProcedures.RecoupleSeconds : 0);
        return Consequence(vehicle, fleet, now, projected, seconds, distance, wastedTrailerCycle ? 2 : 0,
            arrivalEnergy, reserve, inventory, target.Port.Id, false,
            FailureProcedures.PreparationSeconds(vehicle, target));
    }

    // Frozen V1 decision traces are replayed with the original cost formula.
    private static FailureConsequence LegacyLocalConsequence(VehicleDefinition vehicle, ConnectorAccess source, ConnectorAccess target,
        FleetEconomicProfile fleet, long now, decimal projected, double arrivalEnergy, double reserve, decimal inventory)
    {
        var sameBay = source.Bay.Id == target.Bay.Id;
        var distance = sameBay ? 0 : FailureProcedures.TransferDistanceKm;
        var sourceArea = vehicle.TrailerLengthM > 0 ? source.Procedure.TrailerArea : null;
        var targetArea = vehicle.TrailerLengthM > 0 ? target.Procedure.TrailerArea : null;
        var recouple = sourceArea is not null && sourceArea != targetArea;
        var uncouple = targetArea is not null && sourceArea != targetArea;
        var seconds = 55 + FailureProcedures.ManoeuvreSeconds(vehicle, source) +
            (sourceArea is not null ? FailureProcedures.UncoupleSeconds : 0) +
            (sameBay ? 0 : distance * 1000 / 5.56) + FailureProcedures.ManoeuvreSeconds(vehicle, target) +
            (recouple ? FailureProcedures.RecoupleSeconds : 0) + (uncouple ? FailureProcedures.UncoupleSeconds : 0);
        return Consequence(vehicle, fleet, now, projected, seconds, distance, (recouple ? 1 : 0) + (uncouple ? 1 : 0),
            arrivalEnergy, reserve, inventory, target.Port.Id, false);
    }

    private static FailureConsequence ForwardConsequence(VehicleDefinition v, ConnectorAccess source, double forwardKm,
        string? next, FleetEconomicProfile fleet, long now, decimal projected, double arrivalEnergy, double reserve, decimal inventory)
    {
        var trailer = v.TrailerLengthM > 0 && source.Procedure.TrailerArea is not null;
        var seconds = 75 + FailureProcedures.ManoeuvreSeconds(v, source) +
            (trailer ? FailureProcedures.UncoupleSeconds + FailureProcedures.RecoupleSeconds : 0) +
            FailureProcedures.EgressDistanceKm * 1000 / 8.33;
        // The downstream highway leg is already part of E2's transport. Its
        // energy is relevant to reachability; only the additional park movement
        // and failed preparation are included in the economic risk estimate.
        var onwardEnergy = forwardKm * (v.Energy.ConsumptionAt(v.DesiredSpeedMps, v.GrossMassKg) +
            v.Energy.AuxiliaryKw / (v.DesiredSpeedMps * 3.6));
        return Consequence(v, fleet, now, projected, seconds, FailureProcedures.EgressDistanceKm, trailer ? 2 : 0,
            arrivalEnergy - onwardEnergy, reserve, inventory, next, true);
    }

    private static FailureConsequence Consequence(VehicleDefinition v, FleetEconomicProfile fleet, long now, decimal projected,
        double seconds, double distance, int trailerOperations, double arrivalEnergy, double reserve, decimal inventory,
        string? alternative, bool forward, int ordinaryPreparationSeconds = 0)
    {
        var energy = distance * v.Energy.ConsumptionAt(v.DesiredSpeedMps, v.GrossMassKg) + seconds * v.Energy.AuxiliaryKw / 3600;
        var slack = v.Logistics?.TargetArrivalMs is { } due ? (due - now) / 1000d - (double)projected : double.PositiveInfinity;
        var additionalLate = Math.Max(0, seconds - Math.Max(0, slack));
        // The economic penalty is marginal, but the battery must still fund
        // the complete recovery through preparation at the replacement bay.
        var safe = arrivalEnergy >= energy + reserve + ordinaryPreparationSeconds * v.Energy.AuxiliaryKw / 3600;
        var cost = seconds / 3600 * (double)fleet.TimeValuePerHour + distance * (double)fleet.NonEnergyDistanceCostPerKm +
            additionalLate / 3600 * (double)fleet.IncrementalLateCostPerHour + energy * (double)inventory;
        // Additional reserve exposure is a documented decision heuristic, not
        // a bill or a counterfactual actual cost. Execution checks battery
        // safety separately using observed energy and geometry.
        if (forward && !safe) cost += (double)fleet.TimeValuePerHour;
        return new(seconds, distance, energy, trailerOperations, cost, safe, alternative);
    }
}
