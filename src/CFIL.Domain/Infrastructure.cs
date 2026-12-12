namespace CFIL.Domain;

public enum BayPreparation { DRIVE_THROUGH, REVERSE_IN, TRAILER_DISCONNECTION_REQUIRED }
public enum FaultStage { VISUAL, INITIALIZATION, SESSION_INTERRUPTION }
public enum FaultScope { CONNECTOR, UNIT, COMPONENT }
public enum OperatorAvailability { AVAILABLE, OUT_OF_SERVICE }

public sealed record InfrastructurePort(string Id, string Type, double MaxGridKw, string UnitId,
    string[] Components, string[] BayIds);
public sealed record BayProcedure(string BayId, BayPreparation Profile, string? TrailerArea = null);
public sealed record TrailerArea(string Id, int Capacity);
public sealed record ParkInfrastructure(string ParkId, InfrastructurePort[] Ports, BayProcedure[] Procedures,
    TrailerArea[] TrailerAreas);
public sealed record InfrastructureFault(string ParkId, FaultScope Scope, string AssetId, int StartSeconds,
    int EndSeconds, FaultStage Stage, int EveryNthAttempt = 1);
public sealed record InfrastructureReport(string ParkId, string PortId, int StartSeconds, int EndSeconds);
public sealed record InfrastructureVehicleInput(string VehicleId, int? DepartureSeconds = null, double? InitialSoc = null,
    bool SoloTractor = false, int? TargetArrivalOffsetSeconds = null);
public sealed record BehavioralNoise(int VehicleFaultPerMille = 0, int PaymentFaultPerMille = 0,
    int CompatibilityFaultPerMille = 0, int UpgradeSwitchPerMille = 0);
public sealed record InfrastructureRecoveryOptions(int MaximumWaitSeconds = 1800);

public sealed record InfrastructureScenario(string Version, ParkInfrastructure[] Parks, InfrastructureFault[] Faults,
    InfrastructureReport[] Reports, InfrastructureVehicleInput[] Vehicles, BehavioralNoise Noise,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    InfrastructureRecoveryOptions? Recovery = null)
{
    public bool Targets(InfrastructureFault fault, InfrastructurePort port) => fault.Scope switch
    {
        FaultScope.CONNECTOR => fault.AssetId == port.Id,
        FaultScope.UNIT => fault.AssetId == port.UnitId,
        FaultScope.COMPONENT => port.Components.Contains(fault.AssetId),
        _ => false
    };

    public void Validate(Scenario scenario)
    {
        static void Check(bool valid, string message) { if (!valid) throw new ArgumentException(message); }
        static bool Id(string s) => System.Text.RegularExpressions.Regex.IsMatch(s, "^[A-Za-z0-9-]{1,60}$");
        static bool Interval(int start, int end, int horizon) => start >= 0 && end > start && end <= horizon;
        Check(Version == "CFIL08-INFRASTRUCTURE-V1" && scenario.MultiDay is null &&
            Parks.Length == scenario.Parks.Length && Parks.Select(p => p.ParkId).Distinct().Count() == Parks.Length,
            "Infrastructure V1 requires one topology per single-day park.");
        foreach (var park in Parks)
        {
            var geometry = scenario.Parks.Single(p => p.Id == park.ParkId);
            var bays = geometry.Bays.Select(b => b.Id).ToHashSet();
            Check(park.Ports.Length is > 0 and <= 100 && park.Ports.Select(p => p.Id).Distinct().Count() == park.Ports.Length,
                "Infrastructure ports must be unique within the park.");
            Check(park.TrailerAreas.All(a => Id(a.Id) && a.Capacity is > 0 and <= 50) &&
                park.TrailerAreas.Select(a => a.Id).Distinct().Count() == park.TrailerAreas.Length, "Invalid trailer areas.");
            Check(park.Procedures.Select(p => p.BayId).Distinct().Count() == park.Procedures.Length &&
                park.Procedures.All(p => bays.Contains(p.BayId) && Enum.IsDefined(p.Profile) &&
                    (p.Profile == BayPreparation.TRAILER_DISCONNECTION_REQUIRED) == (p.TrailerArea is not null) &&
                    (p.TrailerArea is null || park.TrailerAreas.Any(a => a.Id == p.TrailerArea))), "Invalid bay procedure.");
            Check(park.Ports.All(p => Id(p.Id) && Id(p.UnitId) && p.Type is "CCS" or "MCS" &&
                double.IsFinite(p.MaxGridKw) && p.MaxGridKw > 0 && p.Components.All(Id) &&
                p.Components.Distinct().Count() == p.Components.Length && p.BayIds.Length > 0 &&
                p.BayIds.Distinct().Count() == p.BayIds.Length && p.BayIds.All(bays.Contains)) &&
                bays.SetEquals(park.Ports.SelectMany(p => p.BayIds)), "Invalid connector-to-bay topology.");
        }
        Check(Faults.All(f => Interval(f.StartSeconds, f.EndSeconds, scenario.DurationSeconds) &&
            Enum.IsDefined(f.Stage) && f.EveryNthAttempt is > 0 and <= 20 &&
            Parks.Any(p => p.ParkId == f.ParkId && p.Ports.Any(port => Targets(f, port)))), "Invalid private fault interval.");
        Check(Reports.All(r => Interval(r.StartSeconds, r.EndSeconds, scenario.DurationSeconds) &&
            Parks.Any(p => p.ParkId == r.ParkId && p.Ports.Any(port => port.Id == r.PortId))), "Invalid operator report interval.");
        Check(Vehicles.Select(v => v.VehicleId).Distinct().Count() == Vehicles.Length &&
            Vehicles.All(v => (v.DepartureSeconds is null || v.DepartureSeconds >= 0 && v.DepartureSeconds < scenario.DepartureWindowSeconds) &&
                (v.TargetArrivalOffsetSeconds is null or (>= 0 and <= 14400)) &&
                (v.InitialSoc is null || double.IsFinite(v.InitialSoc.Value) && v.InitialSoc is >= .05 and <= 1)), "Invalid experimental vehicle input.");
        var noise = new[] { Noise.VehicleFaultPerMille, Noise.PaymentFaultPerMille, Noise.CompatibilityFaultPerMille, Noise.UpgradeSwitchPerMille };
        Check(noise.All(n => n >= 0) && noise.Sum(n => (long)n) <= 1000, "Invalid behavioral noise rates.");
        Check(Recovery is null || Recovery.MaximumWaitSeconds is > 0 and <= 5400, "Invalid maximum local recovery wait.");
    }

    // Independent deterministic streams leave baseline population generation
    // unchanged and keep the same exogenous inputs in every policy arm.
    public VehicleDefinition[] ApplyVehicleInputs(VehicleDefinition[] population)
    {
        var overrides = Vehicles.ToDictionary(v => v.VehicleId, StringComparer.Ordinal);
        foreach (var edit in Vehicles)
            if (!population.Any(v => v.Id == edit.VehicleId && (!(edit.SoloTractor || edit.TargetArrivalOffsetSeconds is not null) || v.Kind == VehicleKind.Truck)))
                throw new ArgumentException("Unknown or incompatible vehicle input: " + edit.VehicleId);
        return population.Select(v =>
        {
            if (!overrides.TryGetValue(v.Id, out var edit)) return v;
            var departure = edit.DepartureSeconds ?? v.DepartureSeconds;
            return v with {
                DepartureSeconds = departure, InitialSoc = edit.InitialSoc ?? v.InitialSoc,
                TrailerLengthM = edit.SoloTractor ? 0 : v.TrailerLengthM, LengthM = edit.SoloTractor ? 5.5 : v.LengthM,
                Logistics = v.Logistics is null ? null : v.Logistics with {
                    TargetArrivalMs = v.Logistics.TargetArrivalMs + (departure - v.DepartureSeconds + (edit.TargetArrivalOffsetSeconds ?? 0)) * 1000L }
            };
        }).ToArray();
    }
}

public sealed record ConnectorAccess(ChargingBay Bay, InfrastructurePort Port, BayProcedure Procedure);

public static class InfrastructureCompatibility
{
    // SUMO models the outer vehicle envelope. Dedicated trailer bays additionally
    // reserve a separate abstract area rather than shrinking the moving vehicle.
    public static bool Fits(VehicleDefinition v, ChargingPark park, ConnectorAccess access) =>
        v.LengthM <= access.Bay.LengthM && v.WidthM <= Math.Min(access.Bay.WidthM, park.AccessWidthM) &&
        v.TrailerLengthM <= access.Bay.MaxTrailerLengthM && v.TurningRadiusM <= access.Bay.TurningRadiusM &&
        (v.TrailerLengthM == 0 || access.Procedure.Profile != BayPreparation.REVERSE_IN) &&
        v.Connectors.Contains(access.Port.Type);
}
