using CFIL.Domain;

namespace CFIL.Simulation;

public enum RecoveryAction { WAIT_LOCAL, FORWARD }

/// <summary>Remaining operations at the current decision barrier, admitted by the physical planner.</summary>
public sealed record RecoveryAlternative(RecoveryAction Action, string ParkId, string PortId, string ConnectorType,
    double ApproachSeconds, double WaitSeconds, double PreparationSeconds, double ExitPreparationSeconds,
    double TravelKm, double TravelEnergyKwh, double ChargePowerKw, double ReliabilitySeverity = 0,
    double ExpectedFailureCostEur = 0, double ContinuationSeconds = 0, double ContinuationKm = 0,
    double ContinuationEnergyKwh = 0, ChargingOccupancyEstimate? WaitEvidence = null,
    double? ProjectedContinuationEnergyKwh = null, int CompatibleQueuedVehicles = 0);

public sealed record ChargingOccupancyEstimate(string SessionId, string VehicleId, long ObservedAtMs, long StartedAtMs,
    double MeteredGridKwh, double MeteredBatteryKwh, double GridPowerKw, double CurrentSoc, double TargetSoc,
    double EstimatedChargeSeconds, double ClearanceSeconds, double RemainingSeconds, string Method);

public sealed record RecoveryQuote(RecoveryAlternative Alternative, string? Rejection,
    double RequiredBeforeChargeKwh, double? EnergyAtChargeKwh = null, long? ExpectedSessionStartMs = null,
    double? ChargingSeconds = null, EconomicCostEstimate? Estimate = null, decimal? InventoryAdjustmentEur = null,
    decimal? RiskSurchargeEur = null, decimal? RemainingCostEur = null);

public sealed record RecoveryDecision(string Version, long TimeMs, string VehicleId, double BatteryKwh,
    RecoveryQuote[] Quotes, RecoveryQuote? Selected);

public static class RecoveryEconomicsRules
{
    private const string Version = "CFIL08R1-RECOVERY-ECONOMICS-V2";
    private const int MinimumAuxiliaryReserveSeconds = 600;

    public static ChargingOccupancyEstimate? WaitForChargingOccupant(ChargingSession session, Vehicle occupant,
        long nowMs, double clearanceSeconds)
    {
        if (session.VehicleId != occupant.Id || session.StartedMs is not { } started || started > nowMs ||
            session.ReleasedMs is not null || session.EndedMs > nowMs || !double.IsFinite(clearanceSeconds) || clearanceSeconds < 0)
            return null;

        var energy = occupant.Definition.Energy;
        var soc = occupant.Battery.Soc;
        var target = energy.TargetSoc;
        var ended = session.EndedMs is not null;
        var elapsed = (nowMs - started) / 1000d;
        var assigned = session.AssignedGridKw;
        // Assigned power reflects the current grid share and charging taper.
        // If that sample is unavailable, accumulated meter readings can still
        // provide a rate. An unmeasured session provides no usable charge ETA.
        var power = assigned > 0 ? assigned : elapsed > 0 ? session.GridEnergyKwh * 3600 / elapsed : 0;
        if (!ended && soc < target && (!double.IsFinite(power) || power <= 0)) return null;
        if (ended) clearanceSeconds = Math.Max(0, clearanceSeconds - (nowMs - session.EndedMs!.Value) / 1000d);
        var charge = ended || soc >= target ? 0 : ChargingPlanningRules.ChargingSeconds(energy, occupant.Battery.CapacityKwh, soc, target, power);
        return new(session.Id, occupant.Id, nowMs, started, session.GridEnergyKwh, session.BatteryEnergyKwh,
            power, soc, target, charge, clearanceSeconds, Math.Max(1, charge + clearanceSeconds),
            ended ? "OBSERVED_ENERGY_COMPLETE" : assigned > 0 ? "LIVE_ASSIGNED_POWER" : "METERED_MEAN_POWER");
    }

    public static RecoveryDecision Compare(Vehicle vehicle, long nowMs, IEnumerable<RecoveryAlternative> alternatives,
        FleetEconomicProfile fleet, ITariffResolver resolver, decimal inventoryReferenceEurPerKwh)
    {
        if (nowMs < 0 || inventoryReferenceEurPerKwh < 0) throw new ArgumentOutOfRangeException(nameof(nowMs));
        var quotes = alternatives.Select(option => Quote(vehicle, nowMs, option, fleet, resolver, inventoryReferenceEurPerKwh)).ToArray();
        var selected = quotes.Where(q => q.Rejection is null).OrderBy(q => q.RemainingCostEur)
            .ThenBy(q => q.Alternative.Action).ThenBy(q => q.Alternative.ParkId, StringComparer.Ordinal)
            .ThenBy(q => q.Alternative.PortId, StringComparer.Ordinal).FirstOrDefault();
        return new(Version, nowMs, vehicle.Id, vehicle.Battery.EnergyKwh, quotes, selected);
    }

    private static RecoveryQuote Quote(Vehicle vehicle, long nowMs, RecoveryAlternative option, FleetEconomicProfile fleet,
        ITariffResolver resolver, decimal inventory)
    {
        if (!Enum.IsDefined(option.Action) || string.IsNullOrWhiteSpace(option.ParkId) || string.IsNullOrWhiteSpace(option.PortId) ||
            string.IsNullOrWhiteSpace(option.ConnectorType) || new[] { option.ApproachSeconds, option.WaitSeconds,
                option.PreparationSeconds, option.ExitPreparationSeconds, option.TravelKm, option.TravelEnergyKwh, option.ChargePowerKw,
                option.ExpectedFailureCostEur, option.ContinuationSeconds, option.ContinuationKm, option.ContinuationEnergyKwh,
                option.ReliabilitySeverity }.Any(n => !double.IsFinite(n) || n < 0) || option.ReliabilitySeverity > 1 ||
            (option.ProjectedContinuationEnergyKwh is { } projected && (!double.IsFinite(projected) || projected < 0)) ||
            option.CompatibleQueuedVehicles < 0 ||
            option.WaitEvidence?.ObservedAtMs > nowMs)
            throw new InvalidDataException("Invalid or future recovery evidence.");

        var definition = vehicle.Definition;
        var energy = definition.Energy;
        var waitingAndPreparation = option.WaitSeconds + option.PreparationSeconds;
        var reserve = definition.Logistics?.RequiredReserveKwh ?? vehicle.Battery.CapacityKwh * .05;
        var required = reserve + option.TravelEnergyKwh + Math.Max(MinimumAuxiliaryReserveSeconds, waitingAndPreparation) * energy.AuxiliaryKw / 3600;
        if (vehicle.Battery.EnergyKwh + 1e-9 < required)
            return new(option, "INSUFFICIENT_ENERGY_WITH_RESERVES", required);
        if (option.ChargePowerKw <= 0)
            return new(option, "NO_AVAILABLE_CHARGE_POWER", required);

        // This starts at the truck's observed remaining battery. Approach,
        // preparation and energy already spent at the failed bay are sunk.
        var available = vehicle.Battery.EnergyKwh - option.TravelEnergyKwh - waitingAndPreparation * energy.AuxiliaryKw / 3600;
        var target = energy.TargetSoc * vehicle.Battery.CapacityKwh;
        var chargedEnergy = Math.Max(available, target);
        var exitAuxiliary = option.ExitPreparationSeconds * energy.AuxiliaryKw / 3600;
        if (chargedEnergy + 1e-9 < reserve + option.ContinuationEnergyKwh + exitAuxiliary)
            return new(option, "NO_PLAUSIBLE_CONTINUATION", required, available);
        if (available >= target)
            return new(option, "NO_CHARGE_NEEDED_AT_CANDIDATE", required, available);

        var toCharge = option.ApproachSeconds + waitingAndPreparation;
        var charge = ChargingPlanningRules.ChargingSeconds(energy, vehicle.Battery.CapacityKwh,
            Math.Clamp(available / vehicle.Battery.CapacityKwh, 0, 1), energy.TargetSoc, option.ChargePowerKw);
        var start = checked(nowMs + (long)Math.Ceiling(toCharge * 1000));
        var prices = resolver.Resolve(option.ParkId, [option.ConnectorType], fleet, nowMs, start);
        if (prices.Length == 0) return new(option, "NO_APPLICABLE_TARIFF", required, available, start, charge);

        var calculator = new ChargingCostCalculator();
        var quantities = new BillingQuantities(ChargingCostCalculator.Meter((target - available) / energy.Efficiency),
            (long)Math.Ceiling(charge * 1000), (long)Math.Ceiling(option.ExitPreparationSeconds * 1000), true);
        var bill = prices.Select(p => calculator.Calculate(p, quantities)).OrderBy(b => b.Total.Amount)
            .ThenBy(b => b.Pricing.PaymentRouteId, StringComparer.Ordinal)
            .ThenBy(b => b.Pricing.TariffId, StringComparer.Ordinal).First();
        var remaining = toCharge + charge + option.ExitPreparationSeconds + option.ContinuationSeconds;
        var valuation = new EconomicCostEvaluator().Evaluate(bill, fleet, (decimal)remaining,
            (decimal)(option.TravelKm + option.ContinuationKm), nowMs, definition.Logistics?.TargetArrivalMs ?? long.MaxValue);
        // The next safe leg checks reachability. Compare energy inventories at
        // the same route endpoint as time and distance, so a nearby checkpoint
        // cannot give one option an artificial advantage in remaining cost.
        var projectedConsumption = (option.ProjectedContinuationEnergyKwh ?? option.ContinuationEnergyKwh) + exitAuxiliary;
        var inventoryDelta = decimal.Round((decimal)(vehicle.Battery.EnergyKwh - chargedEnergy + projectedConsumption) * inventory, 2);
        var risk = decimal.Round((decimal)(option.ReliabilitySeverity * option.ExpectedFailureCostEur), 2);
        return new(option, null, required, available, start, charge, valuation, inventoryDelta, risk,
            valuation.EconomicScore.Amount + inventoryDelta + risk);
    }
}
