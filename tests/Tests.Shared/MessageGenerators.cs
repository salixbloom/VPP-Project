using Contracts.V1;
using CsCheck;

namespace Tests.Shared;

/// <summary>
/// CsCheck generators for the wire contracts
/// (<c>PLAN.md</c> "Shared test infrastructure": generators for messages).
/// <para>
/// Every generator produces a message that is <i>valid</i> by the invariants the decision records
/// fix - state of charge inside 0..1, durations positive, import and export non-negative, sequences
/// strictly increasing within a batch. That is the point: a property test over arbitrary field
/// values mostly proves that protobuf round-trips arbitrary bytes, which nobody doubts. Generating
/// plausible messages is what makes a failure mean something about this system.
/// </para>
/// <para>
/// Where a field is deliberately unconstrained, it is noted at the generator. Generators for homes,
/// devices, weather traces and scenarios are <b>not</b> here - those types do not exist yet; see
/// decision 0036.
/// </para>
/// </summary>
public static class MessageGenerators
{
    /// <summary>
    /// Ids are 1-based and bounded well below <see cref="uint.MaxValue"/>. Decision 0005's topic
    /// parser accepts any <see cref="uint"/>, but a city of 1,000,000 homes needs nothing like that
    /// range, and small ids keep shrunk counter-examples readable.
    /// </summary>
    public static Gen<uint> DeviceId => Gen.UInt[1, 10_000];

    /// <summary>Circuit ids. Decision 0006 makes the circuit the unit of parallelism.</summary>
    public static Gen<uint> CircuitId => Gen.UInt[1, 500];

    /// <summary>Home ids.</summary>
    public static Gen<uint> HomeId => Gen.UInt[1, 100_000];

    /// <summary>
    /// Simulated time in seconds, spanning roughly a year. Non-negative because decision 0003 puts
    /// the sim epoch at zero; negative sim time is not a case the system is meant to survive.
    /// </summary>
    public static Gen<long> SimTimeSeconds => Gen.Long[0, 31_536_000];

    /// <summary>
    /// Instantaneous power in kW. Signed per decision 0001 - positive draws, negative exports - and
    /// ranged to cover a single device rather than an aggregate: a home heat pump or battery is
    /// single-digit kW, and this deliberately includes both signs so a sign error cannot survive.
    /// </summary>
    public static Gen<float> PowerKw => Gen.Float[-20.0f, 20.0f];

    /// <summary>Fraction of capacity stored, 0..1 inclusive. Outside that range is invalid state.</summary>
    public static Gen<float> StateOfChargeFraction => Gen.Float[0.0f, 1.0f];

    /// <summary>
    /// Device-relevant temperature in degrees Celsius (decision 0002). Spans indoor air through
    /// water-heater tank temperatures, so a single range serves both uses the schema documents.
    /// </summary>
    public static Gen<float> TemperatureC => Gen.Float[-30.0f, 90.0f];

    /// <summary>A valid <see cref="DeviceReading"/>.</summary>
    public static Gen<DeviceReading> DeviceReading =>
        Gen.Select(
            DeviceId,
            SimTimeSeconds,
            PowerKw,
            StateOfChargeFraction,
            TemperatureC,
            Gen.Bool,
            Gen.Bool)
        .Select(t => new DeviceReading
        {
            DeviceId = t.Item1,
            SimTimeSeconds = t.Item2,
            PowerKw = t.Item3,
            StateOfChargeFraction = t.Item4,
            TemperatureC = t.Item5,
            IsHeartbeat = t.Item6,
            UnderDispatch = t.Item7,
        });

    /// <summary>
    /// A valid <see cref="TelemetryBatch"/>. Every reading carries the batch's own
    /// <c>sim_time_seconds</c>, because the schema defines that field as the end of the interval the
    /// batch covers - readings dated outside it would be a malformed batch, not an interesting one.
    /// </summary>
    public static Gen<TelemetryBatch> TelemetryBatch =>
        Gen.Select(CircuitId, Gen.ULong[1, 1_000_000], SimTimeSeconds, DeviceReading.Array[0, 20])
            .Select(t =>
            {
                var batch = new TelemetryBatch
                {
                    CircuitId = t.Item1,
                    Sequence = t.Item2,
                    SimTimeSeconds = t.Item3,
                };

                foreach (DeviceReading reading in t.Item4)
                {
                    reading.SimTimeSeconds = t.Item3;
                    batch.Readings.Add(reading);
                }

                return batch;
            });

    /// <summary>
    /// Market interval length in seconds. Decision 0004 fixes 5 minutes, but the field is a
    /// duration, so the generator spans plausible alternatives rather than hard-coding 300 - a
    /// consumer that silently assumes 300 is a bug this will find.
    /// </summary>
    public static Gen<uint> IntervalDurationSeconds => Gen.UInt[60, 3_600];

    /// <summary>
    /// Energy in kWh, non-negative. Decision 0001 keeps instantaneous power signed, but a meter
    /// splits import and export into separate non-negative magnitudes, so a negative value here is
    /// invalid rather than merely unusual. Accumulated energy is double per decision 0007.
    /// </summary>
    public static Gen<double> EnergyKwh => Gen.Double[0.0, 500.0];

    /// <summary>A valid <see cref="MeterInterval"/>.</summary>
    public static Gen<MeterInterval> MeterInterval =>
        Gen.Select(HomeId, SimTimeSeconds, IntervalDurationSeconds, EnergyKwh, EnergyKwh)
            .Select(t => new MeterInterval
            {
                HomeId = t.Item1,
                IntervalStartSeconds = t.Item2,
                IntervalDurationSeconds = t.Item3,
                ImportKwh = t.Item4,
                ExportKwh = t.Item5,
            });

    /// <summary>A valid <see cref="MeterBatch"/>.</summary>
    public static Gen<MeterBatch> MeterBatch =>
        Gen.Select(CircuitId, Gen.ULong[1, 1_000_000], SimTimeSeconds, MeterInterval.Array[0, 20])
            .Select(t =>
            {
                var batch = new MeterBatch
                {
                    CircuitId = t.Item1,
                    Sequence = t.Item2,
                    SimTimeSeconds = t.Item3,
                };

                batch.Intervals.AddRange(t.Item4);
                return batch;
            });

    /// <summary>A valid <see cref="DispatchCommand"/>.</summary>
    public static Gen<DispatchCommand> DispatchCommand =>
        Gen.Select(
            Gen.ULong[1, 1_000_000],
            DeviceId,
            SimTimeSeconds,
            Gen.UInt[1, 14_400],
            PowerKw)
        .Select(t => new DispatchCommand
        {
            CommandId = t.Item1,
            DeviceId = t.Item2,
            StartTimeSeconds = t.Item3,
            DurationSeconds = t.Item4,
            SetpointKw = t.Item5,
        });

    /// <summary>
    /// A valid <see cref="DispatchAck"/>. The result is any declared value including
    /// <c>UNSPECIFIED</c>: proto3 makes zero the default, so a message that never set the field
    /// decodes to it, and a consumer must cope with that rather than assume it cannot happen.
    /// </summary>
    public static Gen<DispatchAck> DispatchAck =>
        Gen.Select(
            Gen.ULong[1, 1_000_000],
            DeviceId,
            SimTimeSeconds,
            Gen.Enum<DispatchResult>(),
            PowerKw)
        .Select(t => new DispatchAck
        {
            CommandId = t.Item1,
            DeviceId = t.Item2,
            SimTimeSeconds = t.Item3,
            Result = t.Item4,
            AcceptedKw = t.Item5,
        });

    /// <summary>
    /// A valid <see cref="ClockState"/>. The speed multiplier stays positive: decision 0031 makes
    /// a non-positive multiplier a rejected command rather than a state the clock can hold.
    /// </summary>
    public static Gen<ClockState> ClockState =>
        Gen.Select(Gen.UInt[1, 1_000], SimTimeSeconds, Gen.Enum<ClockMode>(), Gen.Double[0.01, 1_000.0])
            .Select(t => new ClockState
            {
                RunId = t.Item1,
                SimTimeSeconds = t.Item2,
                Mode = t.Item3,
                SpeedMultiplier = t.Item4,
            });
}
