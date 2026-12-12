using CFIL.Domain;

namespace CFIL.Simulation;

public sealed partial class SimulationEngine
{
    private const int RecoveryReassessmentSeconds = 30;
    private const int OccupantClearanceSeconds = 75;
    private const double ParkDepartureOffsetKm = 1.2;

    private sealed record RecoveryAccess(ConnectorAccess Access, RecoveryConnectorAvailability Availability,
        ChargingOccupancyEstimate? WaitEvidence);

    private sealed record RecoveryChoice(string Action, string Reason, ConnectorAccess? Local = null,
        RecoveryAlternative? Alternative = null);

    private sealed class RecoveryProgress(long deadlineMs)
    {
        public long DeadlineMs { get; } = deadlineMs;
        public long NextAssessmentMs { get; set; }
        public string? AvailabilityStamp { get; set; }
        public RecoveryChoice? Choice { get; set; }
        public ChargingRecoveryWait? Wait { get; set; }
    }

    private async Task<RecoveryChoice?> PlanRecovery(Vehicle v, ChargingParkState park, InfrastructureVisit visit,
        InfrastructureAttempt attempt, InfrastructureRecoveryOptions options, double reserve, CancellationToken ct,
        string? prospectiveReason = null, ReliabilityFrame? prospectiveFrame = null)
    {
        var progress = attempt.Recovery ?? new(TimeMs + options.MaximumWaitSeconds * 1000L);
        var canExit = park.CanExit(attempt.Access.Bay.Id);
        var observedLocal = RecoveryAccessAt(v, park, attempt.Access.Bay.Id);
        // Changes in physical access take effect on the observed tick. Power/ETA
        // fluctuations are sampled periodically while the same vehicle still holds a bay.
        var availability = string.Join("|", observedLocal.Select(a =>
            $"{a.Availability.PhysicalAccess}:{a.Availability.ReportedOutOfService}:{a.Availability.OccupantId}:{a.WaitEvidence is not null}"));
        var stamp = $"{canExit}:{park.AvailableGridKw}:{availability}";
        if (progress.Choice is { } current && progress.AvailabilityStamp == stamp && TimeMs < progress.NextAssessmentMs &&
            RecoveryChoiceStillSafe(v, park, reserve, current)) return current;

        var states = new Dictionary<(string Park, string Port), ConnectorReliability>();
        long? watermark = null;
        var cutoff = sequence;
        var frame = prospectiveFrame;
        if (frame is null && infrastructureObserver is IInfrastructureReliabilityRead read)
            frame = await read.GetFrameAsync(TimeMs, ct);
        if (frame is not null)
        {
            ReliabilitySignals.RequireAsOf(frame, TimeMs);
            states = ReliabilitySignals.ConnectorStates(frame);
            watermark = frame.Watermark;
        }

        var local = observedLocal.Select(a => LabelRecoveryAccess(park, a, visit, states)).ToArray();
        var candidates = visit.Attempts < FailureProcedures.MaximumAttemptsPerVisit
            ? local.Where(a => a.Availability.Status is "FREE" or "OCCUPIED").ToArray() : [];
        var immediate = candidates.Where(a => a.Availability.Status == "FREE" &&
                (canExit || a.Access.Bay.Id == attempt.Access.Bay.Id))
            .OrderBy(a => v.ParkedTrailer is { } parked && a.Access.Procedure.TrailerArea != parked.AreaId)
            .Select(a => (a.Access, QuoteLocalRecovery(v, park, attempt, a)))
            .FirstOrDefault(a => HasRecoveryReserve(v, reserve, a.Item2));

        RecoveryDecision? economicsDecision = null;
        RecoveryAlternative[] alternatives = [];
        RecoveryChoice choice;
        if (immediate.Access is not null)
        {
            choice = new("TRANSFER_LOCAL", "LOCAL_ALTERNATIVE_FREE", immediate.Access, immediate.Item2);
        }
        else
        {
            alternatives = candidates.Where(a => a.Availability.Status == "OCCUPIED" && a.WaitEvidence is not null &&
                    (canExit || a.Access.Bay.Id == attempt.Access.Bay.Id))
                .Select(a => QuoteLocalRecovery(v, park, attempt, a))
                .Concat(canExit ? QuoteForwardRecovery(v, park, states) : []).ToArray();
            economicsDecision = economics?.QuoteRecovery(v, TimeMs, alternatives);
            choice = SelectRecovery(v, park, attempt, progress, canExit, reserve, alternatives, economicsDecision);
        }

        if (prospectiveReason is not null)
        {
            // Before preparation, use the learned information only when a
            // usable alternative exists. A suspected port is not a failed attempt.
            if (choice.Action is not ("TRANSFER_LOCAL" or "WAIT_LOCAL" or "FORWARD")) return null;
            attempt.Terminal = prospectiveReason;
            attempt.Session.Outcome = "aborted-preference-switch";
            await InfrastructureActivity("NO_ATTEMPT", v, park, visit, attempt, ct, prospectiveReason);
        }

        attempt.Recovery = progress;
        progress.AvailabilityStamp = stamp;
        progress.NextAssessmentMs = TimeMs < progress.DeadlineMs
            ? Math.Min(progress.DeadlineMs, TimeMs + RecoveryReassessmentSeconds * 1000L)
            : TimeMs + RecoveryReassessmentSeconds * 1000L;
        progress.Choice = choice;
        var selectedPort = choice.Local?.Port.Id ?? choice.Alternative?.PortId;
        var selectedPark = choice.Local is not null ? park.Definition.Id : choice.Alternative?.ParkId;
        await EmitVehicle("ChargingRecoveryEvaluated", v, new ChargingRecoveryEvaluation(visit.Id, attempt.Id,
            park.Definition.Id, attempt.Access.Port.Id, attempt.Terminal!, TimeMs, cutoff, watermark, choice.Action,
            choice.Reason, selectedPark, selectedPort, local.Select(a => a.Availability).ToArray(), economicsDecision,
            v.Battery.EnergyKwh, reserve, alternatives), ct);

        if (choice.Action is "WAIT_LOCAL" or "WAIT_FOR_SAFE_EXIT")
        {
            // Waiting leaves the tractor in its current bay and the trailer in its
            // reserved slot. A pending coupling has not completed and can be abandoned.
            if (v.ParkedTrailer is { RecoupleAtMs: not null } parked)
                v.ParkedTrailer = parked with { RecoupleAtMs = null };
            if (progress.Wait is null)
            {
                progress.Wait = new(visit.Id, attempt.Id, park.Definition.Id, selectedPort ?? attempt.Access.Port.Id,
                    TimeMs, null, choice.Reason);
                await EmitVehicle("ChargingRecoveryWaitStarted", v, progress.Wait, ct);
            }
        }
        else await EndRecoveryWait(v, progress, choice.Action, ct);
        return choice;
    }

    private async Task EndRecoveryWait(Vehicle v, RecoveryProgress progress, string reason, CancellationToken ct)
    {
        if (progress.Wait is not { } wait) return;
        progress.Wait = null;
        await EmitVehicle("ChargingRecoveryWaitEnded", v, wait with { EndedAtMs = TimeMs, Reason = reason }, ct);
    }

    private RecoveryChoice SelectRecovery(Vehicle v, ChargingParkState park, InfrastructureAttempt attempt,
        RecoveryProgress progress, bool canExit, double reserve, RecoveryAlternative[] alternatives, RecoveryDecision? decision)
    {
        bool Admissible(RecoveryAlternative a) => HasRecoveryReserve(v, reserve, a) &&
            (a.Action == RecoveryAction.FORWARD || TimeMs + a.WaitSeconds * 1000 <= progress.DeadlineMs);
        var priced = decision?.Quotes.Where(q => q.Rejection is null && Admissible(q.Alternative))
            .OrderBy(q => q.RemainingCostEur).ThenBy(q => q.Alternative.Action)
            .ThenBy(q => q.Alternative.ParkId, StringComparer.Ordinal).ThenBy(q => q.Alternative.PortId, StringComparer.Ordinal)
            .FirstOrDefault();
        // Missing tariffs or a disabled economics layer cannot make an otherwise
        // safe recovery unsafe. Compare remaining time only if no viable quote exists.
        var physicalOptions = decision is null ? alternatives : decision.Quotes
            .Where(q => q.Rejection is null or "NO_APPLICABLE_TARIFF").Select(q => q.Alternative).ToArray();
        var selected = priced?.Alternative ?? physicalOptions.Where(Admissible)
            .OrderBy(a => a.ApproachSeconds + a.WaitSeconds + a.PreparationSeconds + a.ExitPreparationSeconds + a.ContinuationSeconds)
            .ThenBy(a => a.Action).ThenBy(a => a.ParkId, StringComparer.Ordinal).ThenBy(a => a.PortId, StringComparer.Ordinal)
            .FirstOrDefault();
        if (selected is not null)
            return new(selected.Action == RecoveryAction.WAIT_LOCAL ? "WAIT_LOCAL" : "FORWARD",
                priced is null ? "LOWEST_REMAINING_OBSERVED_TIME" : "LOWEST_REMAINING_ECONOMIC_COST", Alternative: selected);

        // If a vehicle can finish the trip with reserve, the lack of a usable
        // onward connector does not justify stranding it inside the current park.
        if (canExit && CanReachRecoveryDestination(v, park, reserve)) return new("FORWARD", "DESTINATION_WITH_RESERVE");
        if (!canExit && TimeMs < progress.DeadlineMs && v.Battery.EnergyKwh >= reserve + TransferEnergy(v, 0, 600))
            return new("WAIT_FOR_SAFE_EXIT", "EXIT_PHYSICALLY_BLOCKED", attempt.Access);
        return new("STRAND", "NO_SAFE_LOCAL_OR_FORWARD_CHARGING_RECOVERY");
    }

    private RecoveryAccess[] RecoveryAccessAt(Vehicle v, ChargingParkState park, string? ownBay) => park.Access.Select(access =>
    {
        var fits = InfrastructureCompatibility.Fits(v.Definition, park.Definition, access);
        var reportedOut = park.ReportedOutOfService.Contains(access.Port.Id);
        var portOccupant = park.ActivePorts.GetValueOrDefault(access.Port.Id);
        var bayOccupant = park.BayOccupants.GetValueOrDefault(access.Bay.Id);
        var occupantId = portOccupant ?? (bayOccupant == v.Id && ownBay == access.Bay.Id ? null : bayOccupant);
        var occupant = occupantId is null ? null : Vehicles[occupantId];
        var reserved = park.TransferReservations.ContainsKey(access.Bay.Id) ||
            park.TransferReservations.Values.Any(x => x.PortId == access.Port.Id);
        var blocked = park.BlockedBays.Contains(access.Bay.Id) || access.Bay.ExitBlockedBy.Any(park.BlockedBays.Contains) ||
            park.Definition.Bays.Any(b => b.Id != access.Bay.Id &&
                (park.BayOccupants.ContainsKey(b.Id) || park.TransferReservations.ContainsKey(b.Id)) &&
                (b.Conflicts.Contains(access.Bay.Id) || access.Bay.Conflicts.Contains(b.Id) ||
                 b.ExitBlockedBy.Contains(access.Bay.Id) || access.Bay.ExitBlockedBy.Contains(b.Id))) ||
            (v.Definition.TrailerLengthM > 0 && access.Procedure.TrailerArea is { } area && !park.CanStoreTrailer(v.Id, area));
        var physical = !fits ? "INCOMPATIBLE" : blocked ? "BLOCKED" : reserved ? "RESERVED" :
            occupantId is not null ? "OCCUPIED" : "FREE";
        ChargingOccupancyEstimate? estimate = null;
        if (physical == "OCCUPIED" && occupant is { Status: VehicleStatus.Charging or VehicleStatus.Departing } &&
            occupant.Id != v.Id && activeSessions.TryGetValue(occupant.Id, out var session) &&
            session.ParkId == park.Definition.Id && session.Outcome is "pending" or "completed")
        {
            var trailerClearance = occupant.ParkedTrailer is not { } parked ? 0 :
                parked.RecoupleAtMs is { } coupling ? Math.Max(0, coupling - (session.EndedMs ?? TimeMs)) / 1000d :
                FailureProcedures.RecoupleSeconds;
            estimate = RecoveryEconomicsRules.WaitForChargingOccupant(session, occupant, TimeMs, OccupantClearanceSeconds + trailerClearance);
        }
        var status = !fits ? "INCOMPATIBLE" : reportedOut ? "OPERATOR_UNAVAILABLE" :
            park.AvailableGridKw <= 0 ? "GRID_UNAVAILABLE" : physical;
        return new RecoveryAccess(access, new(access.Port.Id, access.Bay.Id, fits, reportedOut, "UNKNOWN", physical,
            status, occupantId, occupant?.Definition.Kind.ToString(), estimate?.RemainingSeconds), estimate);
    }).ToArray();

    private static RecoveryAccess LabelRecoveryAccess(ChargingParkState park, RecoveryAccess access, InfrastructureVisit? visit,
        Dictionary<(string Park, string Port), ConnectorReliability> states)
    {
        var port = access.Access.Port.Id;
        var state = states.GetValueOrDefault((park.Definition.Id, port));
        var qualified = ReliabilitySignals.FailureLevel(state) > 0;
        var status = access.Availability.Status;
        if (access.Availability.PhysicallyCompatible)
        {
            if (visit?.FaultedPorts.Contains(port) == true) status = "OBSERVED_FAILED";
            else if (visit?.TriedPorts.Contains(port) == true) status = "ALREADY_TRIED";
            // A different occupied connector on the same bay explains capacity
            // but does not disprove this connector's reliability evidence.
            else if (qualified && !(access.WaitEvidence is { MeteredBatteryKwh: > 0 } evidence &&
                park.ActivePorts.GetValueOrDefault(port) == evidence.VehicleId)) status = "SUSPECTED_UNUSABLE";
        }
        return access with { Availability = access.Availability with { Status = status, InferredState = state?.InferredState ?? "UNKNOWN" } };
    }

    private RecoveryAlternative QuoteLocalRecovery(Vehicle v, ChargingParkState park, InfrastructureAttempt attempt, RecoveryAccess access)
    {
        var sameBay = access.Access.Bay.Id == attempt.Access.Bay.Id;
        var transferKm = sameBay ? 0 : FailureProcedures.TransferDistanceKm;
        var keepArea = v.ParkedTrailer?.AreaId == access.Access.Procedure.TrailerArea ? v.ParkedTrailer?.AreaId : null;
        var recouple = keepArea is null ? RemainingRecouplingSeconds(v) : 0;
        var preparation = FailureProcedures.InspectSeconds + FailureProcedures.PreparationSeconds(v.Definition, access.Access, keepArea) +
            scenario.ConnectingSeconds;
        return QuoteRecovery(v, park, access, RecoveryAction.WAIT_LOCAL, transferKm * 1000 / 5.56, transferKm,
            recouple, preparation, access.WaitEvidence?.RemainingSeconds ?? 0);
    }

    private IEnumerable<RecoveryAlternative> QuoteForwardRecovery(Vehicle v, ChargingParkState current,
        Dictionary<(string Park, string Port), ConnectorReliability> states)
    {
        foreach (var target in Parks.Where(p => p.Definition.PositionKm > current.Definition.PositionKm + ParkDepartureOffsetKm &&
            p.Definition.PositionKm < v.Definition.RouteEndKm && !v.VisitedParks.Contains(p.Definition.Id) && p.HasQueueSpace))
        {
            var motorwayKm = target.Definition.PositionKm - current.Definition.PositionKm - ParkDepartureOffsetKm;
            var approachKm = motorwayKm + 2 * FailureProcedures.EgressDistanceKm;
            var driveSeconds = motorwayKm * 1000 / v.Definition.DesiredSpeedMps + 2 * FailureProcedures.EgressDistanceKm * 1000 / 8.33;
            if (!RecoveryDrivingBudget(v, driveSeconds)) continue;
            var recouple = RemainingRecouplingSeconds(v);
            foreach (var access in RecoveryAccessAt(v, target, null).Select(a => LabelRecoveryAccess(target, a, null, states)))
            {
                if (access.Availability.Status != "FREE" &&
                    !(access.Availability.Status == "OCCUPIED" && access.WaitEvidence is not null)) continue;
                var preparation = FailureProcedures.InspectSeconds + FailureProcedures.PreparationSeconds(v.Definition, access.Access) +
                    scenario.ConnectingSeconds;
                // This projects the observed active occupant only. Queue entries
                // are exposed in the quote without inventing their release times
                // or claiming that the destination will assign this exact bay.
                var wait = Math.Max(0, (access.WaitEvidence?.RemainingSeconds ?? 0) - driveSeconds - recouple);
                yield return QuoteRecovery(v, target, access, RecoveryAction.FORWARD, driveSeconds, approachKm, recouple, preparation, wait);
            }
        }
    }

    private RecoveryAlternative QuoteRecovery(Vehicle v, ChargingParkState target, RecoveryAccess access, RecoveryAction action,
        double approachSeconds, double approachKm, double recoupleSeconds, int preparationSeconds, double waitSeconds)
    {
        var continuationKm = v.Definition.RouteEndKm - target.Definition.PositionKm + FailureProcedures.EgressDistanceKm;
        var nextSafeKm = Parks.Where(p => p.Definition.PositionKm > target.Definition.PositionKm + ParkDepartureOffsetKm &&
                p.Definition.PositionKm < v.Definition.RouteEndKm && !v.VisitedParks.Contains(p.Definition.Id) &&
                p.CompatibleAccess(v.Definition).Any(p.ReportedAccessible))
            .Select(p => p.Definition.PositionKm - target.Definition.PositionKm - ParkDepartureOffsetKm + 2 * FailureProcedures.EgressDistanceKm)
            .Append(continuationKm).Min();
        var exitPreparation = v.Definition.TrailerLengthM > 0 && access.Access.Procedure.TrailerArea is not null
            ? FailureProcedures.RecoupleSeconds : 0;
        // Recoupling before a move is elapsed time and auxiliary consumption;
        // preparation and wait begin with the battery observed at this barrier.
        var approachEnergy = TransferEnergy(v, approachKm, (int)Math.Ceiling(recoupleSeconds));
        var continuationSeconds = (continuationKm - FailureProcedures.EgressDistanceKm) * 1000 / v.Definition.DesiredSpeedMps +
            FailureProcedures.EgressDistanceKm * 1000 / 8.33;
        return new(action, target.Definition.Id, access.Access.Port.Id, access.Access.Port.Type,
            approachSeconds + recoupleSeconds, waitSeconds, preparationSeconds, exitPreparation, approachKm, approachEnergy,
            Math.Min(target.AvailableGridKw, access.Access.Port.MaxGridKw), ContinuationSeconds: continuationSeconds,
            ContinuationKm: continuationKm, ContinuationEnergyKwh: TransferEnergy(v, nextSafeKm, 0), WaitEvidence: access.WaitEvidence,
            ProjectedContinuationEnergyKwh: TransferEnergy(v, continuationKm, 0),
            CompatibleQueuedVehicles: target.Queue.Count(e => target.Compatible(Vehicles[e.VehicleId].Definition, access.Access.Bay)));
    }

    private static bool HasRecoveryReserve(Vehicle v, double reserve, RecoveryAlternative alternative)
    {
        var auxPerSecond = v.Definition.Energy.AuxiliaryKw / 3600;
        var stationary = alternative.WaitSeconds + alternative.PreparationSeconds;
        var arrivalEnergy = v.Battery.EnergyKwh - alternative.TravelEnergyKwh - stationary * auxPerSecond;
        var energyAfterCharge = Math.Max(arrivalEnergy, v.Definition.Energy.TargetSoc * v.Battery.CapacityKwh);
        return alternative.ChargePowerKw > 0 && v.Battery.EnergyKwh >= reserve + alternative.TravelEnergyKwh + 600 * auxPerSecond &&
            arrivalEnergy >= reserve && energyAfterCharge >= reserve + alternative.ContinuationEnergyKwh +
                alternative.ExitPreparationSeconds * auxPerSecond && RecoveryDrivingBudget(v, alternative.ApproachSeconds);
    }

    private bool RecoveryChoiceStillSafe(Vehicle v, ChargingParkState park, double reserve, RecoveryChoice choice)
    {
        if (choice.Alternative is not { } alternative)
            return choice.Action switch
            {
                "FORWARD" => CanReachRecoveryDestination(v, park, reserve),
                "WAIT_FOR_SAFE_EXIT" => v.Battery.EnergyKwh >= reserve + TransferEnergy(v, 0, 600),
                _ => true
            };
        if (!HasRecoveryReserve(v, reserve, alternative)) return false;
        if (alternative.Action != RecoveryAction.FORWARD) return true;
        var target = Parks.Single(p => p.Definition.Id == alternative.ParkId);
        return target.HasQueueSpace && RecoveryAccessAt(v, target, null).Any(a => a.Access.Port.Id == alternative.PortId &&
            (a.Availability.Status == "FREE" || a.Availability.Status == "OCCUPIED" && a.WaitEvidence is not null));
    }

    private static bool CanReachRecoveryDestination(Vehicle v, ChargingParkState park, double reserve)
    {
        var highwayKm = v.Definition.RouteEndKm - park.Definition.PositionKm;
        var driveSeconds = FailureProcedures.EgressDistanceKm * 1000 / 8.33 + highwayKm * 1000 / v.Definition.DesiredSpeedMps;
        return v.Battery.EnergyKwh >= reserve + TransferEnergy(v, highwayKm + FailureProcedures.EgressDistanceKm, 600) &&
            RecoveryDrivingBudget(v, driveSeconds);
    }

    private static double RecoveryReserve(Vehicle v) => v.Definition.Logistics?.RequiredReserveKwh ?? v.Definition.CapacityKwh * .05;

    private static bool RecoveryDrivingBudget(Vehicle v, double driveSeconds) => v.Definition.Logistics is not { } logistics ||
        v.DrivingSeconds + driveSeconds < logistics.DrivingBudgetSeconds;

    private double RemainingRecouplingSeconds(Vehicle v) => v.ParkedTrailer is not { } parked ? 0 :
        parked.RecoupleAtMs is { } ready ? Math.Max(0, ready - TimeMs) / 1000d : FailureProcedures.RecoupleSeconds;
}
