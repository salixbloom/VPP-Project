using System.Threading.Channels;
using Contracts.V1;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vpp.Dispatch;
using Vpp.Fleet;

namespace Vpp.Ingest;

/// <summary>
/// Runs the VPP through a day the utility has warned about (decision 0096). When the forecast expects a circuit
/// to need help, its batteries are charged from the grid straight away and held full for the call. During the day
/// a circuit that nears its limit anyway gets a backup call.
/// </summary>
internal sealed partial class GridReliefService(ILogger<GridReliefService> logger, GridNotice notice,
    DeviceRegistry registry, FleetState fleet, DispatchPublisherService dispatch, ClosedLoopDriver driver,
    BatteryCallMeter meter, ClockTracker clock) : BackgroundService
{
    internal const string Emergency = "Emergency";
    internal const string Access = "Access";

    private const int CheckSeconds = 300;
    private const uint BackupSeconds = 900;

    // Charge and hold orders outlast the hour, so the next one arrives before a battery is released.
    private const uint OrderSeconds = ReliefPlan.HourSeconds + CheckSeconds;
    private const double BackupAtShare = 0.95;
    private const double BackupToShare = 0.9;
    private const float FullFraction = 0.985f;

    /// <summary>Asked for above the target, because a battery delivers a little less than it stores.</summary>
    private const float DispatchMargin = 1.1f;

    private readonly Channel<long> _checks = Channel.CreateUnbounded<long>();
    private readonly Dictionary<uint, long> _busyUntil = [];
    private readonly List<CircuitDay> _circuits = [];
    private volatile IReadOnlyList<SettlementEvent> _access = [];
    private long _lastCheck = -1;
    private long _lastOrder = -1;

    /// <summary>The day's fees for access to each enrolled battery, once the day is planned.</summary>
    internal IReadOnlyList<SettlementEvent> AccessFees => _access;

    internal GridNotice Notice => notice;

    /// <summary>Hooked to <see cref="ClockTracker.Advanced"/>. Queues a check every five simulated minutes.</summary>
    internal void OnClockAdvanced(long now)
    {
        // Every tick until the city is known, so that charging starts at once.
        if (_circuits.Count == 0 || now / CheckSeconds != Interlocked.Read(ref _lastCheck) / CheckSeconds)
        {
            Interlocked.Exchange(ref _lastCheck, now);
            _checks.Writer.TryWrite(now);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        clock.Advanced += OnClockAdvanced;
        await foreach (long now in _checks.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await CheckAsync(now, stoppingToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One failed check must not end the day's plan.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogCheckFailed(now, ex.Message);
            }
        }
    }

    internal async Task CheckAsync(long now, CancellationToken ct)
    {
        if (_circuits.Count == 0)
        {
            PlanDay(now);
        }

        foreach (CircuitDay circuit in _circuits)
        {
            bool called = false;
            if (circuit.Call is { } planned && !circuit.Started && now >= planned.TriggerSimTimeSeconds)
            {
                circuit.Started = true;
                await CallAsync(circuit, planned, ct).ConfigureAwait(false);
                called = true;
            }

            double limit = notice.GridKwPerHome * (double)circuit.Homes;
            double load = circuit.Devices.Sum(device => (double)(fleet.Snapshot(device, now)?.LastPowerKw ?? 0f));
            if (!called && now >= circuit.BackupUntil && load > BackupAtShare * limit)
            {
                float extra = (float)(load - (BackupToShare * limit));
                await BackupAsync(circuit, now, extra, load, limit, ct).ConfigureAwait(false);
            }
        }

        if (_circuits.Count > 0 && now / ReliefPlan.HourSeconds != _lastOrder)
        {
            _lastOrder = now / ReliefPlan.HourSeconds;
            foreach (CircuitDay circuit in _circuits)
            {
                await PrepareAsync(circuit, now, ct).ConfigureAwait(false);
            }
        }
    }

    private void PlanDay(long now)
    {
        RegistrySnapshot known = registry.Snapshot();
        List<SettlementEvent> fees = [];
        foreach (IGrouping<uint, HomeInfo> homes in known.HomesByCircuit.OrderBy(group => group.Key))
        {
            DeviceInfo[] devices = [.. homes.SelectMany(home => known.DevicesByHome[home.HomeId])];
            DeviceInfo[] batteries = [.. devices.Where(device => device is { Kind: DeviceKind.Battery, Enrolled: true })
                .OrderBy(device => device.DeviceId)];
            int count = homes.Count();
            ReliefPlan? plan = ReliefPlan.For(notice, count,
                batteries.Sum(battery => (1 - battery.ReserveFloorFraction) * battery.CapacityKwh),
                batteries.Sum(battery => (double)battery.MaxDischargeKw));
            DispatchScheduleEntry? call = plan is null ? null
                : new(homes.Key, plan.StartSeconds, plan.TargetKw, plan.DurationSeconds, Terms(plan.TargetKw));
            if (call is not null)
            {
                driver.AddEmergency(call);
                LogPlanned(homes.Key, call.TargetKw, call.TriggerSimTimeSeconds, call.DurationSeconds);
            }

            _circuits.Add(new CircuitDay(homes.Key, count, [.. devices.Select(device => device.DeviceId)], batteries, call));
            fees.Add(new SettlementEvent(homes.Key, now, 86_400,
                [.. batteries.Select(battery => new EventDeviceDelivery(battery.DeviceId, battery.HomeId, battery.MaxDischargeKw, 0))],
                new MarketCallTerms(Access, 0, 0, notice.AccessUsdPerDay)));
        }

        _access = fees;
    }

    /// <summary>Charges the batteries waiting for a call, and holds the full ones, for the next hour.</summary>
    private async Task PrepareAsync(CircuitDay circuit, long now, CancellationToken ct)
    {
        if (circuit.Call is not { } call || now >= call.TriggerSimTimeSeconds + call.DurationSeconds)
        {
            return;
        }

        bool charging = now < call.TriggerSimTimeSeconds;
        var orders = circuit.Batteries.Where(battery => _busyUntil.GetValueOrDefault(battery.DeviceId) <= now)
            .GroupBy(battery => charging && !(fleet.Snapshot(battery.DeviceId, now)?.LastStateOfChargeFraction >= FullFraction)
                ? ReliefPlan.ChargeKw(notice, circuit.Homes, circuit.Batteries.Length, now, battery.MaxChargeKw) : 0f);
        foreach (var order in orders)
        {
            await dispatch.DispatchAsync([.. order.Select(battery => battery.DeviceId)], order.Key, now, OrderSeconds, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task CallAsync(CircuitDay circuit, DispatchScheduleEntry call, CancellationToken ct)
    {
        DispatchTargetResult result = await DischargeAsync(circuit, call.TargetKw, call.TriggerSimTimeSeconds,
            call.DurationSeconds, ct).ConfigureAwait(false);
        driver.RecordEmergency(new ClosedLoopFiring(call, new PoolDispatchAttempt(true, null, result)));
    }

    /// <summary>
    /// Offers what the free batteries can give towards an unforeseen need. The promise is what they accepted, never
    /// the whole need: a shortfall on power that was never there would only be a fine (decision 0097).
    /// </summary>
    private async Task BackupAsync(CircuitDay circuit, long now, float extraKw, double loadKw, double limitKw, CancellationToken ct)
    {
        DispatchTargetResult result = await DischargeAsync(circuit, extraKw, now, BackupSeconds, ct).ConfigureAwait(false);
        float promisedKw = Math.Min(extraKw, result.AchievedKw / DispatchMargin);
        if (promisedKw <= 0f)
        {
            return;
        }

        circuit.BackupUntil = now + BackupSeconds;
        DispatchScheduleEntry backup = new(circuit.Id, now, promisedKw, BackupSeconds, Terms(promisedKw));
        driver.AddEmergency(backup);
        driver.RecordEmergency(new ClosedLoopFiring(backup, new PoolDispatchAttempt(true, null, result)));
        LogBackup(circuit.Id, loadKw, limitKw, extraKw, promisedKw);
    }

    private async Task<DispatchTargetResult> DischargeAsync(
        CircuitDay circuit, float targetKw, long start, uint durationSeconds, CancellationToken ct)
    {
        long end = start + durationSeconds;
        uint[] ready = [.. circuit.Batteries.Select(battery => battery.DeviceId)
            .Where(battery => _busyUntil.GetValueOrDefault(battery) <= start)];
        meter.Begin(ready, start, end);
        DispatchTargetResult result = await dispatch.DispatchTargetAsync(ready, targetKw * DispatchMargin, start,
            durationSeconds, ct).ConfigureAwait(false);
        foreach (DispatchOutcome outcome in result.Outcomes.Where(outcome => outcome.Command is not null))
        {
            _busyUntil[outcome.DeviceId] = end;
        }

        return result;
    }

    private MarketCallTerms Terms(float kw) => new(Emergency, 0, kw, notice.EmergencyUsdPerKwh);

    private sealed class CircuitDay(uint id, int homes, uint[] devices, DeviceInfo[] batteries, DispatchScheduleEntry? call)
    {
        internal uint Id { get; } = id;
        internal int Homes { get; } = homes;
        internal uint[] Devices { get; } = devices;
        internal DeviceInfo[] Batteries { get; } = batteries;
        internal DispatchScheduleEntry? Call { get; } = call;
        internal bool Started { get; set; }
        internal long BackupUntil { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Planned a call on circuit {CircuitId} for {TargetKw} kW at {StartSeconds}s for {DurationSeconds}s")]
    private partial void LogPlanned(uint circuitId, float targetKw, long startSeconds, uint durationSeconds);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Circuit {CircuitId} is at {LoadKw} kW of {LimitKw} and needs {ExtraKw} kW less: backup call for {PromisedKw} kW")]
    private partial void LogBackup(uint circuitId, double loadKw, double limitKw, float extraKw, float promisedKw);

    [LoggerMessage(Level = LogLevel.Error, Message = "Grid relief check at {SimTimeSeconds}s failed: {Reason}")]
    private partial void LogCheckFailed(long simTimeSeconds, string reason);
}
