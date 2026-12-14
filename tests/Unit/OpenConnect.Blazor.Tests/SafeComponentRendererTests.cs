using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Components.Blazor;
using OpenConnect.Components.Contracts;
using Xunit;

namespace OpenConnect.Blazor.Tests;

public sealed class SafeComponentRendererTests : OpenConnectBunitContext
{
    private const string UnavailableMessage = "This suggestion isn't available.";

    private readonly OpenConnectComponentRegistry _registry = new();

    public SafeComponentRendererTests()
    {
        Services.AddSingleton(_registry);

        _registry.Register(
            typeof(TestSafeWidget),
            new OpenConnectComponentDescriptor(
                Name: "safe-widget",
                Title: "Safe Widget",
                Description: "Widget with typed allow-listed parameters.",
                Parameters:
                [
                    new OpenConnectComponentParameterDescriptor("Title", OpenConnectComponentParameterKind.String, Required: true, MaxLength: 40),
                    new OpenConnectComponentParameterDescriptor("Count", OpenConnectComponentParameterKind.Integer),
                    new OpenConnectComponentParameterDescriptor("Score", OpenConnectComponentParameterKind.Number),
                    new OpenConnectComponentParameterDescriptor("Active", OpenConnectComponentParameterKind.Boolean),
                    new OpenConnectComponentParameterDescriptor("Href", OpenConnectComponentParameterKind.Url),
                    new OpenConnectComponentParameterDescriptor("Note", OpenConnectComponentParameterKind.String, AllowNull: true),
                ]));

        _registry.Register(
            typeof(ParameterlessWidget),
            new OpenConnectComponentDescriptor(
                Name: "no-params-widget",
                Title: "Parameterless Widget",
                Description: "Declares no model-controllable parameters."));

        _registry.Register(
            typeof(ThrowingWidget),
            new OpenConnectComponentDescriptor(
                Name: "throwing-widget",
                Title: "Throwing Widget",
                Description: "Throws during render to test ErrorBoundary containment."));
    }

    [Fact]
    public void Renders_valid_proposal_with_typed_and_allowlisted_parameters()
    {
        var proposal = new ComponentProposal(
            "safe-widget",
            """{"Title":"Quarterly Summary","Count":3,"Score":4.5,"Active":true,"Href":"https://example.test/report","Note":null}""");

        var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

        Assert.Empty(cut.FindAll(".oc-proposal-unavailable"));
        Assert.Equal("Quarterly Summary", cut.Find(".test-title").TextContent);
        Assert.Equal("3", cut.Find(".test-count").TextContent);
        Assert.Equal("4.5", cut.Find(".test-score").TextContent);
        Assert.Equal("True", cut.Find(".test-active").TextContent);
        Assert.Equal("https://example.test/report", cut.Find(".test-href").GetAttribute("href"));
    }

    [Fact]
    public void Renders_valid_relative_and_http_urls()
    {
        foreach (var href in new[] { "/docs/getting-started", "http://example.test/docs", "https://example.test/docs?a=1#top" })
        {
            var proposal = new ComponentProposal("safe-widget", $$"""{"Title":"Docs","Href":"{{href}}"}""");
            var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

            Assert.Empty(cut.FindAll(".oc-proposal-unavailable"));
            Assert.Equal(href, cut.Find(".test-href").GetAttribute("href"));
        }
    }

    [Fact]
    public void Rejects_unknown_or_undeclared_parameter_names_without_throwing()
    {
        var proposal = new ComponentProposal("safe-widget", """{"Title":"Ok","Unknown":"x"}""");

        var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

        Assert.Equal(UnavailableMessage, cut.Find(".oc-proposal-unavailable").TextContent);
        Assert.Empty(cut.FindAll(".test-title"));
    }

    [Fact]
    public void Rejects_parameters_for_component_with_no_declared_parameter_schema()
    {
        var proposal = new ComponentProposal("no-params-widget", """{"Secret":"injected"}""");

        var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

        Assert.Equal(UnavailableMessage, cut.Find(".oc-proposal-unavailable").TextContent);
    }

    [Fact]
    public void Allows_empty_parameters_for_component_with_no_declared_parameter_schema()
    {
        var proposal = new ComponentProposal("no-params-widget", null);

        var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

        Assert.Empty(cut.FindAll(".oc-proposal-unavailable"));
        Assert.Equal("parameterless-ok", cut.Find(".test-parameterless").TextContent);
    }

    [Theory]
    [InlineData("""{"Title":"Ok","Count":"not-an-int"}""")]
    [InlineData("""{"Title":"Ok","Count":3.14}""")]
    [InlineData("""{"Title":"Ok","Active":"true"}""")]
    [InlineData("""{"Title":123}""")]
    [InlineData("""{"Title":"Ok","Count":null}""")]
    [InlineData("""{"Title":null}""")]
    public void Rejects_wrong_type_or_disallowed_null_without_throwing(string parametersJson)
    {
        var proposal = new ComponentProposal("safe-widget", parametersJson);

        var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

        Assert.Equal(UnavailableMessage, cut.Find(".oc-proposal-unavailable").TextContent);
        Assert.Empty(cut.FindAll(".test-title"));
    }

    [Fact]
    public void Rejects_over_length_string_parameter_without_throwing()
    {
        var longTitle = new string('a', 41);
        var proposal = new ComponentProposal("safe-widget", $$"""{"Title":"{{longTitle}}"}""");

        var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

        Assert.Equal(UnavailableMessage, cut.Find(".oc-proposal-unavailable").TextContent);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JAVASCRIPT:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("data:text/plain;base64,SGVsbG8=")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("//evil.example/path")]
    public void Rejects_disallowed_url_schemes_without_throwing(string unsafeUrl)
    {
        var proposal = new ComponentProposal("safe-widget", $$"""{"Title":"Link","Href":"{{unsafeUrl}}"}""");

        var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

        Assert.Equal(UnavailableMessage, cut.Find(".oc-proposal-unavailable").TextContent);
        Assert.Empty(cut.FindAll(".test-href"));
    }

    [Fact]
    public void Rejects_missing_required_parameter_without_throwing()
    {
        var proposal = new ComponentProposal("safe-widget", """{"Count":2}""");

        var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

        Assert.Equal(UnavailableMessage, cut.Find(".oc-proposal-unavailable").TextContent);
    }

    [Fact]
    public void ErrorBoundary_contains_component_render_failure_and_shows_neutral_message()
    {
        var proposal = new ComponentProposal("throwing-widget", null);

        var cut = Render<SafeComponentRenderer>(p => p.Add(x => x.Proposal, proposal));

        Assert.Equal(UnavailableMessage, cut.Find(".oc-proposal-unavailable").TextContent);
    }

    private sealed class TestSafeWidget : ComponentBase
    {
        [Parameter] public string Title { get; set; } = string.Empty;
        [Parameter] public int Count { get; set; }
        [Parameter] public double Score { get; set; }
        [Parameter] public bool Active { get; set; }
        [Parameter] public string? Href { get; set; }
        [Parameter] public string? Note { get; set; }
        [Parameter] public string? Secret { get; set; }

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "div");
            builder.OpenElement(1, "span");
            builder.AddAttribute(2, "class", "test-title");
            builder.AddContent(3, Title);
            builder.CloseElement();
            builder.OpenElement(4, "span");
            builder.AddAttribute(5, "class", "test-count");
            builder.AddContent(6, Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.CloseElement();
            builder.OpenElement(7, "span");
            builder.AddAttribute(8, "class", "test-score");
            builder.AddContent(9, Score.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.CloseElement();
            builder.OpenElement(10, "span");
            builder.AddAttribute(11, "class", "test-active");
            builder.AddContent(12, Active.ToString());
            builder.CloseElement();
            if (!string.IsNullOrEmpty(Href))
            {
                builder.OpenElement(13, "a");
                builder.AddAttribute(14, "class", "test-href");
                builder.AddAttribute(15, "href", Href);
                builder.AddContent(16, "Open");
                builder.CloseElement();
            }

            builder.CloseElement();
        }
    }

    private sealed class ParameterlessWidget : ComponentBase
    {
        [Parameter] public string? Secret { get; set; }

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "span");
            builder.AddAttribute(1, "class", "test-parameterless");
            builder.AddContent(2, "parameterless-ok");
            builder.CloseElement();
        }
    }

    private sealed class ThrowingWidget : ComponentBase
    {
        protected override void OnParametersSet() => throw new InvalidOperationException("Simulated component failure");
    }
}
