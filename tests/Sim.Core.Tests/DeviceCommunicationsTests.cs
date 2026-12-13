using CsCheck;
using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Devices;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

public sealed class DeviceCommunicationsTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Restoring_pending_commands_preserves_ack_queue_capacity_for_the_step()
    {
        (ReferenceEngine control, DeviceCommunications controlLink, uint id) = BatteryRun();
        for (ulong command = 1; command <= 12; command++)
        {
            controlLink.Receive(new DeviceCommand(command, id, StartTimeSeconds: 1, DurationSeconds: 5, SetpointKw: 1));
        }

        control.Step();
        using MemoryStream snapshot = new();
        using BinaryWriter writer = new(snapshot);
        control.State.WriteCheckpoint(writer);
        controlLink.WriteCheckpoint(writer);
        writer.Flush();
        snapshot.Position = 0;

        (ReferenceEngine restored, DeviceCommunications restoredLink, _) = BatteryRun();
        using BinaryReader reader = new(snapshot);
        restored.State.ReadCheckpoint(reader);
        restoredLink.ReadCheckpoint(reader);

        // Warm the dispatch path and measure only the restored single-thread kernel.
        control.Step();
        long before = GC.GetAllocatedBytesForCurrentThread();
        restored.Step();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.ShouldBe(0L);
        for (ulong command = 1; command <= 12; command++)
        {
            restoredLink.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
            ack.CommandId.ShouldBe(command);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_delayed_command_waits_for_its_start_then_ramps_and_acknowledges_the_partial_target()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        link.ConfigureDevice(id, new DeviceLinkProfile(
            MinimumLatencySeconds: 2, MaximumLatencySeconds: 2, AcknowledgementDelaySeconds: 3, RampKwPerSecond: 1));
        DeviceCommand command = new(90, id, StartTimeSeconds: 3, DurationSeconds: 9, SetpointKw: -5);

        link.Receive(command).ShouldBeTrue();
        link.Receive(command).ShouldBeFalse();
        engine.Run(3);
        Power(engine).ShouldBe(0);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();

        engine.Step();
        Power(engine).ShouldBe(-1);
        engine.State.HomeNetKw[0].ShouldBe(-1);
        link.CaptureReading(id);
        engine.Step();
        Power(engine).ShouldBe(-2);
        engine.Step();
        Power(engine).ShouldBe(-3);
        link.GetReading(id, 2, out DeviceObservation reading).ShouldBe(DeviceReadingStatus.Fresh);
        reading.ShouldBe(new DeviceObservation(id, 4, -1, reading.StateOfChargeFraction, 0, true));
        reading.StateOfChargeFraction.ShouldBeLessThan(0.5f);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();

        engine.Run(2);
        link.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
        ack.ShouldBe(new DeviceAcknowledgement(90, id, 8, DeviceCommandResult.Partial, -3));
        Power(engine).ShouldBe(-3);
        engine.Run(4);
        Power(engine).ShouldBe(-3, "power at second 12 covers the preceding, still-dispatched interval");
        engine.Step();
        Power(engine).ShouldBe(-2, "the same ramp applies when returning to local control");
        engine.Run(2);
        Power(engine).ShouldBe(0);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Multi_hour_outage_hides_readings_and_defers_a_pending_acknowledgement_until_recovery()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        link.ConfigureDevice(id, new DeviceLinkProfile(AcknowledgementDelaySeconds: 2),
            [new DeviceOutage(2, 3602), new DeviceOutage(3602, 7202)]);
        link.CaptureReading(id);
        link.Receive(new DeviceCommand(1, id, 0, 30, 2)).ShouldBeTrue();

        engine.Run(2);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();
        Power(engine).ShouldBe(2, "a previously accepted command can continue while the device is offline");
        link.Receive(new DeviceCommand(2, id, 2, 30, 3)).ShouldBeTrue();
        link.CaptureReading(id);

        engine.Run(7199);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();
        link.CaptureReading(id);
        link.GetReading(id, 10, out DeviceObservation old).ShouldBe(DeviceReadingStatus.Stale);
        old.SimTimeSeconds.ShouldBe(0);

        engine.Step();
        link.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
        ack.ShouldBe(new DeviceAcknowledgement(1, id, 7202, DeviceCommandResult.Accepted, 2));
        link.CaptureReading(id);
        link.GetReading(id, 0, out DeviceObservation recovered).ShouldBe(DeviceReadingStatus.Fresh);
        recovered.SimTimeSeconds.ShouldBe(7202);
        engine.Run(4);
        link.TryReadAcknowledgement(out _).ShouldBeFalse("the command sent offline never reached the device");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void An_acknowledgement_waiting_to_send_pays_link_latency_after_recovery()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        link.ConfigureDevice(id, new DeviceLinkProfile(2, 2, AcknowledgementDelaySeconds: 2),
            [new DeviceOutage(3, 5)]);
        link.Receive(new DeviceCommand(1, id, 0, 12, 2)).ShouldBeTrue();

        engine.Run(6);
        Power(engine).ShouldBe(2);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();
        engine.Step();
        link.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
        ack.ShouldBe(new DeviceAcknowledgement(1, id, 7, DeviceCommandResult.Accepted, 2));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_frame_that_reaches_an_offline_device_is_lost_even_if_it_was_sent_online()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        link.ConfigureDevice(id, new DeviceLinkProfile(MinimumLatencySeconds: 2, MaximumLatencySeconds: 2),
            [new DeviceOutage(1, 4)]);
        link.Receive(new DeviceCommand(1, id, 0, 12, 2)).ShouldBeTrue();
        link.CaptureReading(id);
        engine.Run(7);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();
        link.GetReading(id, 0, out _).ShouldBe(DeviceReadingStatus.Missing);
        Power(engine).ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public void A_lost_command_can_be_retried_with_the_same_id_once_the_link_recovers(bool lostInFlight)
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        if (lostInFlight)
        {
            link.ConfigureDevice(id, new DeviceLinkProfile(1, 1), [new DeviceOutage(1, 2)]);
        }
        else
        {
            link.ConfigureDevice(id, new DeviceLinkProfile(DropProbability: 1));
        }

        DeviceCommand command = new(25, id, 0, 12, 2);
        link.Receive(command).ShouldBeTrue();
        engine.Run(2);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();
        Power(engine).ShouldBe(0);

        link.ConfigureDevice(id, default);
        link.Receive(command).ShouldBeTrue();
        link.Receive(command).ShouldBeFalse("the second transmission is already in flight");
        engine.Step();
        Power(engine).ShouldBe(2);
        link.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
        ack.ShouldBe(new DeviceAcknowledgement(25, id, 2, DeviceCommandResult.Accepted, 2));
        link.Receive(command).ShouldBeFalse("delivery permanently deduplicates the command");
        engine.Run(2);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Losing_an_acknowledgement_cannot_make_the_command_execute_twice()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        link.ConfigureDevice(id, new DeviceLinkProfile(AcknowledgementDelaySeconds: 2));
        DeviceCommand command = new(26, id, 0, 12, 2);
        link.Receive(command).ShouldBeTrue();
        engine.Step();
        Power(engine).ShouldBe(2);
        link.ConfigureDevice(id, new DeviceLinkProfile(DropProbability: 1));

        engine.Step();
        link.TryReadAcknowledgement(out _).ShouldBeFalse();
        link.ConfigureDevice(id, default);
        link.Receive(command).ShouldBeFalse();
        engine.Run(3);
        link.TryReadAcknowledgement(out _).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Below_the_vendor_charge_threshold_export_is_rejected_and_charging_is_allowed()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        link.ConfigureDevice(id, new DeviceLinkProfile(MinimumDischargeFraction: 0.75f));
        link.Receive(new DeviceCommand(11, id, 0, 5, -2)).ShouldBeTrue();

        engine.Step();
        link.TryReadAcknowledgement(out DeviceAcknowledgement rejected).ShouldBeTrue();
        rejected.ShouldBe(new DeviceAcknowledgement(11, id, 0, DeviceCommandResult.RejectedStateOfCharge, 0));
        Power(engine).ShouldBe(0);

        link.Receive(new DeviceCommand(12, id, 1, 5, 2)).ShouldBeTrue();
        engine.Step();
        link.TryReadAcknowledgement(out DeviceAcknowledgement accepted).ShouldBeTrue();
        accepted.ShouldBe(new DeviceAcknowledgement(12, id, 1, DeviceCommandResult.Accepted, 2));
        Power(engine).ShouldBe(2);
    }

    [Theory]
    [InlineData(false, 5, DeviceCommandResult.RejectedNotEnrolled)]
    [InlineData(true, 2, DeviceCommandResult.RejectedEventLimit)]
    [Trait("Category", "Unit")]
    public void Rejects_unenrolled_devices_and_windows_that_expire_in_transit(
        bool enrolled, uint duration, DeviceCommandResult expected)
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun(enrolled);
        link.ConfigureDevice(id, new DeviceLinkProfile(MinimumLatencySeconds: 2, MaximumLatencySeconds: 2));
        link.Receive(new DeviceCommand(1, id, 0, duration, -1)).ShouldBeTrue();

        engine.Run(4);
        Power(engine).ShouldBe(0);
        link.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
        ack.ShouldBe(new DeviceAcknowledgement(1, id, 4, expected, 0));
    }

    [Theory]
    [InlineData(2u, DeviceCommandResult.RejectedEventLimit, 0f, 2f)]
    [InlineData(6u, DeviceCommandResult.Accepted, 1f, 1.75f)]
    [Trait("Category", "Unit")]
    public void A_lower_replacement_target_must_be_reachable_before_its_window_ends(
        uint windowSeconds, DeviceCommandResult result, float acceptedKw, float firstKw)
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        link.Receive(new DeviceCommand(31, id, 0, 30, 2)).ShouldBeTrue();
        engine.Step();
        link.TryReadAcknowledgement(out _).ShouldBeTrue();
        Power(engine).ShouldBe(2);
        link.ConfigureDevice(id, new DeviceLinkProfile(RampKwPerSecond: 0.25f));

        link.Receive(new DeviceCommand(32, id, 1, windowSeconds, 1)).ShouldBeTrue();
        engine.Step();
        link.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
        ack.ShouldBe(new DeviceAcknowledgement(32, id, 1, result, acceptedKw));
        Power(engine).ShouldBe(firstKw);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    [Trait("Category", "Unit")]
    public void Admission_reserves_energy_for_power_above_the_target_during_a_down_ramp(int direction)
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        BatterySpec spec = BatterySpec.Typical;
        // Four metered kW-seconds available initially, two after the first 2 kW step.
        engine.State.Devices[0].StateOfChargeFractionWritable[0] = direction > 0
            ? (float)(1 - 4 * spec.ChargeEfficiency / (3600 * spec.CapacityKwh))
            : (float)(spec.ReserveFloorFraction + 4 / (3600 * spec.CapacityKwh * spec.DischargeEfficiency));
        link.Receive(new DeviceCommand(33, id, 0, 1, direction * 2)).ShouldBeTrue();
        engine.Step();
        link.TryReadAcknowledgement(out _).ShouldBeTrue();
        Power(engine).ShouldBe(direction * 2);
        link.ConfigureDevice(id, new DeviceLinkProfile(RampKwPerSecond: 0.5f));

        // The flat target would need one kW-second. Ramping down needs 3.25 kW-seconds.
        link.Receive(new DeviceCommand(34, id, 1, 4, direction * 0.25f)).ShouldBeTrue();
        engine.Step();
        link.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
        ack.ShouldBe(new DeviceAcknowledgement(34, id, 1, DeviceCommandResult.RejectedStateOfCharge, 0));
        Power(engine).ShouldBe(0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Out_of_order_telemetry_cannot_restore_an_older_value_or_make_it_fresh()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        link.ConfigureDevice(id, new DeviceLinkProfile(MinimumLatencySeconds: 3, MaximumLatencySeconds: 3));
        link.CaptureReading(id);
        engine.Step();
        link.ConfigureDevice(id, new DeviceLinkProfile());
        link.CaptureReading(id);

        engine.Run(2);
        link.GetReading(id, 1, out DeviceObservation reading).ShouldBe(DeviceReadingStatus.Stale);
        reading.SimTimeSeconds.ShouldBe(1);
        link.GetReading(id, 2, out _).ShouldBe(DeviceReadingStatus.Fresh);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Invalid_links_and_envelopes_fail_before_affecting_traffic()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
        Should.Throw<ArgumentOutOfRangeException>(() => link.ConfigureDevice(id, new DeviceLinkProfile(DropProbability: double.NaN)));
        Should.Throw<ArgumentOutOfRangeException>(() => link.ConfigureDevice(id, new DeviceLinkProfile(MaximumLatencySeconds: -1)));
        Should.Throw<ArgumentOutOfRangeException>(() => link.ConfigureDevice(id, new DeviceLinkProfile(RampKwPerSecond: float.PositiveInfinity)));
        Should.Throw<ArgumentException>(() => link.ConfigureDevice(id, default, [new DeviceOutage(2, 4), new DeviceOutage(3, 5)]));
        Should.Throw<ArgumentException>(() => link.Receive(new DeviceCommand(7, id, long.MaxValue, 2, -1)));
        Should.Throw<ArgumentException>(() => link.Receive(new DeviceCommand(7, id, 0, 2, float.NaN)));
        Should.Throw<ArgumentException>(() => link.Receive(new DeviceCommand(7, uint.MaxValue, 0, 2, -1)));
        Should.Throw<ArgumentOutOfRangeException>(() => engine.Step(2));

        link.Receive(new DeviceCommand(7, id, 0, 2, -1)).ShouldBeTrue();
        engine.Step();
        link.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
        ack.CommandId.ShouldBe(7UL);
    }

    [Fact]
    [Trait("Category", "Statistical")]
    public void Transported_readings_match_the_configured_latency_and_loss_distribution()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun(seed: 242);
        link.ConfigureDevice(id, new DeviceLinkProfile(1, 4, DropProbability: 0.25));
        const int Frames = 6000;
        int[] histogram = new int[5];
        for (int frame = 0; frame < Frames; frame++)
        {
            long sampleTime = engine.State.SimTimeSeconds;
            link.CaptureReading(id);
            bool delivered = false;
            for (int delay = 1; delay <= 4; delay++)
            {
                engine.Step();
                if (!delivered && link.GetReading(id, 4, out DeviceObservation reading) == DeviceReadingStatus.Fresh
                    && reading.SimTimeSeconds == sampleTime)
                {
                    histogram[delay]++;
                    delivered = true;
                }
            }

            if (!delivered)
            {
                histogram[0]++;
            }
        }

        histogram[0].ShouldBeInRange(1360, 1640);
        for (int delay = 1; delay <= 4; delay++)
        {
            histogram[delay].ShouldBeInRange(1000, 1250);
        }
    }

    [Fact]
    [Trait("Category", "Statistical")]
    public void A_command_round_trip_combines_independent_loss_and_two_latency_samples()
    {
        (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun(seed: 2266);
        link.ConfigureDevice(id, new DeviceLinkProfile(1, 4, DropProbability: 0.25, AcknowledgementDelaySeconds: 2));
        const int Commands = 6000;
        int[] histogram = new int[11];
        for (ulong commandId = 1; commandId <= Commands; commandId++)
        {
            long now = engine.State.SimTimeSeconds;
            link.Receive(new DeviceCommand(commandId, id, now, 20, 0)).ShouldBeTrue();
            for (int elapsed = 1; elapsed <= 10; elapsed++)
            {
                engine.Step();
                if (link.TryReadAcknowledgement(out DeviceAcknowledgement ack))
                {
                    ack.CommandId.ShouldBe(commandId);
                    ack.SimTimeSeconds.ShouldBe(now + elapsed);
                    histogram[elapsed]++;
                }
            }
        }

        histogram.Sum().ShouldBeInRange(3200, 3550);
        histogram[..4].Sum().ShouldBe(0);
        for (int delay = 4; delay <= 10; delay++)
        {
            int multiplicity = 4 - Math.Abs(7 - delay);
            double expected = Commands * (0.75 * 0.75) * multiplicity / 16;
            ((double)histogram[delay]).ShouldBeInRange(expected - 100, expected + 100);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void An_enrolled_device_without_a_setpoint_actuator_rejects_with_no_physics_override()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.HeatPump, [0]).Build();
        SimState state = new(city);
        uint device = city.Devices[0].DeviceIds[0];
        DeviceCommunications link = new(state);
        ReferenceEngine engine = new(state, communications: link);
        link.Receive(new DeviceCommand(41, device, 0, 5, 0)).ShouldBeTrue();

        engine.Step();
        link.TryReadAcknowledgement(out DeviceAcknowledgement ack).ShouldBeTrue();
        ack.ShouldBe(new DeviceAcknowledgement(41, device, 0, DeviceCommandResult.RejectedEventLimit, 0));
        link.CaptureReading(device);
        link.GetReading(device, 0, out DeviceObservation reading).ShouldBe(DeviceReadingStatus.Fresh);
        reading.TemperatureC.ShouldBe(state.HomeIndoorC[0]);
        reading.UnderDispatch.ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Property")]
    public void Acknowledgements_are_unique_and_reference_received_commands_even_with_loss_and_repeats()
    {
        Gen.Int[0, 11].Array[24].Sample(ids =>
        {
            (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun(seed: 932);
            HashSet<ulong> submitted = [];
            HashSet<ulong> acknowledged = [];
            link.Receive(new DeviceCommand(20, id, 0, 20, 0)).ShouldBeTrue();
            engine.Step();
            link.TryReadAcknowledgement(out DeviceAcknowledgement first).ShouldBeTrue();
            first.CommandId.ShouldBe(20UL);

            link.ConfigureDevice(id, new DeviceLinkProfile(1, 3, 0.2, AcknowledgementDelaySeconds: 3),
                [new DeviceOutage(8, 12)]);
            foreach (int number in ids)
            {
                ulong commandId = (ulong)number + 1;
                long now = engine.State.SimTimeSeconds;
                bool attempted = link.Receive(new DeviceCommand(commandId, id, now, 20, 0));
                if (submitted.Add(commandId))
                {
                    attempted.ShouldBeTrue("the first submission must be attempted");
                }
                engine.Step();
            }

            engine.Run(12);
            while (link.TryReadAcknowledgement(out DeviceAcknowledgement ack))
            {
                ack.DeviceId.ShouldBe(id);
                submitted.Contains(ack.CommandId).ShouldBeTrue();
                acknowledged.Add(ack.CommandId).ShouldBeTrue();
            }
        }, iter: 150, seed: new PCG(82u, 0x30792UL).ToString());
    }

    [Fact]
    [Trait("Category", "Property")]
    public void A_dispatch_never_moves_metered_power_toward_its_target_faster_than_its_ramp()
    {
        Gen.Select(Gen.Int[1, 60], Gen.Int[-30, 30]).Sample(input =>
        {
            (int rateHundredths, int targetTenths) = input;
            float ramp = rateHundredths / 100f;
            float target = targetTenths / 10f;
            (ReferenceEngine engine, DeviceCommunications link, uint id) = BatteryRun();
            link.ConfigureDevice(id, new DeviceLinkProfile(RampKwPerSecond: ramp));
            link.Receive(new DeviceCommand(1, id, 0, 9, target)).ShouldBeTrue();

            float previous = 0f;
            for (int tick = 0; tick < 16; tick++)
            {
                engine.Step();
                float actual = Power(engine);
                if (tick == 0 && target != 0)
                {
                    Math.Sign(actual).ShouldBe(Math.Sign(target));
                }

                Math.Abs((double)actual - previous).ShouldBeLessThanOrEqualTo(ramp);
                Math.Abs(actual).ShouldBeLessThanOrEqualTo(Math.Abs(target));
                previous = actual;
            }
        }, iter: 300, seed: new PCG(31u, 0x1082UL).ToString());
    }

    [Fact]
    [Trait("Category", "Determinism")]
    public void Command_delivery_and_ramped_physics_match_across_thread_counts()
    {
        City city = new TestCityBuilder().WithTransformer(0, 2).WithTransformer(1, 2)
            .WithDevice(DeviceKind.Battery, [0, 1, 2, 3]).Build();
        SimState serialState = new(city);
        SimState parallelState = new(city);
        serialState.Devices[0].StateOfChargeFractionWritable.AsSpan().Fill(0.5f);
        parallelState.Devices[0].StateOfChargeFractionWritable.AsSpan().Fill(0.5f);
        DeviceCommunications serialLink = new(serialState, 742);
        DeviceCommunications parallelLink = new(parallelState, 742);
        ReferenceEngine serial = new(serialState, maxDegreeOfParallelism: 1, communications: serialLink);
        ReferenceEngine parallel = new(parallelState, maxDegreeOfParallelism: 2, communications: parallelLink);

        foreach (uint id in city.Devices[0].DeviceIds)
        {
            DeviceLinkProfile profile = new(0, 4, 0.2, AcknowledgementDelaySeconds: 3, RampKwPerSecond: 0.5f);
            serialLink.ConfigureDevice(id, profile, [new DeviceOutage(4, 6)]);
            parallelLink.ConfigureDevice(id, profile, [new DeviceOutage(4, 6)]);
            DeviceCommand command = new(id, id, 2, 14, -3);
            serialLink.Receive(command).ShouldBeTrue();
            parallelLink.Receive(command).ShouldBeTrue();
        }

        bool dispatched = false;
        for (int tick = 0; tick < 23; tick++)
        {
            serial.Step();
            parallel.Step();
            double[] circuit = serialState.CircuitNetKw.ToArray();
            circuit.ShouldBe(parallelState.CircuitNetKw.ToArray());
            dispatched |= circuit[0] < 0 || circuit[1] < 0;
            while (serialLink.TryReadAcknowledgement(out DeviceAcknowledgement expected))
            {
                parallelLink.TryReadAcknowledgement(out DeviceAcknowledgement actual).ShouldBeTrue();
                actual.ShouldBe(expected);
            }

            parallelLink.TryReadAcknowledgement(out _).ShouldBeFalse();
        }

        dispatched.ShouldBeTrue("both runs must exercise a physical dispatch");
    }

    private static (ReferenceEngine, DeviceCommunications, uint) BatteryRun(bool enrolled = true, ulong seed = 1)
    {
        City city = new TestCityBuilder().WithTransformer(0, 1)
            .WithDevice(DeviceKind.Battery, [0], maxDischargeKw: 3, enrolled: enrolled).Build();
        SimState state = new(city);
        state.Devices[0].StateOfChargeFractionWritable[0] = 0.5f;
        DeviceCommunications link = new(state, seed);
        return (new ReferenceEngine(state, communications: link), link, city.Devices[0].DeviceIds[0]);
    }

    private static float Power(ReferenceEngine engine) => engine.State.Devices[0].PowerKw[0];
}
