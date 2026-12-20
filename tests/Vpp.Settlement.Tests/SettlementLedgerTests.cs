using System.Globalization;
using System.Reflection;
using Contracts.V1;
using Shouldly;
using Vpp.Settlement;
using Xunit;

namespace Vpp.Settlement.Tests;

public sealed class SettlementLedgerTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ISettlementLedger_exposes_no_update_or_delete_method()
    {
        // PLAN-phase2.md 3.6: "no code path updates or deletes ledger rows" - checked by
        // reflecting over the interface's own members, not by auditing every implementation by
        // hand. A method literally cannot be called if it does not exist.
        MethodInfo[] methods = typeof(ISettlementLedger).GetMethods();

        methods.ShouldAllBe(method =>
            !method.Name.Contains("Update", StringComparison.OrdinalIgnoreCase)
            && !method.Name.Contains("Delete", StringComparison.OrdinalIgnoreCase)
            && !method.Name.Contains("Remove", StringComparison.OrdinalIgnoreCase));
        methods.Select(method => method.Name).ShouldBe(["AppendAsync"]);
    }

    [Fact]
    [Trait("Category", "Property")]
    public async Task No_device_is_ever_paid_twice_for_the_same_service_in_the_same_interval()
    {
        InMemorySettlementLedger ledger = new();
        LedgerEntry entry = new(1, LedgerServices.Capacity, 0, 3600, 70m, 30m);

        await ledger.AppendAsync(entry, TestContext.Current.CancellationToken);
        // A retried append of the identical key, as a restart mid-interval would produce.
        await ledger.AppendAsync(entry with { CustomerShareUsd = 999m }, TestContext.Current.CancellationToken);

        ledger.AllEntries.Count.ShouldBe(1);
        ledger.AllEntries.Single().CustomerShareUsd.ShouldBe(70m, "the first write for a key wins, not the latest");
    }

    [Theory]
    [Trait("Category", "Property")]
    [InlineData(1, LedgerServices.Capacity, 0L)]
    [InlineData(7, LedgerServices.Reserves, 3600L)]
    [InlineData(42, LedgerServices.DayAheadEnergy, 86_400L)]
    public async Task Distinct_keys_never_collide_across_a_deterministic_sweep(
        uint deviceId, string service, long intervalStartSeconds)
    {
        InMemorySettlementLedger ledger = new();
        LedgerEntry first = new(deviceId, service, intervalStartSeconds, 3600, 10m, 5m);
        LedgerEntry differentDevice = first with { DeviceId = deviceId + 1 };
        LedgerEntry differentService = first with { Service = service + "X" };
        LedgerEntry differentInterval = first with { IntervalStartSeconds = intervalStartSeconds + 1 };

        foreach (LedgerEntry entry in new[] { first, differentDevice, differentService, differentInterval })
        {
            await ledger.AppendAsync(entry, TestContext.Current.CancellationToken);
        }

        ledger.AllEntries.Count.ShouldBe(4, "each key differs in exactly one field, so none should collide");
    }

    [Fact]
    [Trait("Category", "Financial")]
    public void Every_entrys_two_shares_sum_to_its_own_total_exactly()
    {
        LedgerEntry entry = new(1, LedgerServices.Capacity, 0, 3600, 70.33m, 29.67m);

        entry.TotalUsd.ShouldBe(100.00m);
    }

    /// <summary>
    /// PLAN-phase2.md 3.6's golden test: a fixed scenario - three devices, one of them net
    /// metered - produces an identical ledger, entry by entry. Reviewed against the scenario's
    /// own arithmetic (decision 0066) before being committed, not accepted because it made the
    /// test pass (the same discipline <c>ThermalGoldenTests</c> documents for its own golden).
    /// </summary>
    [Fact]
    [Trait("Category", "Golden")]
    public async Task A_fixed_three_device_scenario_produces_an_identical_ledger()
    {
        InMemorySettlementLedger ledger = new();
        const decimal CustomerSharePercent = 70m;

        // Device 1: a capacity award, $1,000 for the season.
        (decimal customer1, decimal vpp1) = RevenueSplit.Split(1000.00m, CustomerSharePercent);
        await ledger.AppendAsync(
            new LedgerEntry(1, LedgerServices.Capacity, 0, 31_536_000, customer1, vpp1),
            TestContext.Current.CancellationToken);

        // Device 2: a reserves award, $50 for the hour.
        (decimal customer2, decimal vpp2) = RevenueSplit.Split(50.00m, CustomerSharePercent);
        await ledger.AppendAsync(
            new LedgerEntry(2, LedgerServices.Reserves, 3600, 3600, customer2, vpp2),
            TestContext.Current.CancellationToken);

        // Device 3: would earn $12.34 of day-ahead energy, but it is net metered - decision 0066
        // means no wholesale energy entry is ever appended for it at all.
        bool device3NetMetered = true;
        if (NetMeteringRule.IsPayable(device3NetMetered, MarketProduct.DayAheadEnergy))
        {
            (decimal customer3, decimal vpp3) = RevenueSplit.Split(12.34m, CustomerSharePercent);
            await ledger.AppendAsync(
                new LedgerEntry(3, LedgerServices.DayAheadEnergy, 0, 3600, customer3, vpp3),
                TestContext.Current.CancellationToken);
        }

        string path = Path.Combine(AppContext.BaseDirectory, "GoldenFiles", "settlement-ledger.csv");
        string[] expectedLines = await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken);
        string[] actualLines =
        [
            "device_id,service,interval_start_seconds,interval_duration_seconds,customer_share_usd,vpp_share_usd",
            .. ledger.AllEntries
                .OrderBy(entry => entry.DeviceId)
                .Select(entry => string.Join(',',
                    entry.DeviceId.ToString(CultureInfo.InvariantCulture),
                    entry.Service,
                    entry.IntervalStartSeconds.ToString(CultureInfo.InvariantCulture),
                    entry.IntervalDurationSeconds.ToString(CultureInfo.InvariantCulture),
                    entry.CustomerShareUsd.ToString(CultureInfo.InvariantCulture),
                    entry.VppShareUsd.ToString(CultureInfo.InvariantCulture))),
        ];

        actualLines.ShouldBe(expectedLines);
    }
}
