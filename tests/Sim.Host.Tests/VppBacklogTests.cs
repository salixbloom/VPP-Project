using Contracts;
using Contracts.V1;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Sim.Host.Tests;

/// <summary>Waiting for a VPP that is behind, so the broker never drops its messages (decision 0083).</summary>
[Trait("Category", "Unit")]
public sealed class VppBacklogTests
{
    private readonly FakeTimeProvider _clock = new();

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 30)]
    [InlineData(50, 9)]
    [InlineData(250, 1)]
    [InlineData(500, 0)]
    public void The_run_leads_by_no_more_than_the_broker_can_hold(int circuits, long lead)
    {
        VppBacklog backlog = new(circuits, _clock);
        Telemetry(backlog, sent: 100 + lead, done: 100);
        backlog.ShouldWait().ShouldBeFalse();

        Telemetry(backlog, sent: 101 + lead, done: 100);
        backlog.ShouldWait().ShouldBeTrue();

        Telemetry(backlog, sent: 101 + lead, done: 101);
        backlog.ShouldWait().ShouldBeFalse();
    }

    [Fact]
    public void Meters_are_waited_for_as_well()
    {
        VppBacklog backlog = new(50, _clock);
        backlog.Report(new IngestProgress { TelemetrySimTimeSeconds = 6000, MeterSimTimeSeconds = 3000 });
        backlog.Published(Topics.Telemetry(1), 6000);
        backlog.Published(Topics.Meters(1), 5700);
        backlog.ShouldWait().ShouldBeFalse();

        backlog.Published(Topics.Meters(1), 6000);
        backlog.ShouldWait().ShouldBeTrue();
    }

    [Fact]
    public void Nothing_waits_without_a_VPP_or_for_a_stream_it_is_not_receiving()
    {
        VppBacklog backlog = new(50, _clock);
        backlog.Published(Topics.Telemetry(1), 5000);
        backlog.ShouldWait().ShouldBeFalse();

        backlog.Report(new IngestProgress());
        backlog.ShouldWait().ShouldBeFalse();
    }

    [Fact]
    public void A_VPP_that_goes_silent_stops_holding_the_run()
    {
        VppBacklog backlog = new(50, _clock);
        Telemetry(backlog, sent: 5000, done: 100);
        backlog.ShouldWait().ShouldBeTrue();
        backlog.HoldingBack.ShouldBeTrue();

        _clock.Advance(VppBacklog.SilenceLimit + TimeSpan.FromSeconds(1));
        backlog.ShouldWait().ShouldBeFalse();
        backlog.HoldingBack.ShouldBeFalse();
    }

    [Fact]
    public void A_stalled_VPP_gets_one_more_step_at_a_time()
    {
        VppBacklog backlog = new(50, _clock);
        Telemetry(backlog, sent: 5000, done: 100);
        for (int i = 0; i < 2; i++)
        {
            for (int second = 0; second < 5; second++)
            {
                backlog.ShouldWait().ShouldBeTrue();
                _clock.Advance(TimeSpan.FromSeconds(1));
                Telemetry(backlog, sent: 5000, done: 100);
            }

            _clock.Advance(TimeSpan.FromMilliseconds(1));
            backlog.ShouldWait().ShouldBeFalse();
        }
    }

    [Fact]
    public void Progress_left_over_from_an_earlier_run_does_not_hold_a_new_one()
    {
        VppBacklog backlog = new(50, _clock);
        Telemetry(backlog, sent: 5, done: 80_000);
        backlog.ShouldWait().ShouldBeFalse();
    }

    private static void Telemetry(VppBacklog backlog, long sent, long done)
    {
        backlog.Published(Topics.Telemetry(1), sent);
        backlog.Report(new IngestProgress { TelemetrySimTimeSeconds = done });
    }
}
