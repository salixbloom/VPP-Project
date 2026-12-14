using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Host;
using Tests.Shared;
using Xunit;

namespace Sim.Host.Tests;

public sealed class SimulationMetricsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task Reports_tick_work_and_exposes_a_pending_broker_acknowledgement(bool eventDriven)
    {
        SimState state = new(new TestCityBuilder().WithTransformer(0, 3).Build());
        DeviceCommunications link = new(state);
        FakeTimeProvider clock = new();
        PublishLag lag = new(clock);
        using SimulationMetrics metrics = new(lag);
        CityRun run = eventDriven
            ? new CityRun(new EventDrivenEngine(state, communications: link), link, lag, null)
            : new CityRun(new ReferenceEngine(state, communications: link), link, lag);
        run.Metrics = metrics;

        using MeterListener listener = new();
        ConcurrentDictionary<string, (double Value, string? Engine)> samples = new(StringComparer.Ordinal);
        listener.InstrumentPublished = (instrument, consumer) =>
        {
            if (instrument.Meter.Name == "SpokaneVpp.Sim")
            {
                consumer.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            samples[instrument.Name] = (value, tags.IsEmpty ? null : (string?)tags[0].Value));
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            samples[instrument.Name] = (value, tags.IsEmpty ? null : (string?)tags[0].Value));
        listener.SetMeasurementEventCallback<int>((instrument, value, _, _) =>
            samples[instrument.Name] = (value, null));
        listener.Start();

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task pending = run.StepAndPublishAsync((_, _) => release.Task, null, null, TestContext.Current.CancellationToken);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            listener.RecordObservableInstruments();
            string engine = eventDriven ? "eventDriven" : "reference";
            samples["sim.tick.duration"].Engine.ShouldBe(engine);
            samples["sim.tick.duration"].Value.ShouldBeGreaterThanOrEqualTo(0);
            samples["sim.home.steps"].ShouldBe((3, engine));
            samples.ContainsKey("sim.events.processed").ShouldBe(eventDriven);
            if (eventDriven)
            {
                samples["sim.events.processed"].ShouldBe((6, engine));
            }

            samples["sim.publish.pending"].Value.ShouldBe(1);
            samples["sim.publish.oldest_pending"].Value.ShouldBe(3);
            samples.ContainsKey("sim.messages.published").ShouldBeFalse();
        }
        finally
        {
            release.SetResult();
        }

        await pending;
        listener.RecordObservableInstruments();
        samples["sim.publish.pending"].Value.ShouldBe(0);
        samples["sim.publish.oldest_pending"].Value.ShouldBe(0);
        samples["sim.messages.published"].Value.ShouldBe(1);
        samples["sim.publish.lag"].Value.ShouldBe(3);
    }
}
