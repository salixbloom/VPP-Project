using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class MoneyViewTests : Bunit.BunitContext
{
    [Fact]
    public void No_entries_shows_the_empty_state()
    {
        IRenderedComponent<MoneyView> component = Render<MoneyView>(parameters => parameters
            .Add(p => p.Entries, []));

        component.Find(".readouts:last-child").TextContent.ShouldContain("Payments so far: none");
        component.FindAll("table").Count.ShouldBe(0);
    }

    [Fact]
    public void Access_fees_are_paid_but_are_not_calls()
    {
        LedgerEntryDto[] entries = [new(1, "Access", 0, 86_400, 1.5m, 0.125m), new(2, "Access", 0, 86_400, 1.5m, 0.125m),
            new(1, "Emergency", 3600, 3600, 2000m, 0m)];
        IRenderedComponent<MoneyView> component = Render<MoneyView>(parameters => parameters.Add(p => p.Entries, entries)
            .Add(p => p.Status, new CapacitySettlementStatusDto(true, 325m, 0.01m, 80m, 2, AccessFees: 1, EmergencyShortfallUsdPerKwh: 3.954m)));

        string text = component.Markup;
        component.FindAll("table")[0].QuerySelectorAll("tbody tr").Length.ShouldBe(1);
        component.Find("section").TextContent.ShouldContain("Calls paid: 1");
        component.Find("section").TextContent.ShouldContain("Shortfall penalty: $3.95/kWh, paid by VPP");
        component.Find("section").TextContent.ShouldContain("Battery access fees: $3.00");
        component.Find("section").TextContent.ShouldContain("Batteries paid: 2");
        text.ShouldContain("$2,003.25");
    }

    [Fact]
    public void Footer_sums_every_entrys_total()
    {
        LedgerEntryDto[] entries =
        [
            new LedgerEntryDto(1, "capacity", 100, 60, 1.50m, 3.50m),
            new LedgerEntryDto(2, "capacity", 160, 60, 2.00m, 1.00m),
        ];

        IRenderedComponent<MoneyView> component = Render<MoneyView>(parameters => parameters
            .Add(p => p.Entries, entries));

        component.Find("tfoot").TextContent.ShouldContain("$8.00");
    }

    [Fact]
    public void Penalties_are_shown_separately_and_reduce_net_payment()
    {
        LedgerEntryDto[] entries =
        [
            new(1, "Capacity", 600, 300, 4m, 1m),
            new(1, "CapacityPenalty", 600, 300, -0.8m, -0.2m),
        ];
        IRenderedComponent<MoneyView> component = Render<MoneyView>(parameters => parameters.Add(p => p.Entries, entries));
        component.Find("tfoot").TextContent.ShouldContain("$4.00");
        component.Markup.ShouldContain("Penalties");
        component.Markup.ShouldContain("$1.00");
    }
}
