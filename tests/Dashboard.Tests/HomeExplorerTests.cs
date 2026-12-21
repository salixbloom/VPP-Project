using Bunit;
using Dashboard.Components;
using Dashboard.Services;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class HomeExplorerTests : BunitContext
{
    [Fact]
    public async Task Selected_home_is_visible_on_its_page_and_rows_emit_home_ids()
    {
        HomeMapRowDto[] homes = [.. Enumerable.Range(1, 60)
            .Select(id => new HomeMapRowDto((uint)id, 7, 2, false, false, false, false))];
        uint selected = 0;
        IRenderedComponent<HomeExplorer> component = Render<HomeExplorer>(parameters => parameters
            .Add(p => p.CircuitId, 7u)
            .Add(p => p.Homes, new HomeMapResponseDto(42, homes))
            .Add(p => p.SelectedHome, 55u)
            .Add(p => p.OnHomeSelected, id => selected = id));

        component.Find("tr.selected-home").GetAttribute("data-home-id").ShouldBe("55");
        await component.Find("tr[data-home-id='56'] button").ClickAsync(new());
        selected.ShouldBe(56u);
    }
}
