using Bunit;
using Dashboard.Components;
using Shouldly;
using Xunit;

namespace Dashboard.Tests;

[Trait("Category", "Unit")]
public sealed class SettingsViewTests : BunitContext
{
    [Fact]
    public async Task Settings_show_the_browsers_theme_and_pass_a_new_choice_to_it()
    {
        JSInterop.Setup<string?>("siteTheme.choice").SetResult("night");
        JSInterop.SetupVoid("siteTheme.choose", "day").SetVoidResult();
        IRenderedComponent<SettingsView> view = Render<SettingsView>();

        view.WaitForAssertion(() => view.Find("select").GetAttribute("value").ShouldBe("night"));
        view.FindAll("option").Select(option => option.TextContent).ShouldBe(["Automatic", "Night", "Day"]);
        await view.InvokeAsync(() => view.Find("select").Change("day"));

        view.Find(".theme-swatch").ClassList.ShouldContain("day");
        JSInterop.VerifyInvoke("siteTheme.choose").Arguments.ShouldBe(["day"]);
    }
}
