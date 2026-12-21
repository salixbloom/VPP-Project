using Contracts.V1;
using Shouldly;
using Vpp.Dispatch;
using Xunit;

namespace Vpp.Ingest.Tests;

[Trait("Category", "Unit")]
public sealed class ClosedLoopFiringResponseTests
{
    [Fact]
    public void Acknowledgements_distinguish_accepted_power_from_allocations_and_missing_responses()
    {
        EventHistory history = new();
        DispatchOutcome[] outcomes =
        [
            new(10, new DispatchCommand { DeviceId = 10, CommandId = 1, SetpointKw = -3 }, DenialReason.None),
            new(20, new DispatchCommand { DeviceId = 20, CommandId = 2, SetpointKw = -2 }, DenialReason.None),
        ];
        ClosedLoopFiring firing = new(new DispatchScheduleEntry(1, 100, 5, 300),
            new PoolDispatchAttempt(true, null, new DispatchTargetResult(outcomes, 5, 5)));
        ClosedLoopFiringResponse pending = ClosedLoopFiringResponse.From(firing, history);
        pending.AchievedKw.ShouldBe(5f);
        pending.AcceptedKw.ShouldBeNull();
        pending.IssuedCount.ShouldBe(2);
        pending.AcknowledgedCount.ShouldBe(0);

        DispatchAck ack = new() { CommandId = 1, DeviceId = 10, Result = DispatchResult.Partial, AcceptedKw = -1.5f };
        history.RecordAcknowledgement(ack);
        history.RecordAcknowledgement(ack);
        ClosedLoopFiringResponse partial = ClosedLoopFiringResponse.From(firing, history);
        partial.AcceptedKw.ShouldBe(1.5f);
        partial.AcknowledgedCount.ShouldBe(1);

        history.RecordAcknowledgement(new DispatchAck { CommandId = 2, DeviceId = 20, Result = DispatchResult.RejectedNotEnrolled });
        ClosedLoopFiringResponse complete = ClosedLoopFiringResponse.From(firing, history);
        complete.AcceptedKw.ShouldBe(1.5f);
        complete.AcknowledgedCount.ShouldBe(2);
    }
}
