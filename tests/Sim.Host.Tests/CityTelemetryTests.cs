using Contracts.V1;
using CsCheck;
using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;
using DeviceKind = Sim.Core.Cities.DeviceKind;

namespace Sim.Host.Tests;

public sealed class CityTelemetryTests
{
    [Fact]
    [Trait("Category", "Property")]
    public void Reconstruction_stays_within_each_threshold_and_never_misses_a_heartbeat_on_the_ideal_link()
    {
        Gen.Int[0, 70].Array[180].Sample(sun =>
        {
            City city = new TestCityBuilder().WithTransformer(0, 1).WithTransformer(1, 1)
                .WithDevice(DeviceKind.SolarPv, [0, 1]).Build();
            (ReferenceEngine engine, _, CityTelemetry telemetry) = Create(city);
            List<Publication> frames = [];
            Dictionary<uint, DeviceReading> subscriber = [];
            TelemetryPolicy policy = TelemetryPolicy.For(DeviceKind.SolarPv);
            bool experiencedChange = false;
            bool sawHeartbeat = false;

            for (int tick = 0; tick < sun.Length; tick++)
            {
                // Repeat a stable range long enough to require a heartbeat in every trace.
                engine.State.IrradianceWPerM2 = tick is >= 30 and < 125 ? 340f : sun[tick] * 9.3f;
                engine.Step();
                frames.Clear();
                telemetry.Collect(frames);
                frames.Count.ShouldBe(2);
                for (int circuit = 0; circuit < 2; circuit++)
                {
                    TelemetryBatch batch = frames[circuit].Message.ShouldBeOfType<TelemetryBatch>();
                    batch.CircuitId.ShouldBe((uint)circuit + 1);
                    batch.Sequence.ShouldBe((ulong)tick + 1);
                    batch.SimTimeSeconds.ShouldBe(tick + 1);

                    uint id = city.Devices[0].DeviceIds[circuit];
                    float trueKw = engine.State.Devices[0].PowerKw[circuit];
                    subscriber.TryGetValue(id, out DeviceReading? previous);
                    bool crossed = previous is not null
                        && Math.Abs((double)trueKw - previous.PowerKw) > policy.PowerKw;
                    bool heartbeatDue = previous is not null && tick + 1 - previous.SimTimeSeconds >= 60;
                    int expectedCount = previous is null || crossed || heartbeatDue ? 1 : 0;
                    batch.Readings.Count.ShouldBe(expectedCount);
                    if (expectedCount == 1)
                    {
                        DeviceReading reading = batch.Readings[0];
                        reading.DeviceId.ShouldBe(id);
                        reading.SimTimeSeconds.ShouldBe(tick + 1);
                        reading.IsHeartbeat.ShouldBe(heartbeatDue && !crossed);
                        subscriber[id] = reading;
                        experiencedChange |= crossed;
                        sawHeartbeat |= reading.IsHeartbeat;
                    }

                    Math.Abs((double)subscriber[id].PowerKw - trueKw).ShouldBeLessThanOrEqualTo(policy.PowerKw);
                    (tick + 1 - subscriber[id].SimTimeSeconds).ShouldBeLessThan(60);
                }
            }

            experiencedChange.ShouldBeTrue();
            sawHeartbeat.ShouldBeTrue();
        }, iter: 40, seed: new PCG(52u, 0x767AUL).ToString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Dispatch_tightens_the_threshold_and_heartbeat_until_it_ends()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.Battery, [0]).Build();
        (ReferenceEngine engine, DeviceCommunications link, CityTelemetry telemetry) = Create(city);
        uint deviceId = city.Devices[0].DeviceIds[0];
        link.ConfigureDevice(deviceId, new DeviceLinkProfile(RampKwPerSecond: 0.04f));
        List<Publication> frames = [];
        List<DeviceReading> readings = [];

        void Step()
        {
            engine.Step();
            frames.Clear();
            telemetry.Collect(frames);
            readings.AddRange(frames.Select(frame => frame.Message).OfType<TelemetryBatch>().Single().Readings);
        }

        Step();
        link.Receive(new DeviceCommand(1, deviceId, 1, 20, 0.09f)).ShouldBeTrue();
        for (int tick = 0; tick < 25; tick++)
        {
            Step();
        }

        readings.Select(reading => reading.SimTimeSeconds).ShouldBe([1L, 2L, 3L, 18L, 22L]);
        readings.Select(reading => reading.UnderDispatch).ShouldBe([false, true, true, true, false]);
        readings[2].PowerKw.ShouldBe(0.08f, 0.00001f);
        readings[3].IsHeartbeat.ShouldBeTrue();
        readings[4].IsHeartbeat.ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_one_second_dispatch_marks_its_completed_interval()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.Battery, [0]).Build();
        (ReferenceEngine engine, DeviceCommunications link, CityTelemetry telemetry) = Create(city);
        uint deviceId = city.Devices[0].DeviceIds[0];
        link.Receive(new DeviceCommand(1, deviceId, 0, 1, 0.5f)).ShouldBeTrue();
        List<Publication> frames = [];
        engine.Step();
        telemetry.Collect(frames);

        DeviceReading applied = frames.Select(frame => frame.Message).OfType<TelemetryBatch>().Single().Readings.Single();
        applied.UnderDispatch.ShouldBeTrue();
        applied.PowerKw.ShouldBe(0.5f);
        frames.Clear();
        engine.Step();
        telemetry.Collect(frames);
        DeviceReading cleared = frames.Select(frame => frame.Message).OfType<TelemetryBatch>().Single().Readings.Single();
        cleared.UnderDispatch.ShouldBeFalse();
        cleared.PowerKw.ShouldBe(0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Delivered_readings_keep_original_sample_time_and_expose_an_outage_as_silence()
    {
        City city = new TestCityBuilder().WithTransformer(0, 1).WithDevice(DeviceKind.SolarPv, [0]).Build();
        (ReferenceEngine engine, DeviceCommunications link, CityTelemetry telemetry) = Create(city);
        uint deviceId = city.Devices[0].DeviceIds[0];
        link.ConfigureDevice(deviceId, new DeviceLinkProfile(2, 2), [new DeviceOutage(5, 8)]);
        List<Publication> frames = [];
        List<(long BatchTime, DeviceReading Reading)> delivered = [];
        for (int step = 1; step <= 11; step++)
        {
            engine.State.IrradianceWPerM2 = step >= 5 ? 850f : 0;
            engine.Step();
            frames.Clear();
            telemetry.Collect(frames);
            TelemetryBatch batch = frames.Single().Message.ShouldBeOfType<TelemetryBatch>();
            delivered.AddRange(batch.Readings.Select(reading => (batch.SimTimeSeconds, reading)));
        }

        delivered.Select(x => (x.BatchTime, x.Reading.SimTimeSeconds)).ShouldBe([(3L, 1L), (10L, 8L)]);
        delivered[0].Reading.PowerKw.ShouldBe(0);
        delivered[1].Reading.PowerKw.ShouldBeLessThan(0);
    }

    [Fact]
    [Trait("Category", "Conservation")]
    public void Meter_batches_cover_every_home_and_conserve_each_direction_over_two_intervals()
    {
        City city = new TestCityBuilder().WithTransformer(0, 2).WithTransformer(1, 1)
            .WithDevice(DeviceKind.BaseLoad, [0, 2])
            .WithDevice(DeviceKind.SolarPv, [0, 2]).Build();
        (ReferenceEngine engine, _, CityTelemetry telemetry) = Create(city);
        double[] signedKwSeconds = new double[city.HomeCount];
        double[] absoluteKwSeconds = new double[city.HomeCount];
        List<Publication> frames = [];
        for (int tick = 1; tick <= 600; tick++)
        {
            engine.State.IrradianceWPerM2 = tick % 2 == 0 ? 950f : 0;
            engine.Step();
            for (int home = 0; home < city.HomeCount; home++)
            {
                signedKwSeconds[home] += engine.State.HomeNetKw[home];
                absoluteKwSeconds[home] += Math.Abs(engine.State.HomeNetKw[home]);
            }

            frames.Clear();
            telemetry.Collect(frames);
            foreach (TelemetryBatch telemetryBatch in frames.Select(frame => frame.Message).OfType<TelemetryBatch>())
            {
                telemetryBatch.Readings.Select(reading => reading.DeviceId).Distinct().Count()
                    .ShouldBe(telemetryBatch.Readings.Count);
            }

            MeterBatch[] batches = frames.Select(frame => frame.Message).OfType<MeterBatch>().ToArray();
            if (tick % 300 != 0)
            {
                batches.ShouldBeEmpty();
                continue;
            }

            batches.Select(batch => batch.CircuitId).ShouldBe([1u, 2u]);
            foreach (MeterBatch batch in batches)
            {
                RegionRange homes = city.CircuitRanges[(int)batch.CircuitId - 1];
                batch.Sequence.ShouldBe((ulong)(tick / 300));
                batch.SimTimeSeconds.ShouldBe(tick);
                batch.Intervals.Select(interval => interval.HomeId).ShouldBe(city.HomeIds[homes.Start..homes.End].ToArray());
                for (int row = 0; row < homes.Count; row++)
                {
                    int home = homes.Start + row;
                    MeterInterval meter = batch.Intervals[row];
                    meter.IntervalStartSeconds.ShouldBe(tick - 300);
                    meter.IntervalDurationSeconds.ShouldBe(300u);
                    meter.ImportKwh.ShouldBe((absoluteKwSeconds[home] + signedKwSeconds[home]) / 7200d, 1e-12);
                    meter.ExportKwh.ShouldBe((absoluteKwSeconds[home] - signedKwSeconds[home]) / 7200d, 1e-12);
                    if (home != 1)
                    {
                        meter.ImportKwh.ShouldBeGreaterThan(0);
                        meter.ExportKwh.ShouldBeGreaterThan(0);
                    }
                }
            }

            Array.Clear(signedKwSeconds);
            Array.Clear(absoluteKwSeconds);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(-1)]
    [Trait("Category", "Determinism")]
    public void Batches_match_checking_every_device_in_order_at_any_thread_count(int threads)
    {
        int[] homes = [.. Enumerable.Range(0, 3000)];
        City Build() => new TestCityBuilder().WithTransformer(0, 1500).WithTransformer(1, 1500)
            .WithDevice(DeviceKind.BaseLoad, homes).WithDevice(DeviceKind.SolarPv, homes)
            .WithDevice(DeviceKind.Battery, homes).Build();
        (SimState State, ReferenceEngine Engine, DeviceCommunications Link) Start()
        {
            SimState state = new(Build());
            DeviceCommunications link = new(state, seed: 7);
            foreach (uint id in state.City.Devices.SelectMany(table => table.DeviceIds.ToArray()))
            {
                // Delayed, lossy and offline devices share queues, where order would show.
                DeviceOutage[] outages = id % 7 == 0 ? [new DeviceOutage(20, 40)] : [];
                link.ConfigureDevice(id, id % 3 == 0 ? new DeviceLinkProfile(0, 4, 0.2) : default, outages);
            }

            return (state, new ReferenceEngine(state, maxDegreeOfParallelism: 1, communications: link), link);
        }

        var actual = Start();
        var expected = Start();
        CityTelemetry telemetry = new(actual.State, actual.Link, threads);
        Dictionary<uint, DeviceObservation> sent = [];
        Dictionary<uint, long> published = [];
        List<Publication> frames = [];
        int readings = 0;
        for (int tick = 0; tick < 70; tick++)
        {
            actual.State.IrradianceWPerM2 = expected.State.IrradianceWPerM2 = tick % 20 * 45f;
            actual.Engine.Step();
            expected.Engine.Step();
            frames.Clear();
            telemetry.Collect(frames);

            List<DeviceReading>[] batches = [[], []];
            foreach (DeviceTable table in expected.State.City.Devices)
            {
                TelemetryPolicy policy = TelemetryPolicy.For(table.Kind);
                for (int row = 0; row < table.Count; row++)
                {
                    uint id = table.DeviceIds[row];
                    DeviceObservation sample = expected.Link.SampleReading(id);
                    DeviceObservation? last = sent.TryGetValue(id, out DeviceObservation previous) ? previous : null;
                    if (policy.ShouldReport(sample, last, out bool heartbeat)
                        && expected.Link.TrySendReading(sample with { IsHeartbeat = heartbeat }))
                    {
                        sent[id] = sample;
                    }

                    if (expected.Link.GetReading(id, long.MaxValue, out DeviceObservation delivered) != DeviceReadingStatus.Missing
                        && delivered.SimTimeSeconds > published.GetValueOrDefault(id, -1))
                    {
                        published[id] = delivered.SimTimeSeconds;
                        batches[expected.State.City.HomeCircuitIndex[table.HomeIndices[row]]].Add(new DeviceReading
                        {
                            DeviceId = id,
                            SimTimeSeconds = delivered.SimTimeSeconds,
                            PowerKw = delivered.PowerKw,
                            StateOfChargeFraction = delivered.StateOfChargeFraction,
                            TemperatureC = delivered.TemperatureC,
                            IsHeartbeat = delivered.IsHeartbeat,
                            UnderDispatch = delivered.UnderDispatch,
                        });
                    }
                }
            }

            for (int circuit = 0; circuit < 2; circuit++)
            {
                TelemetryBatch batch = (TelemetryBatch)frames[circuit].Message;
                batch.Readings.SequenceEqual(batches[circuit]).ShouldBeTrue($"circuit {circuit + 1} at tick {tick}");
                readings += batch.Readings.Count;
            }
        }

        readings.ShouldBeGreaterThan(20_000);
    }

    private static (ReferenceEngine, DeviceCommunications, CityTelemetry) Create(City city)
    {
        SimState state = new(city);
        DeviceCommunications link = new(state);
        return (new ReferenceEngine(state, maxDegreeOfParallelism: 1, communications: link), link, new CityTelemetry(state, link));
    }
}
