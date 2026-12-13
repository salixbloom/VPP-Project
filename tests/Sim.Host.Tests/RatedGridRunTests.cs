using System.Buffers;
using Contracts;
using Contracts.V1;
using MQTTnet;
using MQTTnet.Protocol;
using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Sim.Grid;
using Tests.Shared;
using Xunit;

namespace Sim.Host.Tests;

public sealed class RatedGridRunTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Publishes_only_edges_and_retries_failed_message_before_the_next_step()
    {
        City city = new TestCityBuilder()
            .WithTransformer(0, 1)
            .WithTransformer(1, 1)
            .WithDevice(Sim.Core.Cities.DeviceKind.SolarPv, [0, 1])
            .Build();
        SimState state = new(city);
        GridMonitor grid = new(new GridRatings([1f, 1f], [1f, 1f], [100f]));
        RatedGridRun run = new(new ReferenceEngine(state, gridObserver: grid), grid);
        List<GridConstraint> received = [];
        CancellationToken token = TestContext.Current.CancellationToken;

        Task Accept(MqttApplicationMessage message, CancellationToken ct)
        {
            ct.ShouldBe(token);
            GridConstraint constraint = MessageSerializer.Parse(GridConstraint.Parser, message.Payload.ToArray());
            message.Topic.ShouldBe(Topics.Constraints(constraint.CircuitId));
            message.QualityOfServiceLevel.ShouldBe(MqttQualityOfServiceLevel.AtLeastOnce);
            message.Retain.ShouldBeFalse();
            received.Add(constraint);
            return Task.CompletedTask;
        }

        await run.StepAndPublishAsync(Accept, token);
        received.ShouldBeEmpty();

        state.IrradianceWPerM2 = 900f;
        await Should.ThrowAsync<IOException>(() => run.StepAndPublishAsync((message, ct) =>
            message.Topic == Topics.Constraints(2)
                ? Task.FromException(new IOException("broker unavailable"))
                : Accept(message, ct), token));
        received.Select(value => value.CircuitId).ShouldBe([1u]);
        state.SimTimeSeconds.ShouldBe(2);

        await run.StepAndPublishAsync(Accept, token);
        received.Select(value => value.CircuitId).ShouldBe([1u, 2u]);
        received.ShouldAllBe(value => value.Constrained && value.SimTimeSeconds == 2
            && value.LoadingFraction > 1 && value.OverloadMinutes == 1d / 60);
        state.SimTimeSeconds.ShouldBe(2, "retry drains the existing step");

        await run.StepAndPublishAsync(Accept, token);
        received.Count.ShouldBe(2, "persistent overload has no new edge");

        state.IrradianceWPerM2 = 0f;
        await run.StepAndPublishAsync(Accept, token);
        received.Count.ShouldBe(4);
        received.Skip(2).ShouldAllBe(value => !value.Constrained && value.SimTimeSeconds == 4
            && value.LoadingFraction == 0 && value.OverloadMinutes == 2d / 60);
    }
}
