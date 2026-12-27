using Sim.Core.Cities;
using Sim.Core.Devices;
using Sim.Core.Occupants;
using Sim.Core.Thermal;

namespace Sim.Core.Engine;

/// <summary>Device control deadlines on the one-second metering path.</summary>
internal sealed class DeviceEventCalendar
{
    private readonly SimState _state;
    private readonly RegionPartition _partition;
    private readonly ulong _seed;
    private readonly int _utcOffsetSeconds;
    private readonly PriorityQueue<int, long>[] _occupancy;
    private readonly bool[] _atHome;
    private readonly long[] _occupancyDeadline;
    private readonly ThermalInterval[] _thermal;
    private readonly long[] _thermalDeadlines;
    private int _outdoorBits;
    private readonly double[] _thermalDecay;
    private readonly EvInterval[][] _chargers;
    private readonly long[][] _batteries;
    private readonly long[] _occupancyEvaluations;
    private readonly long[] _thermalEvaluations;
    private readonly long[] _chargerEvaluations;
    private readonly long[] _unconstrainedBatterySteps;
    private readonly int[] _homeRegion;
    private ulong _checkpointRevision;
    private GridBroadcast _gridInput;

    internal DeviceEventCalendar(SimState state, RegionPartition partition, ulong seed, int offset)
    {
        _state = state;
        _partition = partition;
        _seed = seed;
        _utcOffsetSeconds = offset;
        City city = state.City;
        int homeCount = city.HomeCount;
        _atHome = new bool[homeCount];
        _occupancyDeadline = new long[homeCount];
        _thermal = new ThermalInterval[homeCount];
        _thermalDeadlines = new long[homeCount];
        _thermalDecay = new double[HomeArchetype.All.Length];
        for (int index = 0; index < _thermalDecay.Length; index++)
        {
            HomeArchetype archetype = HomeArchetype.All[index];
            _thermalDecay[index] = ThermalModel.DecayFactor(archetype.ResistanceCPerKw, archetype.CapacityKwhPerC, 1);
        }

        _chargers = new EvInterval[city.Devices.Count][];
        _batteries = new long[city.Devices.Count][];
        for (int table = 0; table < city.Devices.Count; table++)
        {
            DeviceTable devices = city.Devices[table];
            _chargers[table] = devices.Kind == DeviceKind.EvCharger ? new EvInterval[devices.Count] : [];
            _batteries[table] = devices.Kind == DeviceKind.Battery ? new long[devices.Count] : [];
        }

        _homeRegion = new int[homeCount];
        _occupancy = new PriorityQueue<int, long>[partition.RegionCount];
        _occupancyEvaluations = new long[partition.RegionCount];
        _thermalEvaluations = new long[partition.RegionCount];
        _chargerEvaluations = new long[partition.RegionCount];
        _unconstrainedBatterySteps = new long[partition.RegionCount];
        for (int region = 0; region < partition.RegionCount; region++)
        {
            RegionRange homes = partition.HomeRanges[region];
            _homeRegion.AsSpan(homes.Start, homes.Count).Fill(region);
            _occupancy[region] = new PriorityQueue<int, long>(homes.Count);
        }

        Reset();
    }

    internal DeviceEventStatistics Statistics => new(
        _occupancyEvaluations.Sum(), _thermalEvaluations.Sum(), _chargerEvaluations.Sum(), _unconstrainedBatterySteps.Sum());

    internal void BeginStep(GridBroadcast input)
    {
        if (_checkpointRevision != _state.CheckpointRevision)
        {
            Reset();
        }

        int outdoorBits = BitConverter.SingleToInt32Bits(_state.OutdoorC);
        if (outdoorBits != _outdoorBits)
        {
            // A broadcast expires all thermal forecasts in one bulk pass. Each
            // region calculates the new forecasts from its own home state.
            _thermalDeadlines.AsSpan().Fill(_state.SimTimeSeconds);
            _outdoorBits = outdoorBits;
        }

        if (input != _gridInput)
        {
            foreach (long[] deadlines in _batteries)
            {
                Array.Clear(deadlines);
            }

            _gridInput = input;
        }
    }

    internal void RefreshOccupants(int region)
    {
        long now = _state.SimTimeSeconds;
        PriorityQueue<int, long> queue = _occupancy[region];
        while (queue.TryPeek(out int home, out long due) && due <= now)
        {
            queue.Dequeue();
            uint id = _state.City.HomeIds[home];
            OccupancyProfile profile = OccupancyProfile.All[_state.City.HomeScheduleIndex[home]];
            _atHome[home] = Occupancy.IsHome(_seed, id, profile, now, _utcOffsetSeconds);
            _occupancyEvaluations[region]++;
            long next = NextOccupancyChange(_seed, id, profile, now, _utcOffsetSeconds);
            _occupancyDeadline[home] = next;
            queue.Enqueue(home, next);
        }
    }

    internal bool AtHome(int home) => _atHome[home];

    internal static long NextOccupancyChange(ulong seed, uint id, OccupancyProfile profile, long now, int offset)
    {
        int local = Occupancy.LocalSecondOfDay(now, offset);
        int next = Occupancy.SecondsPerDay;
        if (profile.AwayDuringDay)
        {
            long day = Occupancy.LocalDay(now, offset);
            if (!Occupancy.IsOnVacation(seed, id, profile, day))
            {
                int departure = Occupancy.DepartureSecond(seed, id, profile, day);
                int arrival = Occupancy.ReturnSecond(seed, id, profile, day);
                next = local < departure ? departure : local < arrival ? arrival : next;
            }
        }

        return DeviceDeadlines.At(now, next - local);
    }

    internal ThermalInterval ThermalAt(int home, SetpointWindow setpoints, float gain)
    {
        long now = _state.SimTimeSeconds;
        ref ThermalInterval cached = ref _thermal[home];
        if (cached.Valid && cached.EvaluatedAt == now)
        {
            return cached;
        }

        int index = _state.City.HomeArchetypeIndex[home];
        HomeArchetype archetype = HomeArchetype.All[index];
        float outdoor = _state.OutdoorC;
        float indoor = _state.HomeIndoorC[home];
        HvacMode mode = Thermostat.Next(_state.HomeHvacMode[home], indoor, setpoints, archetype.DeadbandC);
        bool backupDroop = mode == HvacMode.Heating && archetype.Equipment.BackupCapacityKw > 0
            && setpoints.HeatingC - indoor > archetype.Equipment.SecondStageDroopC;

        // The exact rounded state catches a crossing even if float drift advances it
        // relative to the continuous forecast.
        if (!cached.Valid || now >= _thermalDeadlines[home] || cached.GainKw != gain
            || cached.Setpoints != setpoints || cached.Mode != mode || cached.BackupDroop != backupDroop)
        {
            HvacOutput hvac = HomeThermalStep.ChooseOutput(archetype, indoor, mode, outdoor, gain, setpoints);
            double steady = ThermalModel.SteadyStateC(outdoor, hvac.ThermalKw + gain, archetype.ResistanceCPerKw);
            double tau = archetype.ResistanceCPerKw * (double)archetype.CapacityKwhPerC * 3600;
            float half = archetype.DeadbandC / 2f;
            float limit = mode switch
            {
                HvacMode.Heating => setpoints.HeatingC + half,
                HvacMode.Cooling => setpoints.CoolingC - half,
                _ => steady > indoor ? setpoints.CoolingC + half : setpoints.HeatingC - half,
            };
            long seconds = DeviceDeadlines.ThermalSeconds(indoor, steady, limit, tau);
            if (mode == HvacMode.Heating && archetype.Equipment.BackupCapacityKw > 0)
            {
                seconds = Math.Min(seconds, DeviceDeadlines.ThermalSeconds(
                    indoor, steady, setpoints.HeatingC - archetype.Equipment.SecondStageDroopC, tau));
            }

            _thermalDeadlines[home] = DeviceDeadlines.At(now, Math.Max(1, seconds));
            cached = new ThermalInterval(true, now, gain, setpoints, mode, backupDroop, hvac, steady, _thermalDecay[index]);
            _thermalEvaluations[_homeRegion[home]]++;
        }
        else
        {
            cached.EvaluatedAt = now;
        }

        return cached;
    }

    internal bool TryThermalCoast(int home, out ThermalInterval interval, out long seconds)
    {
        interval = _thermal[home];
        HomeArchetype archetype = HomeArchetype.All[_state.City.HomeArchetypeIndex[home]];
        double indoor = _state.HomeIndoorC[home];
        float half = archetype.DeadbandC / 2f;
        double low = interval.Mode switch
        {
            HvacMode.Heating => double.NegativeInfinity,
            HvacMode.Cooling => interval.Setpoints.CoolingC - half,
            _ => interval.Setpoints.HeatingC - half,
        };
        double high = interval.Mode switch
        {
            HvacMode.Heating => interval.Setpoints.HeatingC + half,
            HvacMode.Cooling => double.PositiveInfinity,
            _ => interval.Setpoints.CoolingC + half,
        };

        float magnitude = (float)Math.Max(Math.Max(Math.Abs(indoor), Math.Abs(interval.SteadyC)), 1d);
        double ulp = (double)MathF.BitIncrement(magnitude) - magnitude;
        if (!double.IsFinite(ulp) || interval.Decay is <= 0 or >= 1)
        {
            seconds = 0;
            return false;
        }

        if (interval.Mode == HvacMode.Heating && archetype.Equipment.BackupCapacityKw > 0)
        {
            double backupBoundary = (double)interval.Setpoints.HeatingC - archetype.Equipment.SecondStageDroopC;
            double margin = 2d * ulp;
            if (interval.BackupDroop)
            {
                high = Math.Min(high, backupBoundary - margin);
            }
            else
            {
                low = Math.Max(low, backupBoundary + margin);
            }
        }

        if (!(low < indoor && indoor < high))
        {
            seconds = 0;
            return false;
        }

        // Bound the rounded recurrence by two exponentials. A whole float
        // increment per second covers rounding back to float and the double
        // arithmetic in the one-second kernel. Shift the steady point by the
        // geometric sum of that error to forecast the earliest safe wakeup.
        double allowance = ulp / (1d - interval.Decay);
        double tau = -1d / Math.Log(interval.Decay);
        long lower = DeviceDeadlines.ThermalSeconds(indoor, interval.SteadyC - allowance, low, tau);
        long upper = DeviceDeadlines.ThermalSeconds(indoor, interval.SteadyC + allowance, high, tau);
        seconds = Math.Min(lower, upper) - 1;
        return seconds > 0;
    }

    internal bool TryEvPower(int table, int row, EvChargerSpec spec, double need, out float power)
    {
        EvInterval cached = _chargers[table][row];
        power = cached.PowerKw;
        return _state.SimTimeSeconds < cached.Deadline && (power == 0f || need >= EvEnergyPerSecond(spec));
    }

    internal void RememberEv(int home, int table, int row, EvChargerSpec spec, float power, double need)
    {
        long now = _state.SimTimeSeconds;
        long deadline = now + 1;
        if (power == 0f)
        {
            deadline = _occupancyDeadline[home];
        }
        else if (power == spec.MaxPowerKw)
        {
            long seconds = DeviceDeadlines.EvSecondsUntilPowerLimit(need, EvEnergyPerSecond(spec));
            deadline = Math.Min(_occupancyDeadline[home], DeviceDeadlines.At(now, Math.Max(1, seconds)));
        }

        _chargers[table][row] = new EvInterval(deadline, power);
        _chargerEvaluations[_homeRegion[home]]++;
    }

    internal bool IsBatteryInsideLimits(int table, int row, BatterySpec spec, float fraction)
    {
        ref long next = ref _batteries[table][row];
        long now = _state.SimTimeSeconds;
        if (now >= next)
        {
            next = DeviceDeadlines.At(now, DeviceDeadlines.BatterySecondsUntilPowerLimit(spec, fraction));
        }

        bool inside = now < next;
        if (inside)
        {
            _unconstrainedBatterySteps[_homeRegion[_state.City.Devices[table].HomeIndices[row]]]++;
        }

        return inside;
    }

    private static double EvEnergyPerSecond(EvChargerSpec spec) =>
        spec.MaxPowerKw * (1.0 / 3600.0) * spec.ChargeEfficiency;

    private void Reset()
    {
        _checkpointRevision = _state.CheckpointRevision;
        Array.Clear(_thermal);
        foreach (EvInterval[] rows in _chargers)
        {
            Array.Clear(rows);
        }

        foreach (long[] rows in _batteries)
        {
            Array.Clear(rows);
        }

        for (int region = 0; region < _occupancy.Length; region++)
        {
            PriorityQueue<int, long> queue = _occupancy[region];
            queue.Clear();
            RegionRange homes = _partition.HomeRanges[region];
            for (int home = homes.Start; home < homes.End; home++)
            {
                queue.Enqueue(home, _state.SimTimeSeconds);
            }
        }
    }

    private readonly record struct EvInterval(long Deadline, float PowerKw);

    internal record struct ThermalInterval(bool Valid, long EvaluatedAt, float GainKw,
        SetpointWindow Setpoints, HvacMode Mode, bool BackupDroop, HvacOutput Output,
        double SteadyC, double Decay);
}
