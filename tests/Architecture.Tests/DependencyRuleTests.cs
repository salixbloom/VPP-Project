using System.Reflection;
using System.Xml.Linq;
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
    private static readonly Assembly SimCore = typeof(global::Sim.Core.AssemblyMarker).Assembly;

    private static readonly Assembly[] InspectedAssemblies =
    [
        SimCore,
        typeof(global::Contracts.AssemblyMarker).Assembly,
        typeof(global::ServiceDefaults.AssemblyMarker).Assembly,
        typeof(global::Sim.Grid.AssemblyMarker).Assembly,
        typeof(global::Sim.Weather.AssemblyMarker).Assembly,
        typeof(global::Sim.CityBuilder.AssemblyMarker).Assembly,
        typeof(global::Sim.Host.AssemblyMarker).Assembly,
        typeof(global::Vpp.Ingest.AssemblyMarker).Assembly,
        typeof(global::Vpp.Fleet.AssemblyMarker).Assembly,
        typeof(global::Vpp.Dispatch.AssemblyMarker).Assembly,
        typeof(global::Vpp.Rules.AssemblyMarker).Assembly,
        typeof(global::Vpp.Pooling.AssemblyMarker).Assembly,
        typeof(global::Vpp.Market.AssemblyMarker).Assembly,
        typeof(global::Vpp.Settlement.AssemblyMarker).Assembly,
        typeof(global::Vpp.Forecast.AssemblyMarker).Assembly,
        typeof(global::Vpp.Bidding.AssemblyMarker).Assembly,
        typeof(global::Market.Sim.AssemblyMarker).Assembly,
        typeof(global::Dashboard.AssemblyMarker).Assembly,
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
        foreach (Assembly assembly in InspectedAssemblies)
        {
            Types.InAssembly(assembly).GetTypes().ShouldNotBeEmpty(
                $"{assembly.GetName().Name} has no types, so architecture rules over it are vacuous.");
        }
    }

    /// <summary>
    /// Every project under <c>src/</c> and the only solution projects it may reference, kept exact so
    /// an unused reference fails too. The layering behind it:
    /// <list type="bullet">
    /// <item><c>Contracts</c> depends on nothing, and <c>Sim.*</c> never references the VPP, the market
    /// or the dashboard (PLAN.md 0.1). Switching rules profiles therefore cannot change the physics.</item>
    /// <item>The VPP side never references <c>Sim.*</c>: it sees messages only, as software talking to
    /// real devices would.</item>
    /// <item><c>ServiceDefaults</c> is allowed in the hosts (decision 0033). That is only sound while it
    /// references nothing itself, or the hosts would reach the simulation through it.</item>
    /// <item>The <c>Vpp.*</c> engines reference no host and not <c>ServiceDefaults</c>, so an eligibility,
    /// pooling, dispatch or settlement answer depends only on its inputs (decisions 0054 to 0065 and
    /// 0100).</item>
    /// </list>
    /// </summary>
    private static readonly Dictionary<string, string[]> AllowedReferences = new()
    {
        ["Contracts"] = [],
        ["ServiceDefaults"] = [],
        ["Sim.Core"] = [],
        ["Sim.Grid"] = ["Sim.Core"],
        ["Sim.Weather"] = ["Sim.Core"],
        ["Sim.CityBuilder"] = ["Sim.Core"],
        ["Sim.Host"] = ["Contracts", "ServiceDefaults", "Sim.CityBuilder", "Sim.Core", "Sim.Grid", "Sim.Weather"],
        ["Vpp.Rules"] = ["Contracts"],
        ["Vpp.Fleet"] = ["Contracts"],
        ["Vpp.Bidding"] = ["Contracts"],
        ["Vpp.Market"] = [],
        ["Vpp.Forecast"] = [],
        ["Vpp.Dispatch"] = ["Contracts", "Vpp.Fleet"],
        ["Vpp.Pooling"] = ["Contracts", "Vpp.Fleet", "Vpp.Rules"],
        ["Vpp.Settlement"] = ["Contracts", "Vpp.Market"],
        ["Vpp.Ingest"] =
        [
            "Contracts", "ServiceDefaults", "Vpp.Dispatch", "Vpp.Fleet", "Vpp.Forecast", "Vpp.Pooling",
            "Vpp.Rules", "Vpp.Settlement",
        ],
        ["Market.Sim"] = ["Contracts", "ServiceDefaults", "Vpp.Bidding", "Vpp.Market", "Vpp.Settlement"],
        ["Dashboard"] = ["Contracts", "ServiceDefaults"],
        ["AppHost"] = ["Dashboard", "Market.Sim", "Sim.Host", "Vpp.Ingest"],
    };

    [Fact]
    public void Every_project_references_exactly_what_the_table_allows()
    {
        Dictionary<string, string[]> actual = Directory
            .EnumerateFiles(Path.Combine(AppHostWiringTests.RepositoryRoot, "src"), "*.csproj", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetFileNameWithoutExtension(path), DeclaredReferences);

        actual.Keys.Order().ShouldBe(AllowedReferences.Keys.Order(), "each project in src needs a row in the table");
        foreach ((string project, string[] allowed) in AllowedReferences)
        {
            actual[project].ShouldBe(allowed, ignoreOrder: true, project);
        }
    }

    /// <summary>
    /// Project references flow through to their users, so code can use a project its own file never
    /// names. The compiled assembly shows what it really uses.
    /// </summary>
    [Fact]
    public void Compiled_assemblies_use_only_the_projects_the_table_allows()
    {
        foreach (Assembly assembly in InspectedAssemblies)
        {
            string name = assembly.GetName().Name!;
            assembly.GetReferencedAssemblies()
                .Select(reference => reference.Name!)
                .Where(AllowedReferences.ContainsKey)
                .Except(AllowedReferences[name])
                .ShouldBeEmpty($"{name} uses a project the table does not allow");
        }
    }

    private static string[] DeclaredReferences(string projectPath) =>
    [
        .. XDocument.Load(projectPath).Descendants("ProjectReference")
            .Select(reference => reference.Attribute("Include")!.Value.Replace('\\', '/'))
            .Select(path => Path.GetFileNameWithoutExtension(path)),
    ];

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
