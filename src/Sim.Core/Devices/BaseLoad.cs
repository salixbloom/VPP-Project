namespace Sim.Core.Devices;

/// <summary>
/// A normalised daily shape for non-flexible appliance load, plus the energy that scales it -
/// <c>PLAN.md</c> 1.4's "non-flexible appliance load from ResStock profiles plus noise".
/// <para>
/// <b>The profile is data; this is the model.</b> ResStock is NREL's published building-stock
/// dataset and is not in this repository - nothing here downloads it, and
/// <c>AGENTS.md</c> forbids pulling external data as a build step. So the shape is an input, exactly
/// as irradiance is for <see cref="SolarPv"/> and arrival times are for <see cref="EvCharger"/>, and
/// <see cref="TypicalResidential"/> is a documented synthetic stand-in rather than a ResStock
/// extract. Dropping real ResStock hourly profiles in later is a data change, not a code change.
/// </para>
/// <para>
/// <b>Normalised deliberately.</b> Weights are a shape that sums to 1 over the day, and daily energy
/// is separate, so the two things that vary independently in reality - when a household uses power
/// and how much it uses - stay independent in the model. A profile in absolute kW would conflate
/// them and make a bigger house look like a differently-shaped one.
/// </para>
/// </summary>
public sealed class BaseLoadProfile
{
    private readonly float[] _weights;

    /// <summary>
    /// Creates a profile from weights covering the day in equal intervals.
    /// </summary>
    /// <param name="weights">
    /// Non-negative shape weights, one per equal interval of the day. Normalised on construction,
    /// so callers may pass unnormalised shapes.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The weights are empty, contain a negative value, or sum to zero.
    /// </exception>
    public BaseLoadProfile(params float[] weights)
    {
        ArgumentNullException.ThrowIfNull(weights);

        if (weights.Length == 0)
        {
            throw new ArgumentException(
                "A profile needs at least one interval.", nameof(weights));
        }

        float sum = 0.0f;
        for (int i = 0; i < weights.Length; i++)
        {
            if (weights[i] < 0.0f)
            {
                throw new ArgumentException(
                    $"Weight {i} is {weights[i]}, but a load shape cannot be negative.",
                    nameof(weights));
            }

            sum += weights[i];
        }

        if (sum <= 0.0f)
        {
            // All-zero would make every home draw nothing while looking configured, which is worse
            // than a failure: the statistical test would pass against a mean of zero.
            throw new ArgumentException(
                "Profile weights sum to zero, so the shape carries no information.",
                nameof(weights));
        }

        _weights = new float[weights.Length];
        for (int i = 0; i < weights.Length; i++)
        {
            _weights[i] = weights[i] / sum;
        }
    }

    /// <summary>Normalised weights, summing to 1.</summary>
    public ReadOnlySpan<float> Weights => _weights;

    /// <summary>Number of intervals the day is divided into.</summary>
    public int IntervalCount => _weights.Length;

    /// <summary>Length of one interval, seconds.</summary>
    public double IntervalSeconds => (double)ThermostatSecondsPerDay / _weights.Length;

    /// <summary>Seconds in a day, duplicated locally to keep this type free of other dependencies.</summary>
    private const int ThermostatSecondsPerDay = 86_400;

    /// <summary>
    /// A synthetic residential shape with the two peaks every published residential load curve
    /// shows: a modest one on waking and a larger one in the evening.
    /// <para>
    /// <b>This is a stand-in, not ResStock.</b> The 24 hourly weights below are chosen to look like
    /// the shape in NREL's published aggregate residential curves - overnight trough, morning rise
    /// around 07:00, daytime plateau, evening peak around 19:00 - and nothing has been fitted to
    /// real data. <c>PLAN.md</c> 1.13 is the item that validates load shapes against actual Spokane
    /// data, and it is the one entitled to replace these numbers with a real extract.
    /// </para>
    /// </summary>
    public static BaseLoadProfile TypicalResidential { get; } = new(
        0.55f, 0.50f, 0.47f, 0.46f, 0.48f, 0.60f,     // 00:00-06:00 overnight trough
        0.85f, 1.15f, 1.20f, 1.05f, 0.95f, 0.95f,     // 06:00-12:00 morning peak then settle
        0.95f, 0.92f, 0.95f, 1.05f, 1.30f, 1.60f,     // 12:00-18:00 afternoon rise
        1.75f, 1.70f, 1.45f, 1.15f, 0.85f, 0.65f);    // 18:00-24:00 evening peak and decline

    /// <summary>
    /// The weight in force at a given local second of day.
    /// </summary>
    /// <param name="localSecondOfDay">Second of day in <c>[0, 86400)</c>.</param>
    /// <returns>The normalised weight for that interval.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The second is outside the day.</exception>
    public float WeightAt(int localSecondOfDay)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(localSecondOfDay);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(
            localSecondOfDay, ThermostatSecondsPerDay);

        int index = (int)(localSecondOfDay / IntervalSeconds);

        // Guard the top edge against float division landing exactly on the count.
        return _weights[Math.Min(index, _weights.Length - 1)];
    }

    /// <summary>
    /// Mean power over the whole day for a given daily energy - the figure
    /// <c>PLAN.md</c> 1.4's statistical test compares against.
    /// </summary>
    /// <param name="dailyEnergyKwh">Daily energy, kWh.</param>
    /// <returns>Mean power, kW.</returns>
    public static double MeanPowerKw(double dailyEnergyKwh) => dailyEnergyKwh / 24.0;
}

/// <summary>
/// Non-flexible household appliance load.
/// <para>
/// <b>Noise is supplied, not generated.</b> Decision 0008 reserves the engine's random number
/// generator for <c>PLAN.md</c> 1.5, which must choose it against published reference vectors for
/// thread and order independence. Drawing randomness here would pre-empt that decision and make
/// base load the one device whose determinism rested on a different generator. So the caller passes
/// a unit noise value and 1.5 decides where it comes from - the same split used for irradiance and
/// arrival times.
/// </para>
/// </summary>
public static class BaseLoad
{
    /// <summary>
    /// Instantaneous base load.
    /// </summary>
    /// <param name="profile">The home's daily shape.</param>
    /// <param name="dailyEnergyKwh">The home's daily base-load energy, kWh.</param>
    /// <param name="localSecondOfDay">Local second of day in <c>[0, 86400)</c>.</param>
    /// <param name="noiseUnit">
    /// Zero-mean noise in <c>[-1, 1]</c>, scaled by <paramref name="noiseFraction"/>. Zero gives the
    /// bare profile.
    /// </param>
    /// <param name="noiseFraction">
    /// Noise amplitude as a fraction of the instantaneous profile value, in <c>[0, 1)</c>. Capped
    /// below 1 so the result cannot be driven negative by noise alone - which is what makes
    /// <c>PLAN.md</c> 1.4's non-negativity property a consequence of the design rather than a
    /// clamp applied afterwards.
    /// </param>
    /// <returns>Base load, kW, never negative.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Daily energy is negative, or a parameter is outside its range.
    /// </exception>
    public static float PowerKw(
        BaseLoadProfile profile,
        double dailyEnergyKwh,
        int localSecondOfDay,
        float noiseUnit = 0.0f,
        float noiseFraction = 0.15f)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentOutOfRangeException.ThrowIfNegative(dailyEnergyKwh);
        ArgumentOutOfRangeException.ThrowIfLessThan(noiseUnit, -1.0f);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(noiseUnit, 1.0f);
        ArgumentOutOfRangeException.ThrowIfNegative(noiseFraction);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(noiseFraction, 1.0f);

        // A weight is the share of the DAY's energy falling in one interval, so the energy in that
        // interval is E * w and its power is E * w / intervalHours. With intervalHours = 24/N that
        // is meanPower * w * N - the interval count belongs in the numerator, and dropping it (or
        // cancelling it against itself, which the first draft of this line did) understates every
        // home's load by a factor of N.
        //
        // The check that this is right: a flat profile has every w = 1/N, which gives exactly
        // meanPower. The statistical test below integrates a full day and must recover
        // dailyEnergyKwh, which only happens with the factor present.
        double meanKw = BaseLoadProfile.MeanPowerKw(dailyEnergyKwh);
        double shapedKw =
            meanKw * profile.WeightAt(localSecondOfDay) * profile.IntervalCount;

        double withNoise = shapedKw * (1.0 + (noiseUnit * noiseFraction));

        // Non-negative by construction - noiseFraction < 1 guarantees it - but floored anyway,
        // because a float product of two near-zero values can land just below zero and a negative
        // base load would quietly offset real generation in the net-load sum.
        return (float)Math.Max(0.0, withNoise);
    }
}
