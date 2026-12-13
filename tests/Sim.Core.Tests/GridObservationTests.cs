using Shouldly;
using Sim.Core.Cities;
using Sim.Core.Engine;
using Tests.Shared;
using Xunit;

namespace Sim.Core.Tests;

public sealed class GridObservationTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void The_observer_sees_the_completed_serial_rollup_once_per_step()
    {
        City city = new TestCityBuilder()
            .WithTransformer(0, 1)
            .WithTransformer(1, 1)
            .WithDevice(DeviceKind.SolarPv, [0, 1])
            .Build();
        SimState state = new(city) { IrradianceWPerM2 = 900f };
        StepObserver observer = new();
        ReferenceEngine engine = new(state, maxDegreeOfParallelism: 2, gridObserver: observer);

        engine.Step(7);

        observer.Count.ShouldBe(1);
        observer.EndSeconds.ShouldBe(7);
        observer.Duration.ShouldBe(7);
        observer.Transformers.ShouldBe(state.TransformerNetKw.ToArray());
        observer.Circuits.ShouldBe(state.CircuitNetKw.ToArray());
        observer.Substations.ShouldBe(state.SubstationNetKw.ToArray());
        observer.Substations.Single().ShouldBeLessThan(0);

        engine.Step(3);
        observer.Count.ShouldBe(2);
        observer.EndSeconds.ShouldBe(10);
        observer.Duration.ShouldBe(3);
    }

    private sealed class StepObserver : IGridObserver
    {
        internal int Count { get; private set; }
        internal long EndSeconds { get; private set; }
        internal int Duration { get; private set; }
        internal double[] Transformers { get; private set; } = [];
        internal double[] Circuits { get; private set; } = [];
        internal double[] Substations { get; private set; } = [];

        public void Observe(long stepEndSeconds, int stepSeconds,
            ReadOnlySpan<double> transformerKw, ReadOnlySpan<double> circuitKw, ReadOnlySpan<double> substationKw)
        {
            Count++;
            EndSeconds = stepEndSeconds;
            Duration = stepSeconds;
            Transformers = transformerKw.ToArray();
            Circuits = circuitKw.ToArray();
            Substations = substationKw.ToArray();
        }
    }
}
