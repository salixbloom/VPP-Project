using System.Reflection;
using NetArchTest.Rules;
using Shouldly;
using Xunit;

// xunit.v3 introduces Xunit.TestResult, which collides with NetArchTest's type of the same name.
using TestResult = NetArchTest.Rules.TestResult;

namespace Architecture.Tests;

/// <summary>
/// Enforces the dependency rules in PLAN.md 0.1. These are guards: they are expected to pass
/// trivially while the projects are near-empty, and to start failing the moment someone wires a
/// dependency the layering forbids.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class DependencyRuleTests
{
    private static readonly Assembly Contracts = typeof(global::Contracts.AssemblyMarker).Assembly;
    private static readonly Assembly SimCore = typeof(global::Sim.Core.AssemblyMarker).Assembly;
    private static readonly Assembly SimGrid = typeof(global::Sim.Grid.AssemblyMarker).Assembly;
    private static readonly Assembly SimWeather = typeof(global::Sim.Weather.AssemblyMarker).Assembly;
    private static readonly Assembly SimCityBuilder = typeof(global::Sim.CityBuilder.AssemblyMarker).Assembly;
    private static readonly Assembly SimHost = typeof(global::Sim.Host.AssemblyMarker).Assembly;
    private static readonly Assembly VppIngest = typeof(global::Vpp.Ingest.AssemblyMarker).Assembly;
    private static readonly Assembly MarketSim = typeof(global::Market.Sim.AssemblyMarker).Assembly;
    private static readonly Assembly Dashboard = typeof(global::Dashboard.AssemblyMarker).Assembly;

    private static readonly Assembly[] SimAssemblies =
    [
        SimCore, SimGrid, SimWeather, SimCityBuilder, SimHost,
    ];

    /// <summary>
    /// NetArchTest reports a rule over zero types as a pass, so a type-less assembly would make
    /// the rules silently meaningless. Note this test cannot fire for a *deleted*
    /// <c>AssemblyMarker</c>: the <c>typeof</c> references below make that a compile error
    /// (CS0400, verified). It is a live guard only if these assemblies are ever resolved by name
    /// instead - e.g. <c>Assembly.Load("Sim.Core")</c> - which is the refactor it is here to catch.
    /// </summary>
    [Fact]
    public void Every_inspected_assembly_contains_types()
    {
        Assembly[] all =
        [
            Contracts, SimCore, SimGrid, SimWeather, SimCityBuilder,
            SimHost, VppIngest, MarketSim, Dashboard,
        ];

        foreach (Assembly assembly in all)
        {
            Types.InAssembly(assembly).GetTypes().ShouldNotBeEmpty(
                $"{assembly.GetName().Name} has no types, so architecture rules over it are vacuous.");
        }
    }

    /// <summary>PLAN.md 0.1: "Contracts depends on nothing in the solution."</summary>
    [Fact]
    public void Contracts_depends_on_nothing_else_in_the_solution()
    {
        TestResult result = Types.InAssembly(Contracts)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>PLAN.md 0.1: "Sim.* never references Vpp.*, Market.* or Dashboard."</summary>
    [Fact]
    public void Sim_never_depends_on_vpp_market_or_dashboard()
    {
        foreach (Assembly assembly in SimAssemblies)
        {
            TestResult result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOnAny("Vpp.Ingest", "Market.Sim", "Dashboard")
                .GetResult();

            result.IsSuccessful.ShouldBeTrue(
                $"{assembly.GetName().Name}: {Explain(result)}");
        }
    }

    /// <summary>
    /// PLAN.md 0.1: "Vpp.* never references Sim.*; it only talks through Contracts."
    /// Enforced literally per user decision 2026-12-09: Contracts is the ONLY in-solution
    /// dependency Vpp.* may have - ServiceDefaults included. See the Phase 0.6 consequence
    /// recorded in .agent/CONTINUITY.md.
    /// </summary>
    [Fact]
    public void Vpp_talks_only_through_contracts()
    {
        TestResult result = Types.InAssembly(VppIngest)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// PLAN.md 0.1: "Sim.Core doesn't reference MQTT, ASP.NET or database packages."
    /// Sim.Core is the hot path; infrastructure dependencies there would wreck the
    /// zero-allocation and determinism guarantees.
    /// </summary>
    [Fact]
    public void SimCore_depends_on_no_infrastructure()
    {
        TestResult result = Types.InAssembly(SimCore)
            .ShouldNot()
            .HaveDependencyOnAny(
                "MQTTnet",
                "Microsoft.AspNetCore",
                "Npgsql",
                "Microsoft.EntityFrameworkCore",
                "System.Data.Common",
                "Testcontainers")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    private static string Explain(TestResult result) =>
        result.FailingTypeNames is null
            ? "rule failed with no failing types reported"
            : $"offending types: {string.Join(", ", result.FailingTypeNames)}";
}
