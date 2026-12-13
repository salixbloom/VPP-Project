using System.Diagnostics;
using Shouldly;
using Xunit;

namespace Sim.Host.Tests;

public sealed class PublishLogTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void The_latest_untraced_batch_does_not_inherit_an_earlier_trace()
    {
        PublishLog log = new();
        using Activity activity = new("publish");
        activity.SetIdFormat(ActivityIdFormat.W3C);
        activity.Start();
        log.Record(7, activity);
        log.Snapshot().ShouldBe(new PublishSnapshot(1, 7, activity.TraceId.ToHexString(), activity.SpanId.ToHexString()));

        log.Record(8, null);
        log.Snapshot().ShouldBe(new PublishSnapshot(2, 8, null, null));
    }
}
