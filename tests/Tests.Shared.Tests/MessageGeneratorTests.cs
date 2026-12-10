using Contracts.V1;
using CsCheck;
using Shouldly;
using Tests.Shared;
using Xunit;

namespace Tests.Shared.Tests;

/// <summary>
/// Checks that the generators produce <i>valid</i> messages.
/// <para>
/// The generators exist so that property tests in later phases exercise plausible messages rather
/// than arbitrary field values. That only holds if the generators themselves respect the invariants
/// the decision records fix - and a generator that silently drifted outside them would weaken every
/// property test downstream without failing anything. These are the tests that would notice.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class MessageGeneratorTests
{
    [Fact]
    public void Device_readings_respect_the_documented_ranges()
    {
        MessageGenerators.DeviceReading.Sample(reading =>
        {
            reading.DeviceId.ShouldBeGreaterThan(0u, "ids are 1-based");
            reading.SimTimeSeconds.ShouldBeGreaterThanOrEqualTo(0L, "decision 0003 puts the epoch at zero");

            // 0..1 inclusive: a fraction outside that is invalid state, not an edge case.
            reading.StateOfChargeFraction.ShouldBeGreaterThanOrEqualTo(0.0f);
            reading.StateOfChargeFraction.ShouldBeLessThanOrEqualTo(1.0f);

            float.IsFinite(reading.PowerKw).ShouldBeTrue();
            float.IsFinite(reading.TemperatureC).ShouldBeTrue();
        });
    }

    /// <summary>
    /// Both signs must actually appear. Decision 0001 makes the sign meaningful - positive draws,
    /// negative exports - so a generator that only ever produced one sign would let a sign error
    /// survive every property test.
    /// </summary>
    [Fact]
    public void Device_readings_cover_both_signs_of_power()
    {
        bool sawPositive = false;
        bool sawNegative = false;

        MessageGenerators.DeviceReading.Sample(reading =>
        {
            if (reading.PowerKw > 0f)
            {
                sawPositive = true;
            }
            else if (reading.PowerKw < 0f)
            {
                sawNegative = true;
            }
        });

        sawPositive.ShouldBeTrue("a generator that never draws cannot catch a sign error");
        sawNegative.ShouldBeTrue("a generator that never exports cannot catch a sign error");
    }

    /// <summary>
    /// The batch's <c>sim_time_seconds</c> is defined as the end of the interval it covers, so a
    /// reading dated outside it would be a malformed batch rather than an interesting one.
    /// </summary>
    [Fact]
    public void Telemetry_batches_date_their_readings_to_the_batch_interval()
    {
        MessageGenerators.TelemetryBatch.Sample(batch =>
        {
            batch.CircuitId.ShouldBeGreaterThan(0u);
            batch.Sequence.ShouldBeGreaterThan(0ul, "decision 0009 makes sequences 1-based and gapless");

            foreach (DeviceReading reading in batch.Readings)
            {
                reading.SimTimeSeconds.ShouldBe(batch.SimTimeSeconds);
            }
        });
    }

    /// <summary>
    /// Settlement bills import and credits export separately, so both are non-negative magnitudes.
    /// A negative value here is invalid, not merely unusual.
    /// </summary>
    [Fact]
    public void Meter_intervals_keep_import_and_export_non_negative()
    {
        MessageGenerators.MeterInterval.Sample(interval =>
        {
            interval.HomeId.ShouldBeGreaterThan(0u);
            interval.ImportKwh.ShouldBeGreaterThanOrEqualTo(0.0);
            interval.ExportKwh.ShouldBeGreaterThanOrEqualTo(0.0);
            interval.IntervalDurationSeconds.ShouldBeGreaterThan(
                0u, "a zero-length interval has no energy to settle");
        });
    }

    [Fact]
    public void Meter_batches_are_well_formed()
    {
        MessageGenerators.MeterBatch.Sample(batch =>
        {
            batch.CircuitId.ShouldBeGreaterThan(0u);
            batch.Sequence.ShouldBeGreaterThan(0ul);
            batch.SimTimeSeconds.ShouldBeGreaterThanOrEqualTo(0L);
        });
    }

    [Fact]
    public void Dispatch_commands_have_a_positive_duration()
    {
        MessageGenerators.DispatchCommand.Sample(command =>
        {
            command.CommandId.ShouldBeGreaterThan(0ul, "an ack has to reference it");
            command.DeviceId.ShouldBeGreaterThan(0u);
            command.DurationSeconds.ShouldBeGreaterThan(
                0u, "a zero-length dispatch is not a dispatch");
            float.IsFinite(command.SetpointKw).ShouldBeTrue();
        });
    }

    /// <summary>
    /// UNSPECIFIED must be reachable. proto3 makes zero the default, so a message that never set
    /// the field decodes to it, and consumers have to cope rather than assume otherwise.
    /// </summary>
    [Fact]
    public void Dispatch_acks_can_carry_the_unspecified_result()
    {
        bool sawUnspecified = false;

        MessageGenerators.DispatchAck.Sample(ack =>
        {
            if (ack.Result == DispatchResult.Unspecified)
            {
                sawUnspecified = true;
            }
        });

        sawUnspecified.ShouldBeTrue(
            "proto3 decodes an unset enum to zero, so tests must see that value");
    }

    /// <summary>
    /// Decision 0031 makes a non-positive multiplier a rejected command rather than a state the
    /// clock can hold, so the generator must never produce one.
    /// </summary>
    [Fact]
    public void Clock_states_keep_the_speed_multiplier_positive()
    {
        MessageGenerators.ClockState.Sample(state =>
        {
            state.RunId.ShouldBeGreaterThan(0u);
            state.SpeedMultiplier.ShouldBeGreaterThan(0.0);
            state.SimTimeSeconds.ShouldBeGreaterThanOrEqualTo(0L);
        });
    }
}
