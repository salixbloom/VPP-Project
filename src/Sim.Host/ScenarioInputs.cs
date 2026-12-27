using Sim.CityBuilder;
using Sim.Core.Cities;
using Sim.Weather;

namespace Sim.Host;

internal sealed record SyntheticCityInput
{
    public int HomeCount { get; init; } = CityParameters.Small.HomeCount;
    public int SubstationCount { get; init; } = CityParameters.Small.SubstationCount;
    public int CircuitCount { get; init; } = CityParameters.Small.CircuitCount;
    public int? TransformersPerCircuit { get; init; }
    public int HomesPerTransformer { get; init; } = CityParameters.Small.HomesPerTransformer;
    public AdoptionInput? Adoption { get; init; }

    public HomePlacementKind Placement { get; init; }

    /// <summary>The most power the grid can supply, per home. Null leaves the grid unrated.</summary>
    public float? GridKwPerHome { get; init; }

    internal HomePlacement? Place(ulong seed) => Placement == HomePlacementKind.SpokaneParcels
        ? HomePlacement.Create(HomeCount, CircuitCount, HomesPerTransformer, seed)
        : null;

    internal City Generate(ulong seed, HomePlacement? placement) => CityGenerator.Generate(new CityParameters(HomeCount,
        SubstationCount, CircuitCount, TransformersPerCircuit ?? CityParameters.Small.TransformersPerCircuit, HomesPerTransformer,
        Adoption?.Rates() ?? AdoptionRates.Default, seed, CircuitHomes: placement?.CircuitHomes));
}

/// <summary>Where a synthetic city's homes stand.</summary>
internal enum HomePlacementKind
{
    /// <summary>Evenly spaced rows, one block per circuit.</summary>
    Grid,

    /// <summary>Real residential parcels in Spokane (decision 0086).</summary>
    SpokaneParcels,
}

internal sealed record SpokaneCityInput
{
    public required string DataDirectory { get; init; }
    public AdoptionInput? Adoption { get; init; }
}

internal sealed record AdoptionInput(
    double? Battery, double? EvCharger, double? SolarPv, double? HeatPump, double? WaterHeater, double? Enrollment)
{
    internal AdoptionRates Rates() => new(Battery ?? AdoptionRates.Default.Battery,
        EvCharger ?? AdoptionRates.Default.EvCharger, SolarPv ?? AdoptionRates.Default.SolarPv,
        HeatPump ?? AdoptionRates.Default.HeatPump, WaterHeater ?? AdoptionRates.Default.WaterHeater,
        Enrollment ?? AdoptionRates.Default.Enrollment);
}

internal enum ScenarioEngine
{
    Reference,
    EventDriven,
}

internal sealed record GridSignalInput
{
    public required long AtSeconds { get; init; }
    public float? BatteryTargetKw { get; init; }
    public float FrequencyDeviation { get; init; }
}

internal sealed record DispatchInput
{
    public required ulong CommandId { get; init; }
    public required uint DeviceId { get; init; }
    public required long AtSeconds { get; init; }
    public required uint DurationSeconds { get; init; }
    public required float SetpointKw { get; init; }
}

internal sealed record WeatherInput(
    string? HistoricalDirectory = null, float? OutdoorC = null, float? IrradianceWPerM2 = null)
{
    public DailyWeatherInput? Daily { get; init; }
    public WeatherOverride[] Overrides { get; init; } = [];
    public SkyChange[] Sky { get; init; } = [];
}

/// <summary>
/// A repeating day with sun between sunrise and sunset. It is coolest at 05:00 local and hottest at 16:00, or
/// passes through the given temperatures.
/// </summary>
internal sealed record DailyWeatherInput
{
    public float? LowC { get; init; }
    public float? HighC { get; init; }
    public DailyTemperatureInput[] Temperatures { get; init; } = [];
    public float PeakIrradianceWPerM2 { get; init; }
    public float SunriseHour { get; init; } = 6;
    public float SunsetHour { get; init; } = 18;

    private bool HasValidTemperatures => Temperatures is { Length: > 0 } points
        ? LowC is null && HighC is null && points.All(point => point is not null && float.IsFinite(point.OutdoorC))
            && points[0].Hour == 0 && points[^1].Hour == 24
            && points.Zip(points.Skip(1)).All(pair => pair.First.Hour < pair.Second.Hour)
        : Temperatures is not null && LowC is { } low && HighC is { } high
            && float.IsFinite(low) && float.IsFinite(high) && low <= high;

    internal bool IsValid => HasValidTemperatures && float.IsFinite(PeakIrradianceWPerM2) && PeakIrradianceWPerM2 >= 0
        && SunriseHour >= 0 && SunriseHour < SunsetHour && SunsetHour <= 24;
}

/// <summary>The temperature at one local hour, 0 to 24.</summary>
internal sealed record DailyTemperatureInput
{
    public required float Hour { get; init; }
    public required float OutdoorC { get; init; }
}

internal sealed record WeatherOverride
{
    public required long AtSeconds { get; init; }
    public required WeatherExtremeKind Kind { get; init; }
}

internal sealed record SnapshotInput(string? Path, long? EverySeconds, string? RestorePath);
