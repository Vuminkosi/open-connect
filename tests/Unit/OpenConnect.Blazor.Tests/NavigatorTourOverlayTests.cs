using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Navigator.Blazor;
using Xunit;

namespace OpenConnect.Blazor.Tests;

public sealed class NavigatorTourOverlayTests : OpenConnectBunitContext
{
    [Fact]
    public void Overlay_buttons_have_accessible_names_containing_visible_text()
    {
        var tour = new NavigatorTourService();
        tour.Register("step-1", "/", "Welcome");
        tour.Register("step-2", "/", "Wrap up");
        Assert.True(tour.StartTour(
        [
            new NavigatorTourStep("Welcome", "First step body.", "step-1"),
            new NavigatorTourStep("Wrap up", "Second step body.", "step-2"),
        ], "/"));
        Services.AddSingleton(tour);

        var cut = Render<NavigatorTourOverlay>();

        AssertAllButtonNamesContainVisibleText(cut);
        Assert.Equal("Guided tour: Welcome", cut.Find("section[role='dialog']").GetAttribute("aria-label"));

        // Pause state -> button visible text changes to "Resume".
        tour.Pause();
        cut.WaitForAssertion(() => AssertAllButtonNamesContainVisibleText(cut));

        // Final step -> button visible text changes to "Finish".
        tour.Resume();
        tour.Next();
        cut.WaitForAssertion(() =>
        {
            AssertAllButtonNamesContainVisibleText(cut);
            Assert.Equal("Guided tour: Wrap up", cut.Find("section[role='dialog']").GetAttribute("aria-label"));
        });
    }

    [Fact]
    public void Overlay_dialog_label_has_no_trailing_colon_when_no_step_is_active()
    {
        Services.AddSingleton(new NavigatorTourService());

        var cut = Render<NavigatorTourOverlay>();

        var dialogLabel = cut.Find("section[role='dialog']").GetAttribute("aria-label");
        Assert.Equal("Guided tour", dialogLabel);
        Assert.False(dialogLabel!.EndsWith(":", StringComparison.Ordinal));
    }

    private static void AssertAllButtonNamesContainVisibleText(IRenderedComponent<NavigatorTourOverlay> cut)
    {
        var buttons = cut.FindAll("button");
        Assert.Equal(4, buttons.Count);
        foreach (var button in buttons)
        {
            var visibleText = button.TextContent.Trim();
            var ariaLabel = button.GetAttribute("aria-label");
            var accessibleName = string.IsNullOrWhiteSpace(ariaLabel) ? visibleText : ariaLabel.Trim();
            Assert.False(string.IsNullOrWhiteSpace(visibleText));
            Assert.Contains(visibleText, accessibleName, StringComparison.OrdinalIgnoreCase);
        }
    }
}
