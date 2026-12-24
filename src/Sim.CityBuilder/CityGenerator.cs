using Sim.Core.Cities;
using Sim.Core.Devices;
using Sim.Core.Occupants;
using Sim.Core.Thermal;

namespace Sim.CityBuilder;

/// <summary>
/// Builds a <see cref="City"/> from <see cref="CityParameters"/> (<c>PLAN.md</c> 1.1).
/// <para>
/// The whole method is deterministic and order-fixed: homes are assigned to circuits and
/// transformers by arithmetic, and every random decision is a pure hash of
/// (seed, stream, home index) via <see cref="SplitMix64"/>. There is no mutable RNG state, so
/// nothing about the order this code happens to run in can affect the result.
/// </para>
/// </summary>
internal static class CityGenerator
{
    /// <summary>
    /// Nameplate values per device kind. <b>Placeholders, not measured.</b> Round numbers so nobody
    /// mistakes them for data: <c>PLAN.md</c> 1.3 (thermal/HVAC) and 1.4 (devices) own the real device models and 1.13 owns
    /// validation against reality. They are here because the file format needs columns to hold and
    /// the engine needs limits to clamp against.
    /// </summary>
    private static (float MaxChargeKw, float MaxDischargeKw, double CapacityKwh) Nameplate(
        DeviceKind kind) => kind switch
        {
            // Decision 0001: max charge draws (positive), max discharge is the export magnitude.
            DeviceKind.Battery => (5.0f, 5.0f, 13.5),
            DeviceKind.EvCharger => (7.2f, 0.0f, 0.0),

            // PV never draws, so its charge limit is zero and its export limit is the array size.
            DeviceKind.SolarPv => (0.0f, 6.0f, 0.0),
            DeviceKind.HeatPump => (4.0f, 0.0f, 0.0),

            // A water heater's tank stores energy thermally. Capacity is carried in kWh so the
            // dispatch model can treat it as storage; 1.4 owns the thermal conversion.
            DeviceKind.WaterHeater => (4.5f, 0.0f, 10.0),
            DeviceKind.BaseLoad => (0.0f, 0.0f, 0.0),
            DeviceKind.Lighting => (Lighting.PeakKw, 0.0f, 0.0),
            _ => (0.0f, 0.0f, 0.0),
        };

    /// <summary>
    /// Generates a city.
    /// </summary>
    /// <param name="parameters">The city parameters. Validated first.</param>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is not positive or not a fraction.</exception>
    /// <exception cref="ArgumentException">The topology cannot hold the requested homes.</exception>
    internal static City Generate(CityParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        parameters.Validate();

        int homeCount = parameters.HomeCount;
        int circuitCount = parameters.CircuitCount;
        int transformerCount = parameters.CircuitHomes is { } placed
            ? placed.Sum(homes => HomePlacement.TransformersFor(homes, parameters.HomesPerTransformer))
            : circuitCount * parameters.TransformersPerCircuit;

        uint[] homeIds = new uint[homeCount];
        int[] homeTransformerIndex = new int[homeCount];
        int[] homeCircuitIndex = new int[homeCount];
        int[] transformerCircuitIndex = new int[transformerCount];
        int[] circuitSubstationIndex = new int[circuitCount];
        RegionRange[] circuitRanges = new RegionRange[circuitCount];
        RegionRange[] transformerRanges = new RegionRange[transformerCount];

        // Homes are laid out circuit by circuit and, within a circuit, transformer by transformer.
        // Because the loops below walk in exactly that order and assign consecutive indices, the
        // sort decision 0006 requires is established by CONSTRUCTION rather than by a sort call -
        // there is no point at which the array is unsorted. The property tests still assert it,
        // because "by construction" is a claim about code that can be edited.
        int homeIndex = 0;
        int transformerIndex = 0;

        for (int circuit = 0; circuit < circuitCount; circuit++)
        {
            int circuitStart = homeIndex;

            // Evenly distribute homes across circuits, giving the remainder to the lowest-numbered
            // circuits. Integer division alone would lose up to circuitCount-1 homes, which would
            // silently produce a city smaller than requested.
            // Homes placed on parcels already know their circuit.
            int homesInCircuit = parameters.CircuitHomes?[circuit] ?? DistributeEvenly(homeCount, circuitCount, circuit);

            // Decision 0006: every circuit belongs to exactly one substation. Spread circuits over
            // substations the same way, so a substation's circuits are also contiguous.
            circuitSubstationIndex[circuit] = AssignEvenly(circuit, circuitCount, parameters.SubstationCount);

            int transformersInCircuit = parameters.CircuitHomes is null
                ? parameters.TransformersPerCircuit
                : HomePlacement.TransformersFor(homesInCircuit, parameters.HomesPerTransformer);
            int homesPlacedInCircuit = 0;

            for (int t = 0; t < transformersInCircuit; t++)
            {
                transformerCircuitIndex[transformerIndex] = circuit;

                int transformerStart = homeIndex;

                // Spread the circuit's homes across its transformers, capped by the nameplate
                // homes-per-transformer. Validate() has already guaranteed the capacity exists, so
                // the cap can only bite when distribution is uneven.
                int homesOnTransformer = Math.Min(
                    DistributeEvenly(homesInCircuit, transformersInCircuit, t),
                    parameters.HomesPerTransformer);

                // Never place more than the circuit has left: the min() above can only reduce a
                // share, so the last transformers absorb what rounding left over.
                homesOnTransformer = Math.Min(homesOnTransformer, homesInCircuit - homesPlacedInCircuit);

                for (int h = 0; h < homesOnTransformer; h++)
                {
                    // Ids are 1-based so that zero stays available as "unset" on the wire, matching
                    // how proto3 decodes an absent field.
                    homeIds[homeIndex] = (uint)(homeIndex + 1);
                    homeTransformerIndex[homeIndex] = transformerIndex;
                    homeCircuitIndex[homeIndex] = circuit;
                    homeIndex++;
                }

                homesPlacedInCircuit += homesOnTransformer;
                transformerRanges[transformerIndex] =
                    new RegionRange(transformerStart, homesOnTransformer);
                transformerIndex++;
            }

            // Any homes rounding left unplaced would silently shrink the city, so this is checked
            // rather than assumed. It is an invariant failure, not bad input - Validate() has
            // already accepted the parameters - so it throws rather than returning a short city.
            if (homesPlacedInCircuit != homesInCircuit)
            {
                throw new InvalidOperationException(
                    $"Circuit {circuit} was allotted {homesInCircuit} homes but placed " +
                    $"{homesPlacedInCircuit}. The distribution arithmetic in " +
                    $"{nameof(CityGenerator)} is wrong, or capacity validation let through a " +
                    "topology that cannot hold its homes.");
            }

            circuitRanges[circuit] = new RegionRange(circuitStart, homeIndex - circuitStart);
        }

        if (homeIndex != homeCount)
        {
            throw new InvalidOperationException(
                $"Placed {homeIndex} homes but {homeCount} were requested.");
        }

        List<DeviceTable> devices = BuildDeviceTables(parameters, homeCount);
        int[] homeArchetypeIndex = AssignArchetypes(parameters, homeIds);
        int[] homeScheduleIndex = AssignSchedules(parameters, homeIds);
        (HourlyThermostat[] thermostats, int[] homeThermostatIndex) = AssignThermostats(parameters.Seed, homeIds);

        return new City(
            homeIds,
            homeTransformerIndex,
            homeCircuitIndex,
            transformerCircuitIndex,
            circuitSubstationIndex,
            circuitRanges,
            transformerRanges,
            devices,
            parameters.SubstationCount,
            homeArchetypeIndex,
            homeScheduleIndex,
            thermostats,
            homeThermostatIndex);
    }

    /// <summary>
    /// Gives every home a preferred day and night temperature and the hours it switches between them
    /// (decision 0080). Large cities share a pool of profiles so a million homes stay cheap to hold.
    /// </summary>
    private static (HourlyThermostat[] Profiles, int[] HomeProfile) AssignThermostats(ulong seed, uint[] homeIds)
    {
        const int PoolSize = 256;
        HourlyThermostat[] profiles = new HourlyThermostat[Math.Min(PoolSize, homeIds.Length)];
        for (int profile = 0; profile < profiles.Length; profile++)
        {
            ulong first = (ulong)profile * 4;
            double Draw(ulong index) => SplitMix64.NextDouble(seed, (ulong)CityStream.ThermostatSettings, first + index);

            // Day 20-24 °C (68-75 °F); night 1-4 °C cooler but at least 17.8 °C (64 °F).
            double day = 20.0 + (4.0 * Draw(0));
            double night = Math.Max(17.8, day - 1.0 - (3.0 * Draw(1)));
            int wake = 5 + (int)(4 * Draw(2));
            int sleep = 21 + (int)(3 * Draw(3));
            float[] hours = new float[HourlyThermostat.ValuesPerDay];
            for (int hour = 0; hour < 24; hour++)
            {
                double desired = hour >= wake && hour < sleep ? day : night;

                // Heat 1.1 °C (2 °F) below the preference and cool 1.1 °C above it. With the 1 °C
                // deadband, homes stay between 16.2 and 25.6 °C (61-78 °F).
                hours[2 * hour] = (float)(desired - 1.1);
                hours[(2 * hour) + 1] = (float)(desired + 1.1);
            }

            profiles[profile] = new HourlyThermostat(hours, hours);
        }

        int[] homeProfile = new int[homeIds.Length];
        for (int home = 0; home < homeProfile.Length; home++)
        {
            homeProfile[home] = homeIds.Length <= PoolSize
                ? home
                : SplitMix64.NextInt(seed, (ulong)CityStream.ThermostatChoice, homeIds[home], PoolSize);
        }

        return (profiles, homeProfile);
    }

    /// <summary>
    /// Gives every home a household schedule, drawn from the requested mix.
    /// </summary>
    /// <param name="parameters">Generation parameters.</param>
    /// <param name="homeIds">Home ids.</param>
    /// <returns>Per-home index into <c>OccupancyProfile.All</c>.</returns>
    internal static int[] AssignSchedules(CityParameters parameters, uint[] homeIds)
    {
        double[]? mix = parameters.ScheduleMix;

        return AssignFromMix(
            parameters.Seed,
            CityStream.HouseholdSchedule,
            homeIds,
            OccupancyProfile.All.Length,
            mix,
            nameof(parameters));
    }

    /// <summary>
    /// Draws a per-home categorical index from a relative-weight mix.
    /// <para>
    /// Shared by the archetype and schedule assignments, which were the same twenty lines twice.
    /// Factored out rather than duplicated because the zero-weight guarantee is easy to get right
    /// once and easy to forget the second time.
    /// </para>
    /// </summary>
    /// <param name="seed">The city seed.</param>
    /// <param name="stream">Which generation stream to draw on.</param>
    /// <param name="homeIds">Home ids - the per-home coordinate.</param>
    /// <param name="categoryCount">How many categories there are.</param>
    /// <param name="weights">Relative weights, or null for an even split.</param>
    /// <param name="parameterName">For exception messages.</param>
    /// <returns>Per-home category index.</returns>
    private static int[] AssignFromMix(
        ulong seed,
        CityStream stream,
        uint[] homeIds,
        int categoryCount,
        double[]? weights,
        string parameterName)
    {
        double[] mix = weights ?? EvenMix(categoryCount);

        if (mix.Length != categoryCount)
        {
            throw new ArgumentException(
                $"The mix has {mix.Length} weights but there are {categoryCount} categories. " +
                "Weights are positional, so a mismatch would silently shift every home.",
                parameterName);
        }

        double total = 0.0;
        foreach (double weight in mix)
        {
            if (!double.IsFinite(weight) || weight < 0.0)
            {
                throw new ArgumentException("Mix weights must be finite and non-negative.", parameterName);
            }

            total += weight;
        }

        if (!double.IsFinite(total) || total <= 0.0)
        {
            throw new ArgumentException("Mix weights must have a finite positive sum.", parameterName);
        }

        int[] assigned = new int[homeIds.Length];

        for (int home = 0; home < homeIds.Length; home++)
        {
            double target = SplitMix64.NextDouble(seed, (ulong)stream, homeIds[home]) * total;

            double cumulative = 0.0;
            int chosen = categoryCount - 1;
            for (int i = 0; i < categoryCount; i++)
            {
                cumulative += mix[i];
                if (target < cumulative)
                {
                    chosen = i;
                    break;
                }
            }

            // A zero-weight category must never be chosen, which the fallback above could
            // otherwise violate for a mix ending in zeros.
            while (chosen > 0 && mix[chosen] <= 0.0)
            {
                chosen--;
            }

            assigned[home] = chosen;
        }

        return assigned;
    }

    /// <summary>
    /// Gives every home an archetype, drawn from the requested mix.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="SplitMix64"/> keyed on the home id, not <c>SimRandom</c>. The two generators
    /// have different jobs and decision 0038 drew the line deliberately: this is <i>generation</i>,
    /// which happens once, offline and single-threaded, and whose only hard requirement is a
    /// byte-identical file from the same parameters and seed. <c>SimRandom</c> (Philox, decision
    /// 0042) is the <i>engine</i> generator, which additionally has to be safe to call from any
    /// thread in any order. Using the engine's generator here would work but would blur a boundary
    /// both records are explicit about.
    /// <para>
    /// Keying on the home id rather than on a running counter means a home's archetype does not
    /// depend on how many homes were placed before it, so the mix is stable under a topology change
    /// that does not move that home.
    /// </para>
    /// </remarks>
    /// <param name="parameters">Generation parameters, carrying the mix and the seed.</param>
    /// <param name="homeIds">Home ids, one per home.</param>
    /// <returns>Per-home index into <c>HomeArchetype.All</c>.</returns>
    private static int[] AssignArchetypes(CityParameters parameters, uint[] homeIds) =>
        AssignFromMix(
            parameters.Seed,
            CityStream.Archetype,
            homeIds,
            HomeArchetype.All.Length,
            parameters.ArchetypeMix,
            nameof(parameters));

    /// <summary>An even mix over every category.</summary>
    /// <param name="count">Number of archetypes.</param>
    /// <returns>Equal weights.</returns>
    private static double[] EvenMix(int count)
    {
        double[] weights = new double[count];
        Array.Fill(weights, 1.0);
        return weights;
    }

    /// <summary>
    /// How many items the <paramref name="bucket"/>th of <paramref name="buckets"/> buckets gets
    /// when <paramref name="total"/> items are split as evenly as possible. The first
    /// <c>total % buckets</c> buckets get one extra, so the shares sum to the total exactly.
    /// </summary>
    internal static int DistributeEvenly(int total, int buckets, int bucket)
    {
        int baseShare = total / buckets;
        int remainder = total % buckets;
        return baseShare + (bucket < remainder ? 1 : 0);
    }

    /// <summary>
    /// Which parent the <paramref name="child"/>th of <paramref name="children"/> children belongs
    /// to, spreading children over <paramref name="parents"/> parents in contiguous blocks.
    /// </summary>
    private static int AssignEvenly(int child, int children, int parents)
    {
        // Multiply before dividing so the blocks are contiguous and every parent is used. The
        // obvious `child % parents` would interleave instead, scattering each substation's circuits
        // across the array and destroying the contiguity decision 0006 wants at every level.
        return (int)((long)child * parents / children);
    }

    internal static List<DeviceTable> BuildDeviceTables(
        CityParameters parameters, int homeCount, SpokaneHvac[]? spokaneHvac = null)
    {
        List<DeviceTable> tables = new(7);

        // One table per kind, in a fixed order. The order is part of the file layout, so it must
        // not depend on dictionary iteration or on which kinds happen to be populated.
        (DeviceKind Kind, CityStream Stream, double Rate)[] optional =
        [
            (DeviceKind.Battery, CityStream.BatteryAdoption, parameters.Adoption.Battery),
            (DeviceKind.EvCharger, CityStream.EvChargerAdoption, parameters.Adoption.EvCharger),
            (DeviceKind.SolarPv, CityStream.SolarPvAdoption, parameters.Adoption.SolarPv),
            (DeviceKind.HeatPump, CityStream.HeatPumpAdoption, parameters.Adoption.HeatPump),
            (DeviceKind.WaterHeater, CityStream.WaterHeaterAdoption, parameters.Adoption.WaterHeater),
        ];

        // Device ids are assigned across all tables from one counter, so every device in the city
        // has a unique id - DeviceInfo.device_id is city-wide, not per kind.
        uint nextDeviceId = 1;

        // Every home has a base load, so it is not subject to an adoption rate. Built first so its
        // ids are the lowest and stable regardless of adoption settings.
        tables.Add(BuildTable(
            DeviceKind.BaseLoad,
            AllHomes(homeCount),
            parameters,
            ref nextDeviceId));

        foreach ((DeviceKind kind, CityStream stream, double rate) in optional)
        {
            List<int> adopters = new();

            for (int home = 0; home < homeCount; home++)
            {
                // Strictly less than the rate: at rate 0 nothing adopts even if a draw returns
                // exactly 0.0, and at rate 1 everything does. Using <= would let a zero rate
                // produce adopters.
                bool installed = kind == DeviceKind.HeatPump && spokaneHvac is not null
                    ? spokaneHvac[home].PeakKw > 0
                    : SplitMix64.NextDouble(parameters.Seed, (ulong)stream, (ulong)home) < rate;
                if (installed)
                {
                    adopters.Add(home);
                }
            }

            if (adopters.Count > 0)
            {
                tables.Add(BuildTable(kind, adopters, parameters, ref nextDeviceId,
                    kind == DeviceKind.HeatPump ? spokaneHvac : null));
            }
        }

        // Last, so every other device keeps the id it had before lights were separate. The Spokane
        // city keeps lighting inside its base load, whose shape was validated against measured demand.
        if (spokaneHvac is null)
        {
            tables.Add(BuildTable(DeviceKind.Lighting, AllHomes(homeCount), parameters, ref nextDeviceId));
        }

        return tables;
    }

    private static List<int> AllHomes(int homeCount)
    {
        List<int> homes = new(homeCount);
        for (int i = 0; i < homeCount; i++)
        {
            homes.Add(i);
        }

        return homes;
    }

    private static DeviceTable BuildTable(
        DeviceKind kind,
        List<int> homeIndices,
        CityParameters parameters,
        ref uint nextDeviceId,
        SpokaneHvac[]? spokaneHvac = null)
    {
        int count = homeIndices.Count;

        uint[] deviceIds = new uint[count];
        int[] homes = new int[count];
        float[] maxCharge = new float[count];
        float[] maxDischarge = new float[count];
        double[] capacity = new double[count];
        bool[] enrolled = new bool[count];

        (float charge, float discharge, double kwh) = Nameplate(kind);

        for (int i = 0; i < count; i++)
        {
            int home = homeIndices[i];

            deviceIds[i] = nextDeviceId++;
            homes[i] = home;
            maxCharge[i] = spokaneHvac?[home].PeakKw ?? charge;
            maxDischarge[i] = discharge;
            capacity[i] = kwh;

            // Enrolment is per device, so the stream is offset by the kind. Without that, a home's
            // battery and water heater would share a draw and always agree, making enrolment
            // perfectly correlated within a home - a pattern nobody asked for and which would be
            // invisible in the aggregate rate.
            ulong enrollmentStream = (ulong)CityStream.Enrollment + ((ulong)kind * 1000UL);

            enrolled[i] = kind is not (DeviceKind.BaseLoad or DeviceKind.Lighting)
                && (spokaneHvac is null || spokaneHvac[home].Enrollable)
                && SplitMix64.NextDouble(parameters.Seed, enrollmentStream, (ulong)home)
                    < parameters.Adoption.Enrollment;
        }

        return new DeviceTable(kind, deviceIds, homes, maxCharge, maxDischarge, capacity, enrolled);
    }
}
