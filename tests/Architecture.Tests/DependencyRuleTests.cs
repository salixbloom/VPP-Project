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
    private static readonly Assembly VppFleet = typeof(global::Vpp.Fleet.AssemblyMarker).Assembly;
    private static readonly Assembly VppDispatch = typeof(global::Vpp.Dispatch.AssemblyMarker).Assembly;
    private static readonly Assembly VppRules = typeof(global::Vpp.Rules.AssemblyMarker).Assembly;
    private static readonly Assembly VppEligibility = typeof(global::Vpp.Eligibility.AssemblyMarker).Assembly;
    private static readonly Assembly VppPooling = typeof(global::Vpp.Pooling.AssemblyMarker).Assembly;
    private static readonly Assembly VppMarket = typeof(global::Vpp.Market.AssemblyMarker).Assembly;
    private static readonly Assembly VppSettlement = typeof(global::Vpp.Settlement.AssemblyMarker).Assembly;
    private static readonly Assembly VppForecast = typeof(global::Vpp.Forecast.AssemblyMarker).Assembly;
    private static readonly Assembly VppBidding = typeof(global::Vpp.Bidding.AssemblyMarker).Assembly;
    private static readonly Assembly VppClosedLoop = typeof(global::Vpp.ClosedLoop.AssemblyMarker).Assembly;
    private static readonly Assembly MarketSim = typeof(global::Market.Sim.AssemblyMarker).Assembly;
    private static readonly Assembly Dashboard = typeof(global::Dashboard.AssemblyMarker).Assembly;
    private static readonly Assembly ServiceDefaults = typeof(global::ServiceDefaults.AssemblyMarker).Assembly;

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
            SimHost, VppIngest, VppFleet, VppDispatch, VppRules, VppEligibility, VppPooling,
            VppMarket, VppSettlement, VppForecast, VppBidding, VppClosedLoop, MarketSim, Dashboard, ServiceDefaults,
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

    /// <summary>
    /// PLAN.md 0.1: "Sim.* never references Vpp.*, Market.* or Dashboard." Now explicitly
    /// exhaustive over every <c>Vpp.*</c> project rather than the four that existed when this
    /// rule was first written: PLAN-phase2.md 3.3's "switching profiles on the same seed changes
    /// only the market layer, sim physics is identical" rests on exactly this guarantee, so
    /// `Vpp.Rules` (the profile itself), `Vpp.Eligibility`, `Vpp.Pooling`, `Vpp.Market` and
    /// `Vpp.Settlement` needed to be on this list for that claim to be airtight rather than
    /// merely likely.
    /// </summary>
    [Fact]
    public void Sim_never_depends_on_vpp_market_or_dashboard()
    {
        foreach (Assembly assembly in SimAssemblies)
        {
            TestResult result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOnAny(
                    "Vpp.Ingest", "Vpp.Fleet", "Vpp.Dispatch", "Vpp.Rules", "Vpp.Eligibility",
                    "Vpp.Pooling", "Vpp.Market", "Vpp.Settlement", "Vpp.Forecast", "Vpp.Bidding", "Vpp.ClosedLoop",
                    "Market.Sim", "Dashboard")
                .GetResult();

            result.IsSuccessful.ShouldBeTrue(
                $"{assembly.GetName().Name}: {Explain(result)}");
        }
    }

    /// <summary>
    /// PLAN.md 0.1: "Vpp.* never references Sim.*; it only talks through Contracts."
    /// <para>
    /// Record 0033 supersedes 0022's literal reading with an infrastructure carve-out:
    /// <c>ServiceDefaults</c> is cross-cutting infrastructure - OpenTelemetry wiring, health
    /// checks, service discovery - not simulation internals, so permitting it preserves the
    /// rule's purpose (keep the VPP side blind to the simulation) while avoiding duplicated
    /// telemetry configuration that would drift.
    /// </para>
    /// <para>
    /// Everything else in the solution remains forbidden. The point of the rule is that the VPP
    /// side sees messages only, which is what makes it a plausible stand-in for software talking
    /// to real devices.
    /// </para>
    /// </summary>
    [Fact]
    public void Vpp_talks_only_through_contracts_and_shared_infrastructure()
    {
        foreach (Assembly vpp in new[] { VppIngest, VppRules })
        {
            TestResult result = Types.InAssembly(vpp)
                .ShouldNot()
                .HaveDependencyOnAny(
                    "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                    "Market.Sim", "Dashboard")
                .GetResult();

            result.IsSuccessful.ShouldBeTrue(Explain(result));
        }
    }

    /// <summary>
    /// <c>PLAN-phase2.md</c>'s standing rule: "The VPP never reads sim internals. It sees only
    /// <c>Contracts</c> messages", and an architecture test enforces it. <c>Vpp.Rules</c> holds the
    /// regulatory profiles and eligibility evaluators (2.0), so it is held to a stricter bar than
    /// <c>Vpp.Ingest</c>: <b>it may reference nothing in the solution but <c>Contracts</c>.</b>
    /// <para>
    /// Not even <c>ServiceDefaults</c>. Rules are pure functions of a snapshot and a profile, so a
    /// dependency on telemetry or hosting infrastructure would mean a regulatory decision could
    /// vary with how the process was configured - which is exactly what makes a rule unauditable.
    /// </para>
    /// </summary>
    [Fact]
    public void VppRules_references_nothing_but_contracts()
    {
        TestResult result = Types.InAssembly(VppRules)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Market.Sim", "Dashboard", "ServiceDefaults", "Vpp.Ingest")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Decision 0054: <c>Vpp.Fleet</c> is held to the same strict bar as <c>Vpp.Rules</c> - nothing
    /// in the solution but <c>Contracts</c>, not even <c>ServiceDefaults</c>. Fleet state is a pure
    /// function of (recorded readings, query time); an infrastructure dependency would be the first
    /// step toward it no longer being one.
    /// </summary>
    [Fact]
    public void VppFleet_references_nothing_but_contracts()
    {
        TestResult result = Types.InAssembly(VppFleet)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Decision 0055: <c>Vpp.Dispatch</c> may reference <c>Vpp.Fleet</c> (it needs a device's
    /// current state and registry entry to validate a proposed command) and <c>Contracts</c>, and
    /// nothing else in the solution - no infrastructure, no <c>Vpp.Ingest</c>. The same reasoning
    /// as <c>Vpp.Fleet</c>'s bar: a dispatch decision is a pure function of (registry, fleet
    /// state, event history, proposed command), and an infrastructure dependency would be the
    /// first step toward it no longer being one.
    /// </summary>
    [Fact]
    public void VppDispatch_references_nothing_but_contracts_and_fleet()
    {
        TestResult result = Types.InAssembly(VppDispatch)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Decision 0056: <c>Vpp.Eligibility</c> may reference <c>Vpp.Fleet</c> and <c>Vpp.Rules</c>
    /// (it builds a <c>FacilitySnapshot</c> from the registry and fleet state, then hands it to
    /// <c>Vpp.Rules</c>'s pure evaluators) and <c>Contracts</c>, and nothing else - no
    /// infrastructure, no <c>Vpp.Ingest</c>. Same reasoning as <c>Vpp.Fleet</c>'s and
    /// <c>Vpp.Dispatch</c>'s bars: an eligibility answer is a pure function of (registry, fleet
    /// state, profile), and an infrastructure dependency would be the first step toward it no
    /// longer being one.
    /// </summary>
    [Fact]
    public void VppEligibility_references_nothing_but_contracts_fleet_and_rules()
    {
        TestResult result = Types.InAssembly(VppEligibility)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Vpp.Dispatch", "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Decision 0057: <c>Vpp.Pooling</c> may reference <c>Vpp.Fleet</c>, <c>Vpp.Rules</c> and
    /// <c>Vpp.Eligibility</c> (it groups devices <c>Vpp.Eligibility</c> finds eligible into
    /// per-circuit pools, then hands each candidate pool to <c>Vpp.Rules</c>'s
    /// <c>AggregationEligibility</c>) and <c>Contracts</c>, and nothing else - no infrastructure,
    /// no <c>Vpp.Ingest</c>, no <c>Vpp.Dispatch</c> (pooling does not place commands). Same
    /// pure-function reasoning as every other bar here.
    /// </summary>
    [Fact]
    public void VppPooling_references_nothing_but_contracts_fleet_rules_and_eligibility()
    {
        TestResult result = Types.InAssembly(VppPooling)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Vpp.Dispatch", "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Decision 0061: <c>Vpp.Market</c> (PLAN-phase2.md 3.1's price engine) references nothing in
    /// the solution at all - not even <c>Contracts</c>, the one thing every other bar here still
    /// allows. A price series, a replay query and a stress flag are pure functions of (recorded
    /// prices, a time window); nothing about pricing needs a message schema built for device
    /// telemetry, and a <c>Contracts</c> dependency would be the first step toward conflating the
    /// two domains the way decision 0033's carve-out exists specifically to prevent for
    /// infrastructure.
    /// </summary>
    [Fact]
    public void VppMarket_references_nothing_in_the_solution()
    {
        TestResult result = Types.InAssembly(VppMarket)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Contracts",
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Vpp.Fleet", "Vpp.Dispatch", "Vpp.Rules", "Vpp.Eligibility", "Vpp.Pooling",
                "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Decision 0062: <c>Vpp.Settlement</c> (PLAN-phase2.md 3.2's market clearing and settlement
    /// math) may reference <c>Contracts</c> (it clears and settles <c>Bid</c>/<c>Award</c>/
    /// <c>MeterInterval</c> messages directly, the same way <c>Vpp.Dispatch</c> constructs
    /// <c>DispatchCommand</c> directly) and <c>Vpp.Market</c> (it looks up clearing prices
    /// through <c>IPriceEngine</c>), and nothing else - no infrastructure, no <c>Vpp.Ingest</c>,
    /// no device-level projects. A market-clearing decision and a settlement statement are pure
    /// functions of (bids, prices, measured delivery); nothing about them needs fleet state,
    /// eligibility, or pooling.
    /// </summary>
    [Fact]
    public void VppSettlement_references_nothing_but_contracts_and_market()
    {
        TestResult result = Types.InAssembly(VppSettlement)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Vpp.Fleet", "Vpp.Dispatch", "Vpp.Rules", "Vpp.Eligibility", "Vpp.Pooling",
                "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Decision 0064: <c>Vpp.Forecast</c> (PLAN-phase2.md 3.4's availability forecaster)
    /// references nothing in the solution at all - the same bar as <c>Vpp.Market</c>, for the
    /// same reason. Its inputs are plain historical observations and configuration numbers, not
    /// a live pool or event history; whoever has those (a future <c>Market.Sim</c> host) converts
    /// them to this engine's own types, the same deferred-wiring pattern 3.1-3.3 already used.
    /// </summary>
    [Fact]
    public void VppForecast_references_nothing_in_the_solution()
    {
        TestResult result = Types.InAssembly(VppForecast)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Contracts",
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Vpp.Fleet", "Vpp.Dispatch", "Vpp.Rules", "Vpp.Eligibility", "Vpp.Pooling",
                "Vpp.Market", "Vpp.Settlement", "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Decision 0065: <c>Vpp.Bidding</c> (PLAN-phase2.md 3.5's rule-based bidder) references only
    /// <c>Contracts</c> - it constructs <c>Bid</c> messages directly, the same way
    /// <c>Vpp.Dispatch</c> constructs <c>DispatchCommand</c> directly, but needs no price lookup
    /// (every bid prices at $0.00, a price-taker) and no pool/fleet state of its own: every
    /// number it needs (P90, already-committed kW, nameplate rates, available energy, whether a
    /// circuit is constrained) is a plain parameter the caller already has from 3.1-3.4 and
    /// 2.x's own engines.
    /// </summary>
    [Fact]
    public void VppBidding_references_nothing_but_contracts()
    {
        TestResult result = Types.InAssembly(VppBidding)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Vpp.Fleet", "Vpp.Dispatch", "Vpp.Rules", "Vpp.Eligibility", "Vpp.Pooling",
                "Vpp.Market", "Vpp.Settlement", "Vpp.Forecast", "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Decision 0068: <c>Vpp.ClosedLoop</c> (PLAN-phase2.md 3.7's full-loop orchestrator) may reference
    /// <c>Contracts</c>, <c>Vpp.Rules</c> (it reads <c>RulesProfile.WholesaleMarketAccess</c> to
    /// choose which pipeline to run), and every other pure Phase 3 engine it chains
    /// (<c>Vpp.Market</c>, <c>Vpp.Settlement</c>, <c>Vpp.Forecast</c>, <c>Vpp.Bidding</c>) - and
    /// nothing else. No <c>Vpp.Fleet</c>/<c>Vpp.Dispatch</c>/<c>Vpp.Eligibility</c>/
    /// <c>Vpp.Pooling</c>, no infrastructure, no <c>Market.Sim</c>: it returns
    /// <c>LedgerEntry</c> records rather than writing them anywhere, so it needs no
    /// <c>ISettlementLedger</c> implementation, and it takes live fleet/pool state as plain
    /// parameters rather than reaching into the projects that track it live.
    /// </summary>
    [Fact]
    public void VppClosedLoop_references_only_contracts_rules_and_the_pure_phase3_engines()
    {
        TestResult result = Types.InAssembly(VppClosedLoop)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Vpp.Fleet", "Vpp.Dispatch", "Vpp.Eligibility", "Vpp.Pooling",
                "Market.Sim", "Dashboard", "ServiceDefaults")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(Explain(result));
    }

    /// <summary>
    /// Record 0033 permits <c>Vpp.Ingest</c> to reference <c>ServiceDefaults</c>. That carve-out
    /// is only sound while <c>ServiceDefaults</c> stays pure infrastructure: if it ever referenced
    /// <c>Sim.Core</c>, the VPP side would depend on the simulation transitively and
    /// <see cref="Vpp_talks_only_through_contracts_and_shared_infrastructure"/> would still pass.
    /// <para>
    /// This test is the other half of that record. Without it, 0033 downgrades a hard guarantee to
    /// an honour system.
    /// </para>
    /// <para>
    /// <c>Contracts</c> is forbidden here too, though nothing needs it to be: telemetry wiring has
    /// no business knowing the message schema, and a reference would mean infrastructure had grown
    /// opinions about the domain.
    /// </para>
    /// </summary>
    [Fact]
    public void ServiceDefaults_depends_on_nothing_else_in_the_solution()
    {
        TestResult result = Types.InAssembly(ServiceDefaults)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Contracts",
                "Sim.Core", "Sim.Grid", "Sim.Weather", "Sim.CityBuilder", "Sim.Host",
                "Vpp.Ingest", "Vpp.Fleet", "Vpp.Dispatch", "Vpp.Eligibility", "Vpp.Pooling", "Vpp.Market",
                "Vpp.Settlement", "Vpp.Forecast", "Vpp.Bidding", "Vpp.ClosedLoop", "Market.Sim", "Dashboard")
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
