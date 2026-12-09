using Shouldly;
using Xunit;

namespace Contracts.Tests;

/// <summary>
/// Smoke test for the Verify snapshot tooling itself, not for any production type.
/// PLAN.md 0.4 depends on Verify for serialized-byte-layout snapshots and 1.7 for parsed-sample
/// snapshots, so this proves the Verify + xunit.v3 + Microsoft.Testing.Platform combination
/// actually produces and compares a snapshot. Delete it once real snapshot tests exist.
/// </summary>
[Trait("Category", "Contract")]
public class VerifyToolingSmokeTests
{
    [Fact]
    public Task Verify_produces_and_compares_a_snapshot()
    {
        var target = new
        {
            Convention = "positive kW = drawing from the grid",
            Units = new[] { "kW", "kWh", "degC" },
            SimTimeSeconds = 1_800L,
        };

        return Verify(target);
    }

    [Fact]
    public void Shouldly_and_xunit_v3_are_wired()
    {
        (2 + 2).ShouldBe(4);
    }
}
