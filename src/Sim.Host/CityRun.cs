using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Contracts;
using Contracts.V1;
using Google.Protobuf;
using MQTTnet;
using MQTTnet.Protocol;
using ServiceDefaults;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Grid;
using Sim.Weather;

namespace Sim.Host;

/// <summary>Steps one city, retaining the complete output until every broker acknowledgement arrives.</summary>
internal sealed partial class CityRun
{
    private const int TelemetryPublishWindow = 16;
    private static readonly Stage EngineStage = StageTimings.Stage("step/1 simulate homes");
    private static readonly Stage CollectStage = StageTimings.Stage("step/2 collect readings");
    private static readonly Stage PublishStage = StageTimings.Stage("step/3 publish");
    private static readonly Stage EncodeStage = StageTimings.Stage("message/encode");
    private static readonly Stage SendStage = StageTimings.Stage("message/send and confirm");

    private readonly Action _step;
    private readonly EventDrivenEngine? _eventEngine;
    private readonly DeviceCommunications _communications;
    private readonly PublishLag _lag;
    private readonly GridMonitor? _grid;
    private readonly PowerCuts? _cuts;
    private readonly ScenarioDefinition? _scenario;
    private InteractiveWeather? _interactiveWeather;
    private readonly HashSet<ulong> _scriptedCommandIds;
    private readonly CityTelemetry _telemetry;
    private readonly bool[] _confirmedTelemetry;
    private readonly Task[] _telemetryLanes = new Task[TelemetryPublishWindow];
    private readonly ConcurrentQueue<DeviceCommand> _incoming = new();
    private readonly List<Publication> _outbox = [];
    private byte[]? _worldIdentity;
    private int _next;
    private int _nextScriptedCommand;

    internal CityRun(ReferenceEngine engine, DeviceCommunications communications, PublishLag lag,
        GridMonitor? grid = null, ScenarioDefinition? scenario = null, PowerCuts? cuts = null)
        : this(engine.State, () => engine.Step(), ScenarioEngine.Reference, communications, lag, grid, scenario, cuts)
    {
    }

    internal CityRun(EventDrivenEngine engine, DeviceCommunications communications, PublishLag lag,
        GridMonitor? grid, ScenarioDefinition? scenario = null, PowerCuts? cuts = null)
        : this(engine.State, () => engine.AdvanceTo(engine.State.SimTimeSeconds + 1),
            ScenarioEngine.EventDriven, communications, lag, grid, scenario, cuts)
    {
        _eventEngine = engine;
    }

    private CityRun(SimState state, Action step, ScenarioEngine engine, DeviceCommunications communications,
        PublishLag lag, GridMonitor? grid, ScenarioDefinition? scenario, PowerCuts? cuts)
    {
        State = state;
        Engine = engine;
        _step = step;
        _communications = communications;
        _lag = lag;
        _grid = grid;
        _cuts = cuts;
        _scenario = scenario;
        _scriptedCommandIds = scenario?.Dispatch.Select(command => command.CommandId).ToHashSet() ?? [];
        _telemetry = new CityTelemetry(state, communications);
        _confirmedTelemetry = new bool[state.City.CircuitCount];
    }

    internal SimState State { get; }

    internal ScenarioEngine Engine { get; }

    internal HomePlacement? Placement => _scenario?.Placement;

    internal uint RunId => _scenario?.File.RunId ?? 1;

    internal DateTime? LocalStart => _scenario?.LocalStart;

    internal double DefaultSpeed => _scenario?.File.Speed ?? 1;

    internal bool SupportsHeatSpike => _interactiveWeather is not null;
    internal long HeatSpikeEndSeconds => _interactiveWeather?.EndSeconds ?? -1;

    internal void InjectHeatSpike() => ApplyWeather(WeatherAdjustment.HeatSpike);

    internal void ApplyWeather(WeatherAdjustment adjustment)
    {
        if (_interactiveWeather is null)
        {
            throw new InvalidOperationException("A configured city is required for a heat spike.");
        }

        _interactiveWeather.Apply(State.SimTimeSeconds, adjustment);
    }

    internal Sky? Sky => _interactiveWeather?.Sky;

    /// <summary>Homes without power now.</summary>
    internal int HomesOut => _cuts?.HomesOut ?? 0;

    internal void ChangeSky(SkyKind kind) => _interactiveWeather?.ChangeSky(new SkyChange(State.SimTimeSeconds, kind));

    internal LiveWeatherStatus WeatherStatus()
    {
        bool active = _interactiveWeather is { } weather && weather.EndSeconds > State.SimTimeSeconds;
        WeatherSample conditions = _interactiveWeather?.Sample(State.SimTimeSeconds)
            ?? new WeatherSample(State.OutdoorC, State.IrradianceWPerM2);
        return new LiveWeatherStatus(State.SimTimeSeconds, conditions.OutdoorC, conditions.IrradianceWPerM2,
            active ? _interactiveWeather!.EndSeconds : -1,
            active ? _interactiveWeather!.DeltaC : 0,
            active ? _interactiveWeather!.SolarMultiplier : 1);
    }

    internal SimulationMetrics? Metrics { get; set; }

    internal PeriodicTimer? CreateTimer(TimeProvider wallClock)
    {
        TimeSpan interval = _scenario?.TickInterval ?? TimeSpan.FromSeconds(1);
        return interval == TimeSpan.Zero ? null : new PeriodicTimer(interval, wallClock);
    }

    internal bool Finished => _scenario is not null
        && State.SimTimeSeconds >= _scenario.File.DurationSeconds && _next == _outbox.Count;

    internal static CityRun LoadScenario(string path, PublishLag lag)
    {
        string fullPath = Path.GetFullPath(path);
        ScenarioDefinition scenario = ScenarioFile.Read(fullPath).Build(Path.GetDirectoryName(fullPath)!);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(scenario.CheckpointPath, fullPath, comparison))
        {
            throw new InvalidDataException("The checkpoint output must differ from the scenario file.");
        }

        SimState state = new(scenario.City, scenario.File.InitialBatterySocFraction);
        DeviceCommunications link = new(state, scenario.File.Seed);
        GridMonitor? grid = scenario.Ratings is { } ratings ? new GridMonitor(ratings) : null;
        PowerCuts? cuts = scenario.File.PowerCuts ? new PowerCuts(scenario.City, scenario.Ratings!.Circuits) : null;
        InteractiveWeather weather = new(scenario.BuildWeather(), scenario.BuildSky());
        GridBroadcasts? broadcasts = scenario.BuildGridBroadcasts();
        CityRun run;
        if (scenario.File.Engine == ScenarioEngine.EventDriven)
        {
            EventDrivenEngine engine = new(state, seed: scenario.File.Seed, utcOffsetSeconds: scenario.ScheduleOffsetSeconds,
                communications: link, gridObserver: grid, weather: weather, epochDayUtc: scenario.Epoch.DayOfWeek,
                broadcasts: broadcasts, relaxHeatingInWarmWeather: scenario.IsGeneratedCity,
                solarPanelsHeat: scenario.File.SolarPanelsHeat, powerCuts: cuts);
            run = new CityRun(engine, link, lag, grid, scenario, cuts);
        }
        else
        {
            ReferenceEngine engine = new(state, seed: scenario.File.Seed, utcOffsetSeconds: scenario.ScheduleOffsetSeconds,
                communications: link, gridObserver: grid, weather: weather, epochDayUtc: scenario.Epoch.DayOfWeek,
                broadcasts: broadcasts, relaxHeatingInWarmWeather: scenario.IsGeneratedCity,
                solarPanelsHeat: scenario.File.SolarPanelsHeat, powerCuts: cuts);
            run = new CityRun(engine, link, lag, grid, scenario, cuts);
        }

        run._interactiveWeather = weather;
        if (scenario.RestorePath is { } restore)
        {
            run.RestoreCheckpoint(restore);
        }

        return run;
    }

    internal static CityRun Load(string cityPath, string? gridPath, PublishLag lag)
    {
        string path = Path.GetFullPath(cityPath);
        SimState state = new(CityFile.ReadFile(path));
        string? ratingPath = string.IsNullOrWhiteSpace(gridPath) ? ScenarioFile.FindGridSidecar(path) : gridPath;
        GridMonitor? grid = ratingPath is null ? null : new GridMonitor(GridRatings.Load(state.City, ratingPath));
        DeviceCommunications link = new(state);
        InteractiveWeather weather = new(new ConstantWeather(state.OutdoorC, state.IrradianceWPerM2), CitySky.Over(state.City, seed: 1));
        EventDrivenEngine engine = new(state, communications: link, gridObserver: grid, weather: weather);
        return new CityRun(engine, link, lag, grid) { _interactiveWeather = weather };
    }

    internal bool HasGrid => _grid is not null;

    internal bool QueueCommand(string topic, DispatchCommand command)
    {
        if (!Topics.TryParse(topic, out TopicKind kind, out uint circuitId) || kind != TopicKind.Dispatch
            || !_telemetry.IsDeviceOnCircuit(command.DeviceId, circuitId)
            || command.CommandId == 0 || command.DurationSeconds == 0
            || _scriptedCommandIds.Contains(command.CommandId)
            || command.StartTimeSeconds > long.MaxValue - command.DurationSeconds
            || !float.IsFinite(command.SetpointKw))
        {
            return false;
        }

        _incoming.Enqueue(new DeviceCommand(command.CommandId, command.DeviceId, command.StartTimeSeconds,
            command.DurationSeconds, command.SetpointKw));
        return true;
    }

    internal async Task StepAndPublishAsync(
        Func<MqttApplicationMessage, CancellationToken, Task> send,
        Action<TelemetryBatch, Activity?>? reportPublished, ActivitySource? activitySource,
        CancellationToken cancellationToken, bool suppressOperationalTelemetry = false, double? clockSpeed = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Finished)
        {
            return;
        }

        if (_outbox.Count == _next)
        {
            _outbox.Clear();
            Array.Clear(_confirmedTelemetry);
            _next = 0;
            // Limit this boundary to commands already queued when it began.
            int ready = _incoming.Count;
            for (int i = 0; i < ready && _incoming.TryDequeue(out DeviceCommand command); i++)
            {
                _communications.Receive(command);
            }

            SubmitScriptedCommands();
            using (EngineStage.Measure())
            {
                if (Metrics is { } metrics)
                {
                    metrics.Tick(_step, Engine, State.City.HomeCount, _eventEngine);
                }
                else
                {
                    _step();
                }
            }

            using (CollectStage.Measure())
            {
                SealGridTransitions();
                _telemetry.Collect(_outbox, final: State.SimTimeSeconds >= _scenario?.File.DurationSeconds);
            }

            if (suppressOperationalTelemetry)
            {
                // A simulated operational outage drops telemetry and the clock. Settlement
                // intervals and grid safety messages still follow the reliable outbox.
                _outbox.RemoveAll(publication => publication.Message is TelemetryBatch);
            }
            else if (_scenario is not null || clockSpeed.HasValue)
            {
                double speed = clockSpeed ?? DefaultSpeed;
                _outbox.Add(new Publication(Topics.Clock,
                    ScenarioDefinition.CreateClock(RunId, State.SimTimeSeconds, speed)));
            }

            _lag.Seal(_outbox.Count);
            SavePeriodicCheckpoint();
        }

        using StageScope publishing = PublishStage.Measure();
        while (_next < _outbox.Count)
        {
            Publication publication = _outbox[_next];
            if (publication.Message is TelemetryBatch)
            {
                int end = _next;
                while (end < _outbox.Count && _outbox[end].Message is TelemetryBatch)
                {
                    end++;
                }

                await PublishTelemetryRunAsync(end, send, reportPublished, activitySource, cancellationToken)
                    .ConfigureAwait(false);
                _next = end;
            }
            else
            {
                await SendAsync(publication, send, null, cancellationToken).ConfigureAwait(false);
                _next++;
                AcknowledgePublication();
            }
        }
    }

    private void SubmitScriptedCommands()
    {
        if (_scenario is null)
        {
            return;
        }

        DeviceCommand[] commands = _scenario.Dispatch;
        while (_nextScriptedCommand < commands.Length
               && commands[_nextScriptedCommand].StartTimeSeconds == State.SimTimeSeconds)
        {
            _communications.Receive(commands[_nextScriptedCommand++]);
        }
    }

    private void SavePeriodicCheckpoint()
    {
        if (_scenario?.CheckpointPath is not { } path
            || State.SimTimeSeconds % _scenario.File.Snapshots!.EverySeconds!.Value != 0)
        {
            return;
        }

        try
        {
            SaveCheckpoint(path);
        }
        catch (IOException exception)
        {
            // A checkpoint failure is fatal. The MQTT retry loop must not swallow it.
            throw new InvalidOperationException($"Could not save checkpoint '{path}'.", exception);
        }
    }

    /// <summary>
    /// Sends the telemetry before <paramref name="end"/>, starting the next message as soon as any one is
    /// acknowledged. A failed message ends its lane; the rest finish, and a retry sends only what is missing.
    /// </summary>
    private async Task PublishTelemetryRunAsync(
        int end, Func<MqttApplicationMessage, CancellationToken, Task> send,
        Action<TelemetryBatch, Activity?>? reportPublished, ActivitySource? activitySource, CancellationToken ct)
    {
        int next = _next - 1;

        async Task RunLane()
        {
            int index;
            while ((index = Interlocked.Increment(ref next)) < end)
            {
                Publication publication = _outbox[index];
                TelemetryBatch batch = (TelemetryBatch)publication.Message;
                if (!_confirmedTelemetry[batch.CircuitId - 1])
                {
                    await PublishTelemetryAsync(publication, batch, send, reportPublished, activitySource, ct).ConfigureAwait(false);
                }
            }
        }

        for (int lane = 0; lane < _telemetryLanes.Length; lane++)
        {
            _telemetryLanes[lane] = RunLane();
        }

        await Task.WhenAll(_telemetryLanes).ConfigureAwait(false);
    }

    private async Task PublishTelemetryAsync(
        Publication publication, TelemetryBatch batch, Func<MqttApplicationMessage, CancellationToken, Task> send,
        Action<TelemetryBatch, Activity?>? reportPublished, ActivitySource? activitySource, CancellationToken ct)
    {
        using Activity? activity = activitySource?.StartActivity("publish telemetry batch");
        activity?.SetTag("circuit.id", batch.CircuitId);
        activity?.SetTag("batch.sequence", batch.Sequence);
        activity?.SetTag("batch.readings", batch.Readings.Count);
        await SendAsync(publication, send, activity, ct).ConfigureAwait(false);
        _confirmedTelemetry[batch.CircuitId - 1] = true;
        AcknowledgePublication();
        reportPublished?.Invoke(batch, activity);
    }

    private void AcknowledgePublication()
    {
        double seconds = _lag.Acknowledge();
        Metrics?.Acknowledged(seconds);
    }

    private void SealGridTransitions()
    {
        if (_grid is null)
        {
            return;
        }

        foreach (GridTransition change in _grid.Transitions)
        {
            _outbox.Add(new Publication(Topics.Constraints(change.CircuitId), CreateConstraint(change,
                State.CircuitNetKw[(int)change.CircuitId - 1])));
        }
    }

    internal static GridConstraint CreateConstraint(GridTransition change, double netKw) => new()
    {
        CircuitId = change.CircuitId,
        SimTimeSeconds = change.SimTimeSeconds,
        Constrained = change.Loading.Overloaded,
        LoadingFraction = change.Loading.LoadingFraction,
        OverloadMinutes = change.Loading.OverloadMinutes,
        RelievedByDischarge = change.Loading.Overloaded && netKw > 0,
    };

    internal static async Task SendAsync(
        Publication publication, Func<MqttApplicationMessage, CancellationToken, Task> send,
        Activity? activity, CancellationToken ct)
    {
        StageScope encoding = EncodeStage.Measure();
        int size = publication.Message.CalculateSize();
        byte[] payload = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            publication.Message.WriteTo(payload.AsSpan(0, size));
            encoding.Dispose();
            MqttApplicationMessageBuilder builder = new MqttApplicationMessageBuilder()
                .WithTopic(publication.Topic)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithPayloadSegment(new ArraySegment<byte>(payload, 0, size));
            if (activity is not null)
            {
                AddTraceContext(builder);
            }

            using (SendStage.Measure())
            {
                await send(builder.Build(), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    /// <summary>
    /// Attaches the trace context so ingest can continue this trace rather than start its own. MQTT
    /// carries nothing like HTTP's traceparent header by itself.
    /// </summary>
    internal static void AddTraceContext(MqttApplicationMessageBuilder builder)
    {
        Dictionary<string, string> carrier = [];
        TraceContextCarrier.Inject(carrier);
        foreach (KeyValuePair<string, string> field in carrier)
        {
            // The string overload is obsolete in MQTTnet 5; trace context is ASCII, and W3C
            // traceparent is defined over US-ASCII, so the encoding is exact rather than lossy.
            builder.WithUserProperty(field.Key, new ReadOnlyMemory<byte>(Encoding.ASCII.GetBytes(field.Value)));
        }
    }
}
