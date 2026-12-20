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

        component.Markup.ShouldContain("No settlement entries yet.");
        component.FindAll("table").Count.ShouldBe(0);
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
}
