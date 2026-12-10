using CsCheck;
using Sim.Core.Cities;

namespace Tests.Shared;

/// <summary>
/// CsCheck generators for cities, homes and devices
/// (<c>PLAN.md</c> "Shared test infrastructure", deferred to 1.1 by decision 0036).
/// <para>
/// Every generated city is <b>valid</b>: homes sorted by circuit then transformer, ranges tiling the
/// home array, device home indices ascending and unique. That is deliberate. A property test over
/// arbitrary arrays would mostly discover that the engine misbehaves on topologies it will never be
/// given, and the real invariants - conservation, determinism, region independence - are only
/// meaningful on a well-formed city.
/// </para>
/// <para>
/// Generators for <b>weather traces</b> are <i>not</i> here: <c>Sim.Weather</c> contains nothing but
/// its assembly marker, and <c>PLAN.md</c> 1.8 defines the weather model. Adding them now would
/// repeat the mistake 0036 avoided - inventing a model inside a test helper for a later phase to
/// contradict.
/// </para>
/// </summary>
public static class CityGenerators
{
    /// <summary>
    /// Small, well-formed cities. Sizes stay small so that a failing property shrinks to a city a
    /// person can read.
    /// </summary>
    public static Gen<City> City =>
        Gen.Select(
            Gen.Int[1, 6],    // circuits
            Gen.Int[1, 4],    // transformers per circuit
            Gen.Int[1, 8],    // homes per transformer
            Gen.Int[1, 3])    // substations
        .Select(t =>
        {
            int circuits = t.Item1;
            int transformersPerCircuit = t.Item2;
            int homesPerTransformer = t.Item3;
            int substations = Math.Min(t.Item4, circuits);

            TestCityBuilder builder = new();
            builder.WithSubstations(substations);

            for (int c = 0; c < circuits; c++)
            {
                for (int t2 = 0; t2 < transformersPerCircuit; t2++)
                {
                    builder.WithTransformer(c, homesPerTransformer);
                }
            }

            return builder.Build();
        });

    /// <summary>
    /// Cities with devices on a generated subset of homes. Separate from <see cref="City"/> because
    /// many topology properties do not involve devices at all, and generating them anyway would
    /// slow those tests and make their counter-examples harder to read.
    /// </summary>
    public static Gen<City> CityWithDevices =>
        Gen.Select(
            Gen.Int[1, 4],    // circuits
            Gen.Int[1, 3],    // transformers per circuit
            Gen.Int[1, 6],    // homes per transformer
            Gen.Int[0, 2])    // adoption mode: none, partial, all
        .SelectMany(t =>
        {
            int circuits = t.Item1;
            int transformersPerCircuit = t.Item2;
            int homesPerTransformer = t.Item3;
            int adoptionMode = t.Item4;

            int homeCount = circuits * transformersPerCircuit * homesPerTransformer;

            // Three explicit modes rather than a random adoption percentage. The first version
            // drew a percentage in [0, 100] and relied on it landing exactly on 0 to produce a
            // device-free city - about 1 chance in 101 per iteration, which made the test asserting
            // that edge fail roughly one run in seven. Edges a test asserts on must be reachable by
            // construction, not by luck.
            //
            // One independent coin per (kind, home) for the partial case. Drawn through CsCheck
            // rather than a private RNG so shrinking can simplify the device layout too - a
            // counter-example reduces to the smallest set of devices that still fails.
            return Gen.Bool.Array[homeCount].Array[AdoptableKinds.Length]
                .Select(coins =>
                {
                    TestCityBuilder builder = new();

                    for (int c = 0; c < circuits; c++)
                    {
                        for (int t2 = 0; t2 < transformersPerCircuit; t2++)
                        {
                            builder.WithTransformer(c, homesPerTransformer);
                        }
                    }

                    // Every home has a base load - it is not subject to adoption.
                    builder.WithDevice(DeviceKind.BaseLoad, Enumerable.Range(0, homeCount));

                    for (int k = 0; k < AdoptableKinds.Length; k++)
                    {
                        DeviceKind kind = AdoptableKinds[k];
                        List<int> homes = [];

                        for (int home = 0; home < homeCount; home++)
                        {
                            bool adopts = adoptionMode switch
                            {
                                0 => false,            // no optional devices at all
                                1 => coins[k][home],   // a generated subset
                                _ => true,             // every home has every device
                            };

                            if (adopts)
                            {
                                homes.Add(home);
                            }
                        }

                        if (homes.Count > 0)
                        {
                            (float charge, float discharge, double capacity) = Nameplate(kind);
                            builder.WithDevice(kind, homes, charge, discharge, capacity);
                        }
                    }

                    return builder.Build();
                });
        });

    /// <summary>Device kinds subject to an adoption rate - every kind except the base load.</summary>
    private static readonly DeviceKind[] AdoptableKinds =
    [
        DeviceKind.Battery,
        DeviceKind.EvCharger,
        DeviceKind.SolarPv,
        DeviceKind.HeatPump,
        DeviceKind.WaterHeater,
    ];

    /// <summary>
    /// Plausible nameplate values per kind, matching the shapes decision 0001 requires: PV only
    /// exports, chargers only draw, batteries do both.
    /// </summary>
    private static (float ChargeKw, float DischargeKw, double CapacityKwh) Nameplate(
        DeviceKind kind) => kind switch
        {
            DeviceKind.Battery => (5.0f, 5.0f, 13.5),
            DeviceKind.EvCharger => (7.2f, 0.0f, 0.0),
            DeviceKind.SolarPv => (0.0f, 6.0f, 0.0),
            DeviceKind.HeatPump => (4.0f, 0.0f, 0.0),
            DeviceKind.WaterHeater => (4.5f, 0.0f, 10.0),
            _ => (0.0f, 0.0f, 0.0),
        };

    /// <summary>
    /// A home index within a city. Useful for properties of the form "for any home in any city".
    /// </summary>
    /// <param name="city">The city to pick a home from.</param>
    public static Gen<int> HomeIndex(City city)
    {
        ArgumentNullException.ThrowIfNull(city);
        return Gen.Int[0, city.HomeCount - 1];
    }

    /// <summary>A device kind that is subject to an adoption rate.</summary>
    public static Gen<DeviceKind> AdoptableKind =>
        Gen.Int[0, AdoptableKinds.Length - 1].Select(i => AdoptableKinds[i]);
}
