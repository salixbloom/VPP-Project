using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Occupants;
using Sim.Core.Thermal;

namespace Sim.Core.Engine;

/// <summary>
/// Advances households on per-region calendars using the reference control and physics kernels.
/// A household can sleep while its state and the inputs to those kernels are constant.
/// </summary>
public sealed class EventDrivenEngine
{
    private const int RebaseIntervalSeconds = 300;
    private readonly ReferenceEngine _kernel;
    private readonly PriorityQueue<int, long>[] _calendars;
    private readonly bool[] _requiresSecondTicks;
    private readonly DeviceRow[] _batteries;
    private readonly DeviceRow[] _chargers;
    private readonly ThermalCoast[] _coasting;
    private readonly long[] _homeUpdates;
    private readonly ParallelOptions _parallelOptions;
    private readonly Action<int> _advanceRegion;
    private readonly ulong _seed;
    private readonly int _utcOffsetSeconds;
    private readonly IEventWeatherSource? _eventWeather;
    private readonly bool _observeEverySecond;
    private readonly bool _meterEverySecond;
    private readonly GridBroadcasts? _broadcasts;
    private readonly DeviceEventCalendar _deviceCalendar;
    private WeatherSample _manualWeather;
    private long _nextWeatherChange;
    private long _nextGridChange;
    private long _nextRebase;
    private long _denseHomeUpdates;
    private ulong _checkpointRevision;

    /// <summary>Creates an event engine over a fresh or materialized simulation state.</summary>
    public EventDrivenEngine(
        SimState state,
        RegionPartition? partition = null,
        int maxDegreeOfParallelism = -1,
        ulong seed = 1,
        int utcOffsetSeconds = -8 * 3600,
        DeviceCommunications? communications = null,
        IGridObserver? gridObserver = null,
        IWeatherSource? weather = null,
        DayOfWeek epochDayUtc = DayOfWeek.Monday,
        GridBroadcasts? broadcasts = null,
        bool relaxHeatingInWarmWeather = false,
        bool solarPanelsHeat = false,
        PowerCuts? powerCuts = null)
    {
        _kernel = new ReferenceEngine(state, partition, maxDegreeOfParallelism, seed, utcOffsetSeconds,
            communications, gridObserver, weather, epochDayUtc, broadcasts, relaxHeatingInWarmWeather, solarPanelsHeat, powerCuts);
        _broadcasts = broadcasts;
        _seed = seed;
        _utcOffsetSeconds = utcOffsetSeconds;
        _eventWeather = weather as IEventWeatherSource;
        _observeEverySecond = gridObserver is not null || powerCuts is not null;
        _parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism };
        _advanceRegion = AdvanceRegion;

        _requiresSecondTicks = new bool[state.City.HomeCount];
        _batteries = new DeviceRow[state.City.HomeCount];
        _chargers = new DeviceRow[state.City.HomeCount];

        for (int index = 0; index < state.City.Devices.Count; index++)
        {
            DeviceTable table = state.City.Devices[index];
            switch (table.Kind)
            {
                case DeviceKind.BaseLoad:
                case DeviceKind.Lighting:
                case DeviceKind.WaterHeater:
                case DeviceKind.SolarPv when solarPanelsHeat:
                    foreach (int home in table.HomeIndices)
                    {
                        _requiresSecondTicks[home] = true;
                    }

                    break;
                case DeviceKind.Battery:
                    IndexStorage(table, state.Devices[index], _batteries);
                    break;
                case DeviceKind.EvCharger:
                    IndexStorage(table, state.Devices[index], _chargers);
                    break;
            }
        }

        // Links can deliver commands or progress a ramp at any second. Weather that
        // cannot declare a constant interval also has to be sampled at every tick.
        _meterEverySecond = communications is not null || weather is not null and not IEventWeatherSource
            || _requiresSecondTicks.All(required => required);
        _deviceCalendar = _kernel.ScheduleDeviceControls();
        _coasting = new ThermalCoast[_meterEverySecond || _observeEverySecond ? 0 : state.City.HomeCount];

        _calendars = new PriorityQueue<int, long>[_meterEverySecond ? 0 : _kernel.Partition.RegionCount];
        _homeUpdates = new long[_calendars.Length];
        for (int region = 0; region < _calendars.Length; region++)
        {
            _calendars[region] = new PriorityQueue<int, long>(_kernel.Partition.HomeRanges[region].Count);
        }

        ResetCalendar();
    }

    /// <summary>The fully materialized state at the current completed second.</summary>
    public SimState State => _kernel.State;

    internal long HomeUpdates => _denseHomeUpdates + _homeUpdates.Sum();

    /// <summary>Counts controller evaluations and avoided work on the per-second metering path.</summary>
    public DeviceEventStatistics Statistics => _deviceCalendar.Statistics;

    /// <summary>Advances through events strictly before the requested completed boundary.</summary>
    public void AdvanceTo(long endSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(endSeconds, State.SimTimeSeconds);
        if (_meterEverySecond)
        {
            while (State.SimTimeSeconds < endSeconds)
            {
                _kernel.Step();
                _denseHomeUpdates += State.City.HomeCount;
            }

            return;
        }

        if (_checkpointRevision != State.CheckpointRevision)
        {
            ResetCalendar();
        }

        if (_eventWeather is null)
        {
            WeatherSample current = new(State.OutdoorC, State.IrradianceWPerM2);
            if (BitConverter.SingleToInt32Bits(current.OutdoorC) != BitConverter.SingleToInt32Bits(_manualWeather.OutdoorC)
                || BitConverter.SingleToInt32Bits(current.IrradianceWPerM2) != BitConverter.SingleToInt32Bits(_manualWeather.IrradianceWPerM2))
            {
                _manualWeather = current;
                WakeAll(State.SimTimeSeconds);
            }
        }

        while (State.SimTimeSeconds < endSeconds)
        {
            long now = State.SimTimeSeconds;
            if (now == _nextWeatherChange)
            {
                long nextChange = _eventWeather!.NextChangeAfter(now);
                if (nextChange <= now)
                {
                    throw new InvalidOperationException("A weather change must be strictly after the current second.");
                }

                _nextWeatherChange = nextChange;
                WakeAll(now);
            }

            if (now == _nextGridChange)
            {
                _nextGridChange = _broadcasts!.NextAfter(now);
                WakeAll(now);
            }

            long next = NextWork(endSeconds);
            if (next > now)
            {
                State.SimTimeSeconds = next;
                continue;
            }

            _kernel.BeginStep(1);
            if (_calendars.Length == 1 || _parallelOptions.MaxDegreeOfParallelism == 1)
            {
                for (int region = 0; region < _calendars.Length; region++)
                {
                    AdvanceRegion(region);
                }
            }
            else
            {
                Parallel.For(0, _calendars.Length, _parallelOptions, _advanceRegion);
            }

            if (now >= _nextRebase)
            {
                _kernel.AggregateTransformers(new RegionRange(0, State.City.TransformerCount));
                _nextRebase = SaturatingAdd(now, RebaseIntervalSeconds);
            }

            _kernel.CompleteStep(now + 1);
            if (_kernel.PowerCutsChanged)
            {
                WakeAll(now + 1);
            }
        }

        for (int home = 0; home < _coasting.Length; home++)
        {
            Materialize(home, endSeconds);
        }
    }

    private void ResetCalendar()
    {
        long now = State.SimTimeSeconds;
        _checkpointRevision = State.CheckpointRevision;
        Array.Clear(_coasting);
        _nextRebase = now;
        _nextGridChange = _broadcasts?.NextAfter(now) ?? long.MaxValue;
        _nextWeatherChange = now;
        if (_eventWeather is null)
        {
            _nextWeatherChange = long.MaxValue;
            _manualWeather = new WeatherSample(State.OutdoorC, State.IrradianceWPerM2);
            WakeAll(now);
        }
    }

    private void IndexStorage(DeviceTable table, DeviceState state, DeviceRow[] homes)
    {
        for (int row = 0; row < table.Count; row++)
        {
            int home = table.HomeIndices[row];
            if (homes[home].State is not null)
            {
                // Keep arbitrary multiple-device rows on the one-second path.
                _requiresSecondTicks[home] = true;
            }

            homes[home] = new DeviceRow(state, row);
        }
    }

    private long NextWork(long endSeconds)
    {
        if (_observeEverySecond)
        {
            return State.SimTimeSeconds;
        }

        long next = Math.Min(endSeconds, Math.Min(_nextWeatherChange, _nextGridChange));
        foreach (PriorityQueue<int, long> calendar in _calendars)
        {
            if (calendar.TryPeek(out _, out long due))
            {
                next = Math.Min(next, due);
            }
        }

        return next;
    }

    private void WakeAll(long now)
    {
        for (int region = 0; region < _calendars.Length; region++)
        {
            PriorityQueue<int, long> calendar = _calendars[region];
            calendar.Clear();
            RegionRange homes = _kernel.Partition.HomeRanges[region];
            for (int home = homes.Start; home < homes.End; home++)
            {
                calendar.Enqueue(home, now);
            }
        }
    }

    private void AdvanceRegion(int region)
    {
        _deviceCalendar.RefreshOccupants(region);
        long now = State.SimTimeSeconds;
        PriorityQueue<int, long> calendar = _calendars[region];
        while (calendar.TryPeek(out int home, out long time) && time == now)
        {
            calendar.Dequeue();
            if (_coasting.Length != 0)
            {
                Materialize(home, now);
                _coasting[home] = default;
            }

            int indoor = BitConverter.SingleToInt32Bits(State.HomeIndoorC[home]);
            HvacMode mode = State.HomeHvacMode[home];
            float previousKw = State.HomeNetKw[home];
            DeviceRow battery = _batteries[home];
            DeviceRow charger = _chargers[home];
            float previousStored = battery.StoredFraction;
            double previousNeed = charger.RemainingNeed;

            _kernel.AdvanceHomes(new RegionRange(home, 1));
            _homeUpdates[region]++;
            int transformer = State.City.HomeTransformerIndex[home];
            State.TransformerNetKwWritable[transformer] += (double)State.HomeNetKw[home] - previousKw;

            // In the eligible kernels, unchanged rounded state and unchanged inputs
            // imply the same state and output on every repeated one-second step.
            bool stable = !_requiresSecondTicks[home] && mode == State.HomeHvacMode[home]
                && indoor == BitConverter.SingleToInt32Bits(State.HomeIndoorC[home])
                && battery.PowerKw == 0f && previousStored == battery.StoredFraction
                && charger.PowerKw == 0f && previousNeed == charger.RemainingNeed;
            long due = now + 1;
            if (stable)
            {
                due = NextScheduleChange(home, now);
            }
            else if (_coasting.Length != 0 && !_requiresSecondTicks[home]
                && battery.State is null && charger.State is null
                && _deviceCalendar.TryThermalCoast(home, out DeviceEventCalendar.ThermalInterval interval, out long seconds))
            {
                due = Math.Min(NextScheduleChange(home, now), DeviceDeadlines.At(due, seconds));
                _coasting[home] = new ThermalCoast(now + 1, interval.SteadyC, interval.Decay);
            }

            calendar.Enqueue(home, due);
        }
    }

    private void Materialize(int home, long now)
    {
        ref ThermalCoast coast = ref _coasting[home];
        if (coast.FirstSecond == 0 || coast.FirstSecond >= now)
        {
            return;
        }

        float indoor = State.HomeIndoorC[home];
        // Keep the reference's round-to-float behavior in each elapsed second.
        // Only the temperature is propagated when controls and power are constant.
        for (long second = coast.FirstSecond; second < now; second++)
        {
            indoor = ThermalModel.AdvanceWithConstantInputs(indoor, coast.SteadyC, coast.Decay);
        }

        State.HomeIndoorCWritable[home] = indoor;
        coast = coast with { FirstSecond = now };
    }

    private readonly record struct ThermalCoast(long FirstSecond, double SteadyC, double Decay);

    private long NextScheduleChange(int home, long now)
    {
        int localSecond = Occupancy.LocalSecondOfDay(now, _utcOffsetSeconds);
        int next = ThermostatSchedule.SecondsPerDay;
        City city = State.City;
        if (city.Thermostats.IsEmpty)
        {
            foreach (SetpointWindow window in HomeArchetype.All[city.HomeArchetypeIndex[home]].Schedule.Windows)
            {
                if (window.StartSecondOfDay > localSecond)
                {
                    next = window.StartSecondOfDay;
                    break;
                }
            }
        }
        else
        {
            next = ((localSecond / 3600) + 1) * 3600;
        }

        OccupancyProfile profile = OccupancyProfile.All[city.HomeScheduleIndex[home]];
        if (profile.AwayDuringDay)
        {
            uint homeId = city.HomeIds[home];
            long day = Occupancy.LocalDay(now, _utcOffsetSeconds);
            if (!Occupancy.IsOnVacation(_seed, homeId, profile, day))
            {
                int departure = Occupancy.DepartureSecond(_seed, homeId, profile, day);
                int arrival = Occupancy.ReturnSecond(_seed, homeId, profile, day);
                if (localSecond < departure)
                {
                    next = Math.Min(next, departure);
                }
                else if (localSecond < arrival)
                {
                    next = Math.Min(next, arrival);
                }
            }
        }

        // Vacation status can change at midnight even for a full-time occupant.
        return SaturatingAdd(now, next - localSecond);
    }

    private readonly record struct DeviceRow(DeviceState? State, int Row)
    {
        internal float StoredFraction => State is null ? 0f : State.StateOfChargeFraction[Row];
        internal double RemainingNeed => State is null ? 0.0 : State.RemainingNeedKwh[Row];
        internal float PowerKw => State is null ? 0f : State.PowerKw[Row];
    }

    private static long SaturatingAdd(long now, int seconds) =>
        now > long.MaxValue - seconds ? long.MaxValue : now + seconds;
}
