using Contracts.V1;
using Shouldly;
using Xunit;

namespace Vpp.Ingest.Tests;

/// <summary>What the VPP tells the simulation it has processed (decision 0083).</summary>
[Trait("Category", "Unit")]
public sealed class IngestProgressTrackerTests
{
    [Fact]
    public void Reports_each_stream_and_follows_a_restarted_simulation_back_to_zero()
    {
        using IngestProgressTracker tracker = new();
        tracker.TelemetryProcessed(900);
        tracker.MetersProcessed(600);
        tracker.Snapshot().ShouldBe(new IngestProgress { TelemetrySimTimeSeconds = 900, MeterSimTimeSeconds = 600 });

        tracker.TelemetryProcessed(1);
        tracker.Snapshot().TelemetrySimTimeSeconds.ShouldBe(1);
    }

    [Fact]
    public void A_lost_subscription_reports_zero_so_nothing_waits_for_it()
    {
        using IngestProgressTracker tracker = new();
        tracker.TelemetryProcessed(900);
        tracker.MetersProcessed(600);
        tracker.TelemetryDisconnected();
        tracker.Snapshot().ShouldBe(new IngestProgress { MeterSimTimeSeconds = 600 });
        tracker.MetersDisconnected();
        tracker.Snapshot().ShouldBe(new IngestProgress());
    }

    [Fact]
    public async Task Changes_between_reports_are_merged_into_one()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using IngestProgressTracker tracker = new();
        tracker.TelemetryProcessed(1);
        tracker.TelemetryProcessed(2);
        tracker.TelemetryProcessed(2);

        Task first = tracker.WaitForChangeAsync(Timeout.InfiniteTimeSpan, ct);
        first.IsCompletedSuccessfully.ShouldBeTrue();
        Task second = tracker.WaitForChangeAsync(Timeout.InfiniteTimeSpan, ct);
        second.IsCompleted.ShouldBeFalse();
        tracker.TelemetryProcessed(3);
        await second;
    }
}
