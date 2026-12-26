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
        JSInterop.Setup<string?>("siteTheme.choice").SetResult("auto");
        JSInterop.SetupVoid("siteTheme.choose", "day").SetVoidResult();
        IRenderedComponent<SettingsView> view = Render<SettingsView>();

        view.WaitForAssertion(() => view.Find("[aria-pressed=true]").TextContent.ShouldBe("Match this computer"));
        await view.InvokeAsync(() => view.FindAll("button").Single(button => button.TextContent == "Day").Click());

        view.FindAll("[aria-pressed=true]").Single().TextContent.ShouldBe("Day");
        JSInterop.VerifyInvoke("siteTheme.choose").Arguments.ShouldBe(["day"]);
    }
}
