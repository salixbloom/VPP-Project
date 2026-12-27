using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Grid;
using Sim.Weather;

namespace Sim.Host;

internal sealed record ScenarioFile
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters =
        {
            new JsonStringEnumConverter<WeatherExtremeKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<SkyKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<ScenarioEngine>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
            new JsonStringEnumConverter<HomePlacementKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false),
        },
    };

    public required string StartUtc { get; init; }
    public required long DurationSeconds { get; init; }
    public ulong Seed { get; init; } = 1;
    public uint RunId { get; init; } = 1;
    public int UtcOffsetSeconds { get; init; } = -8 * 3600;
    public double Speed { get; init; } = 1;
    public float InitialBatterySocFraction { get; init; }
    public string? CityPath { get; init; }
    public string? GridPath { get; init; }
    public SyntheticCityInput? SyntheticCity { get; init; }
    public SpokaneCityInput? SpokaneCity { get; init; }
    public WeatherInput Weather { get; init; } = new();
    public DispatchInput[] Dispatch { get; init; } = [];
    public ScenarioEngine Engine { get; init; } = ScenarioEngine.EventDriven;
    public GridSignalInput[] GridSignals { get; init; } = [];
    public float FrequencyGainKw { get; init; }

    /// <summary>Whether solar panels heat up in the sun and lose output (decision 0095).</summary>
    public bool SolarPanelsHeat { get; init; }

    /// <summary>Whether homes lose power when a circuit stays over its limit (decision 0096).</summary>
    public bool PowerCuts { get; init; }
    public SnapshotInput? Snapshots { get; init; }

    internal static ScenarioFile Read(string path)
    {
        try
        {
            using FileStream input = File.OpenRead(path);
            ScenarioFile file = JsonSerializer.Deserialize<ScenarioFile>(input, JsonOptions)
                ?? throw new InvalidDataException("A scenario must be a JSON object.");
            file.Validate();
            return file;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Invalid scenario '{path}' at {exception.Path}: {exception.Message}", exception);
        }
    }

    internal ScenarioDefinition Build(string baseDirectory)
    {
        DateTimeOffset epoch = ReadEpoch(StartUtc);
        string? cityPath = Resolve(CityPath, baseDirectory);
        string? spokanePath = Resolve(SpokaneCity?.DataDirectory, baseDirectory);
        SpokaneCity? spokane = spokanePath is null ? null : Sim.CityBuilder.SpokaneCity.Build(
            SpokaneInputs.Load(spokanePath), CityParameters.Small with
            {
                Seed = Seed,
                Adoption = SpokaneCity!.Adoption?.Rates() ?? AdoptionRates.Default,
            });

        SyntheticCityInput synthetic = SyntheticCity ?? new SyntheticCityInput();
        HomePlacement? placement = synthetic.Place(Seed);
        City city = spokane?.City ?? (cityPath is null
            ? synthetic.Generate(Seed, placement)
            : CityFile.ReadFile(cityPath));

        string? gridPath = Resolve(GridPath, baseDirectory);
        if (gridPath is null && cityPath is not null)
        {
            gridPath = FindGridSidecar(cityPath);
        }

        GridRatings? grid = ReadRatings(city, gridPath, spokane);
        if (PowerCuts && grid is null)
        {
            throw new InvalidDataException("powerCuts needs a grid limit, such as syntheticCity.gridKwPerHome.");
        }

        string? weatherPath = Resolve(Weather.HistoricalDirectory, baseDirectory);
        IWeatherSource weather = ReadWeather(weatherPath, epoch);

        DeviceCommand[] dispatch = Dispatch.OrderBy(input => input.AtSeconds).ThenBy(input => input.CommandId)
            .Select(input => new DeviceCommand(input.CommandId, input.DeviceId, input.AtSeconds,
                input.DurationSeconds, input.SetpointKw)).ToArray();
        HashSet<uint> knownDevices = new(city.DeviceCount);
        foreach (DeviceTable table in city.Devices)
        {
            foreach (uint id in table.DeviceIds)
            {
                knownDevices.Add(id);
            }
        }

        foreach (DeviceCommand command in dispatch)
        {
            if (!knownDevices.Contains(command.DeviceId))
            {
                throw new InvalidDataException($"Scripted command {command.CommandId} refers to unknown device {command.DeviceId}.");
            }
        }

        WeatherOverride[] overrides = Weather.Overrides.OrderBy(input => input.AtSeconds).ThenBy(input => input.Kind)
            .ToArray();
        string? snapshotPath = Resolve(Snapshots?.Path, baseDirectory);
        if (snapshotPath is not null && InputPaths(cityPath, gridPath, weatherPath, spokanePath).Contains(snapshotPath, PathComparer))
        {
            throw new InvalidDataException("The checkpoint output must differ from the city, grid and weather inputs.");
        }

        GridBroadcast[] broadcasts = GridSignals.OrderBy(signal => signal.AtSeconds)
            .Select(signal => new GridBroadcast(signal.AtSeconds, signal.BatteryTargetKw, signal.FrequencyDeviation)).ToArray();
        return new(this, city, grid, weather, epoch, dispatch, overrides, broadcasts, snapshotPath,
            Resolve(Snapshots?.RestorePath, baseDirectory), placement);
    }

    /// <summary>The grid file beside a city file, or null if there is none.</summary>
    internal static string? FindGridSidecar(string cityPath)
    {
        string sidecar = Path.Combine(Path.GetDirectoryName(cityPath)!, "grid.csv");
        return File.Exists(sidecar) ? sidecar : null;
    }

    private GridRatings? ReadRatings(City city, string? gridPath, SpokaneCity? spokane)
    {
        if (gridPath is not null)
        {
            return GridRatings.Load(city, gridPath);
        }

        if (spokane is not null)
        {
            return new GridRatings(Kw(spokane.Grid.Transformers), Kw(spokane.Grid.Circuits), Kw(spokane.Grid.Substations));
        }

        return SyntheticCity?.GridKwPerHome is { } kwPerHome ? GridRatings.PerHome(city, kwPerHome) : null;

        static float[] Kw(RatedRange[] assets) => assets.Select(asset => (float)asset.RatingKw).ToArray();
    }

    private IWeatherSource ReadWeather(string? weatherPath, DateTimeOffset epoch)
    {
        if (weatherPath is null)
        {
            return Weather.Daily is { } daily
                ? new DailyWeather(daily, epoch.ToUnixTimeSeconds() + UtcOffsetSeconds)
                : new ConstantWeather(Weather.OutdoorC ?? 10f, Weather.IrradianceWPerM2 ?? 0f);
        }

        WeatherTrace trace = SpokaneWeather.Load(weatherPath, epoch);
        if (trace.StartSeconds > 0 || trace.EndSeconds < DurationSeconds - 1)
        {
            throw new InvalidDataException("Historical weather must cover each simulated step from zero through durationSeconds - 1.");
        }

        return trace;
    }

    private bool IsOutsideRun(long atSeconds) => atSeconds < 0 || atSeconds >= DurationSeconds;

    private void Validate()
    {
        DateTimeOffset epoch = ReadEpoch(StartUtc);
        if (DurationSeconds <= 0 || DurationSeconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds() - epoch.ToUnixTimeSeconds())
        {
            throw new InvalidDataException("durationSeconds must be positive and keep the run within the calendar range.");
        }

        if (!(Speed == 0 || Speed is >= 0.001 and <= 1000))
        {
            throw new InvalidDataException("speed must be 0 for unpaced runs or between 0.001 and 1000.");
        }

        if (!float.IsFinite(InitialBatterySocFraction) || InitialBatterySocFraction is < 0 or > 1)
        {
            throw new InvalidDataException("initialBatterySocFraction must be between zero and one.");
        }

        if (RunId == 0 || UtcOffsetSeconds is < -50_400 or > 50_400)
        {
            throw new InvalidDataException("runId must be positive and utcOffsetSeconds must be within 14 hours of UTC.");
        }

        int citySources = (CityPath is null ? 0 : 1) + (SyntheticCity is null ? 0 : 1) + (SpokaneCity is null ? 0 : 1);
        if (citySources > 1)
        {
            throw new InvalidDataException("Choose cityPath, syntheticCity, or spokaneCity. Adoption is assigned when a city is generated.");
        }

        if (SyntheticCity is { Placement: HomePlacementKind.SpokaneParcels } placed && (placed.TransformersPerCircuit is not null
            || placed.CircuitCount <= 0 || placed.HomesPerTransformer <= 0
            || placed.HomeCount < placed.CircuitCount || placed.HomeCount > HomePlacement.ParcelCount))
        {
            throw new InvalidDataException($"syntheticCity.placement needs at least one home per circuit, at most {HomePlacement.ParcelCount} homes, and no transformersPerCircuit, which follows from where the homes are.");
        }

        if (SyntheticCity?.GridKwPerHome is { } kwPerHome && (!float.IsFinite(kwPerHome) || kwPerHome <= 0 || GridPath is not null))
        {
            throw new InvalidDataException("syntheticCity.gridKwPerHome must be positive and finite, and cannot be combined with gridPath.");
        }

        if (SpokaneCity is { } spokane && (string.IsNullOrWhiteSpace(spokane.DataDirectory) || spokane.Adoption?.HeatPump is not null))
        {
            throw new InvalidDataException("spokaneCity requires dataDirectory. Its heat-pump adoption comes from the housing data.");
        }

        if (Weather is null || Weather.Overrides is null
            || (Weather.OutdoorC is float temperature && !float.IsFinite(temperature))
            || (Weather.IrradianceWPerM2 is float irradiance && (!float.IsFinite(irradiance) || irradiance < 0))
            || (Weather.HistoricalDirectory is not null && (Weather.OutdoorC.HasValue || Weather.IrradianceWPerM2.HasValue)))
        {
            throw new InvalidDataException("Weather requires historicalDirectory or finite constant inputs with nonnegative irradiance.");
        }

        if (Weather.Overrides.Any(input => input is null || IsOutsideRun(input.AtSeconds))
            || Weather.Overrides.Distinct().Count() != Weather.Overrides.Length)
        {
            throw new InvalidDataException("Weather overrides must have distinct kind and atSeconds pairs inside the run.");
        }

        if (Weather.Daily is { } daily && (!daily.IsValid || Weather.HistoricalDirectory is not null
            || Weather.OutdoorC.HasValue || Weather.IrradianceWPerM2.HasValue))
        {
            throw new InvalidDataException("weather.daily requires either finite lowC no greater than highC, or temperatures with finite outdoorC at rising hours from 0 to 24. It also requires nonnegative peakIrradianceWPerM2, sunriseHour before sunsetHour within the day, and no other baseline weather.");
        }

        if (Weather.Sky is null || Weather.Sky.Any(change => change is null || IsOutsideRun(change.AtSeconds))
            || Weather.Sky.Select(change => change.AtSeconds).Distinct().Count() != Weather.Sky.Length
            || (Weather.Sky.Length > 0 && Weather.HistoricalDirectory is not null))
        {
            throw new InvalidDataException("weather.sky requires unique times inside the run, and cannot be combined with historicalDirectory, whose sunlight already includes clouds.");
        }

        if (!float.IsFinite(FrequencyGainKw) || FrequencyGainKw < 0f)
        {
            throw new InvalidDataException("frequencyGainKw must be finite and nonnegative.");
        }

        if (GridSignals is null || GridSignals.Any(signal => signal is null || IsOutsideRun(signal.AtSeconds)
                || (signal.BatteryTargetKw is float target && !float.IsFinite(target))
                || !float.IsFinite(signal.FrequencyDeviation) || Math.Abs(signal.FrequencyDeviation) > 1f)
            || GridSignals.Select(signal => signal.AtSeconds).Distinct().Count() != GridSignals.Length)
        {
            throw new InvalidDataException("gridSignals require unique times within the scenario, finite power, and frequency deviations in [-1, 1].");
        }

        if (Dispatch is null || Dispatch.Any(input => input is null || input.CommandId == 0 || input.DeviceId == 0
                || IsOutsideRun(input.AtSeconds) || input.DurationSeconds == 0
                || !float.IsFinite(input.SetpointKw))
            || Dispatch.Select(input => input.CommandId).Distinct().Count() != Dispatch.Length)
        {
            throw new InvalidDataException("Scripted dispatch requires unique positive command IDs, valid device IDs and times, and finite power.");
        }

        if (Snapshots is { } snapshots
            && (snapshots.EverySeconds <= 0
                || ((snapshots.Path is null) != (snapshots.EverySeconds is null))
                || (snapshots.Path is null && snapshots.RestorePath is null)))
        {
            throw new InvalidDataException("snapshots requires path with a positive everySeconds, restorePath, or both.");
        }
    }

    private static DateTimeOffset ReadEpoch(string value) =>
        DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset epoch)
            ? epoch
            : throw new InvalidDataException("startUtc must be a UTC timestamp with whole seconds, for example 2021-06-29T00:00:00Z.");

    private static string? Resolve(string? value, string baseDirectory)
    {
        if (value is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException("Scenario paths cannot be blank.");
        }

        return Path.GetFullPath(value, baseDirectory);
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static IEnumerable<string> InputPaths(string? city, string? grid, string? weather, string? spokane)
    {
        if (city is not null)
        {
            yield return city;
        }

        if (grid is not null)
        {
            yield return grid;
        }

        if (weather is not null)
        {
            yield return Path.Combine(weather, "kgeg-temperature.csv");
            yield return Path.Combine(weather, "kgeg-irradiance.csv");
        }

        if (spokane is not null)
        {
            yield return Path.Combine(spokane, SpokaneInputs.HousingFile);
            yield return Path.Combine(spokane, SpokaneInputs.PumaFile);
            yield return Path.Combine(spokane, SpokaneInputs.StockFile);
        }
    }
}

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

internal sealed class ConstantWeather(float outdoorC, float irradianceWPerM2) : IWeatherSource
{
    public WeatherSample Sample(long simTimeSeconds) => new(outdoorC, irradianceWPerM2);
}

/// <summary>Weather that repeats every local day (decision 0080).</summary>
internal sealed class DailyWeather(DailyWeatherInput input, long epochLocalSeconds) : IWeatherSource
{
    private const double CoolestHour = 5;
    private const double HottestHour = 16;

    private readonly double[] _slopes = Slopes(input.Temperatures);

    internal DailyWeatherInput Input => input;

    public WeatherSample Sample(long simTimeSeconds)
    {
        // Held for a minute at a time, so homes are not re-forecast every second for no visible change.
        long minute = ((epochLocalSeconds + simTimeSeconds) % 86_400 + 86_400) % 86_400 / 60;
        double hour = minute / 60.0;
        double sun = hour > input.SunriseHour && hour < input.SunsetHour
            ? Math.Sin(Math.PI * (hour - input.SunriseHour) / (input.SunsetHour - input.SunriseHour))
            : 0;
        return new WeatherSample((float)(input.Temperatures.Length > 0
            ? TemperatureThroughPoints(hour, simTimeSeconds)
            : TemperatureBetweenExtremes(hour)), (float)(input.PeakIrradianceWPerM2 * sun));
    }

    private double TemperatureBetweenExtremes(double hour)
    {
        float low = input.LowC!.Value;
        double warmth = hour >= CoolestHour && hour < HottestHour
            ? (hour - CoolestHour) / (HottestHour - CoolestHour)
            : 1 - (((hour - HottestHour + 24) % 24) / (24 - HottestHour + CoolestHour));
        return low + ((input.HighC!.Value - low) * (1 - Math.Cos(Math.PI * warmth)) / 2);
    }

    private double TemperatureThroughPoints(double hour, long simTimeSeconds)
    {
        DailyTemperatureInput[] points = input.Temperatures;
        // A day that ends at another temperature than it began cannot repeat without a jump, so it holds instead.
        long firstDay = epochLocalSeconds / 86_400;
        if (points[0].OutdoorC != points[^1].OutdoorC && (epochLocalSeconds + simTimeSeconds) / 86_400 > firstDay)
        {
            return points[^1].OutdoorC;
        }

        int next = 1;
        while (points[next].Hour < hour)
        {
            next++;
        }

        // A cubic between each pair of points that never overshoots them (Fritsch and Carlson).
        (DailyTemperatureInput from, DailyTemperatureInput to) = (points[next - 1], points[next]);
        double span = to.Hour - from.Hour;
        double t = (hour - from.Hour) / span;
        double back = 1 - t;
        return (from.OutdoorC * (1 + (2 * t)) * back * back) + (to.OutdoorC * (3 - (2 * t)) * t * t)
            + (span * t * back * ((_slopes[next - 1] * back) - (_slopes[next] * t)));
    }

    private static double[] Slopes(DailyTemperatureInput[] points)
    {
        if (points.Length == 0)
        {
            return [];
        }

        double[] between = [.. points.Zip(points.Skip(1), (from, to) =>
            ((double)to.OutdoorC - from.OutdoorC) / (to.Hour - from.Hour))];
        double[] slopes = new double[points.Length];
        slopes[0] = between[0];
        slopes[^1] = between[^1];
        for (int point = 1; point < between.Length; point++)
        {
            // Level at a peak or a trough, and otherwise the harmonic mean, which cannot overshoot.
            (double before, double after) = (between[point - 1], between[point]);
            slopes[point] = before * after <= 0 ? 0 : 2 * before * after / (before + after);
        }

        return slopes;
    }
}
