using Microsoft.Extensions.Options;
using OpenConnect.LiveUI;
using OpenConnect.LiveUI.Compiler;
using Xunit;

namespace OpenConnect.LiveUI.Compiler.Tests;

public sealed class RazorLiveUIManifestCompilerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openconnect-liveui-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Compile_DoesNotUseAriaLabelledbyIdsAsLabelsInStaticOrDynamicMarkup()
    {
        Write("Static.razor", """
            @page "/static"
            <span id="save-lbl">Save report</span><button aria-labelledby="save-lbl">Save report</button>
            <input aria-labelledby="name-lbl" />
            """);
        Write("Dynamic.razor", """
            @page "/dynamic"
            @if (true)
            {
                <span id="save-lbl">Save report</span><button aria-labelledby="save-lbl" @onclick="Save">Save report</button>
                <input aria-labelledby="name-lbl" @onchange="Changed" />
            }
            """);

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));

        Assert.True(result.Success);
        var routes = Assert.IsType<LiveUIManifest>(result.Manifest).Routes;
        foreach (var route in routes)
        {
            Assert.Contains(route.Targets, target => target.Kind == LiveUITargetKind.Button && target.Label == "Save report");
            Assert.DoesNotContain(route.Targets, target => target.Label is "save-lbl" or "name-lbl");
        }
        Assert.Equal(routes.Single(route => route.Path == "/static").Targets.Select(target => (target.Kind, target.Label)).ToArray(),
            routes.Single(route => route.Path == "/dynamic").Targets.Select(target => (target.Kind, target.Label)).ToArray());
    }

    [Fact]
    public void Compile_DiscoversRoutesAndUnannotatedExistingControls()
    {
        Write("Pages/Home.razor", """
            @page "/"
            <PageTitle>Task Management</PageTitle>
            <MudTabs>
                <MudTabPanel Text="All" />
                <MudTabPanel Text="Active" />
                <MudTabPanel Text="Completed" />
            </MudTabs>
            <MudTextField Placeholder="Search tasks..." />
            <MudList T="Task" Label="Todo tasks"><MudListItem>Report ready</MudListItem></MudList>
            <MudList T="Task"><MudListItem>Unlabelled Mud list</MudListItem></MudList>
            <ul aria-label="Native tasks"><li>Report ready</li></ul>
            <ol><li>Unlabelled native list</li></ol>
            <MudPaper data-oc-target="results" aria-label="Results"><MudButton>Save results</MudButton></MudPaper>
            <input type="password" aria-label="Secret" />
            """);

        var output = Path.Combine(_root, "obj", "liveui.json");
        var result = new RazorLiveUIManifestCompiler().Compile(_root, output);

        Assert.True(result.Success);
        var manifest = Assert.IsType<LiveUIManifest>(result.Manifest);
        var route = Assert.Single(manifest.Routes);
        Assert.Equal("/", route.Path);
        Assert.Equal("Task Management", route.Title);
        Assert.Contains(route.Targets, target => target.Kind == LiveUITargetKind.Tab && target.Label == "Completed" &&
                                                target.Capabilities.Contains(LiveUICapability.Filter) &&
                                                target.Capabilities.Contains(LiveUICapability.WaitForState));
        Assert.Contains(route.Targets, target => target.Kind == LiveUITargetKind.Input && target.Label == "Search tasks..." &&
                                                target.Capabilities.Contains(LiveUICapability.Filter));
        var mudList = Assert.Single(route.Targets, target => target.Kind == LiveUITargetKind.List && target.Label == "Todo tasks");
        Assert.Equal(".mud-list", mudList.Selector);
        Assert.Contains(LiveUICapability.WaitForState, mudList.Capabilities);
        var nativeList = Assert.Single(route.Targets, target => target.Kind == LiveUITargetKind.List && target.Label == "Native tasks");
        Assert.Null(nativeList.Selector);
        Assert.Contains(LiveUICapability.WaitForState, nativeList.Capabilities);
        Assert.DoesNotContain(route.Targets, target => target.Kind == LiveUITargetKind.List && target.Label == "Task list");
        var resultRegion = Assert.Single(route.Targets, target => target.Kind == LiveUITargetKind.Region && target.Label == "Results");
        Assert.False(resultRegion.RequiresConfirmation);
        Assert.Equal("[data-oc-target=\"results\"]", resultRegion.Selector);
        Assert.Contains(LiveUICapability.WaitForState, resultRegion.Capabilities);
        Assert.False(mudList.RequiresConfirmation);
        Assert.False(nativeList.RequiresConfirmation);
        var saveButton = Assert.Single(route.Targets, target => target.Kind == LiveUITargetKind.Button && target.Label == "Save results");
        Assert.Equal(resultRegion.Id, saveButton.ParentId);
        Assert.DoesNotContain(route.Targets, target => target.Label == "Secret");
        Assert.Empty(new LiveUIManifestValidator().Validate(manifest));
        Assert.True(File.Exists(output));
    }

    [Fact]
    public void Compile_UsesExplicitLabelsForNativeListsInStaticAndConditionalMarkup()
    {
        Write("Static.razor", """
            @page "/static"
            <ul aria-label="Static tasks"><li>One</li></ul>
            <ol><li>Unlabelled list</li></ol>
            """);
        Write("Conditional.razor", """
            @page "/conditional"
            @if (true)
            {
                <ul aria-label="Conditional tasks">
                    @foreach (var item in new[] { "One" })
                    {
                        <li>@item</li>
                    }
                </ul>
                <ol><li>Unlabelled list</li></ol>
            }
            """);

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));

        Assert.True(result.Success);
        var routes = Assert.IsType<LiveUIManifest>(result.Manifest).Routes;
        foreach (var (path, label) in new[] { ("/static", "Static tasks"), ("/conditional", "Conditional tasks") })
        {
            var targets = routes.Single(route => route.Path == path).Targets;
            var list = Assert.Single(targets, target => target.Kind == LiveUITargetKind.List);
            Assert.Equal(label, list.Label);
            Assert.Null(list.Selector);
            Assert.Contains(LiveUICapability.WaitForState, list.Capabilities);
            Assert.DoesNotContain(targets, target => target.Label == "Task list");
        }
    }

    [Fact]
    public void Compile_FollowsLocalComponentReferencesAndMarksMutationsForConfirmation()
    {
        Write("Pages/Home.razor", "@page \"/\"\n<TaskActions />");
        Write("Components/TaskActions.razor", "<MudButton OnClick=\"@SaveAsync\">Save</MudButton><MudIconButton aria-label=\"Delete task\" OnClick=\"@DeleteAsync\" />");

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"), "sample-build");
        var targets = Assert.Single(Assert.IsType<LiveUIManifest>(result.Manifest).Routes).Targets;
        Assert.Contains(targets, target => target.Label == "Save" && target.RequiresConfirmation);
        Assert.Contains(targets, target => target.Label == "Delete task" && target.RequiresConfirmation);
    }

    [Fact]
    public void Compile_RequiresConfirmationForInteractiveControlsWithoutLocalHandlers()
    {
        Write("Pages/Home.razor", """
            @page "/"
            <form><button type="submit">Submit report</button></form>
            <input type="checkbox" aria-label="Approve report" @onchange="Toggle" />
            <input aria-label="Report title" @oninput="Changed" />
            <select aria-label="Priority" @onchange="Changed"><option>High</option></select>
            <a href="/other">Other page</a>
            <pre><form><button type="submit">Code example</button></form></pre>
            """);

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));
        var targets = Assert.Single(Assert.IsType<LiveUIManifest>(result.Manifest).Routes).Targets;

        foreach (var label in new[] { "Submit report", "Approve report", "Report title", "Priority", "Other page" })
            Assert.True(Assert.Single(targets, target => target.Label == label).RequiresConfirmation, label);
        Assert.DoesNotContain(targets, target => target.Label == "Code example");
    }

    [Fact]
    public void Compile_UsesSameConfirmationPolicyForStaticAndConditionalControls()
    {
        Write("Static.razor", "@page \"/static\"\n<form><button type=\"submit\">Submit</button></form><input aria-label=\"Title\" />");
        Write("Conditional.razor", "@page \"/conditional\"\n@if (true) { <form><button type=\"submit\">Submit</button></form><input aria-label=\"Title\" /> }");
        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));
        var routes = Assert.IsType<LiveUIManifest>(result.Manifest).Routes;
        var staticTargets = routes.Single(route => route.Path == "/static").Targets;
        var conditionalTargets = routes.Single(route => route.Path == "/conditional").Targets;

        foreach (var label in new[] { "Submit", "Title" })
        {
            Assert.True(Assert.Single(staticTargets, target => target.Label == label).RequiresConfirmation);
            Assert.True(Assert.Single(conditionalTargets, target => target.Label == label).RequiresConfirmation);
        }
    }

    [Fact]
    public void Compile_DiscoversControlsNestedInsideStaticNonFormContainers()
    {
        Write("Pages/StaticContainers.razor", """
            @page "/static-containers"
            <header><a href="/home">Home</a></header>
            <nav><a href="/tasks">Tasks</a><a href="/reports">Reports</a></nav>
            <section>
                <div class="toolbar"><button>Export</button></div>
                <ul><li><button>Row action</button></li></ul>
                <p><a href="/help">Help</a></p>
            </section>
            <footer><button>Feedback</button></footer>
            """);

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));

        Assert.True(result.Success);
        var targets = Assert.Single(Assert.IsType<LiveUIManifest>(result.Manifest).Routes).Targets;
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Link && t.Label == "Home" && t.RequiresConfirmation);
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Region && t.Label == "Navigation" && !t.RequiresConfirmation);
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Link && t.Label == "Tasks" && t.RequiresConfirmation);
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Link && t.Label == "Reports" && t.RequiresConfirmation);
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Button && t.Label == "Export" && t.RequiresConfirmation);
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Button && t.Label == "Row action" && t.RequiresConfirmation);
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Link && t.Label == "Help" && t.RequiresConfirmation);
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Button && t.Label == "Feedback" && t.RequiresConfirmation);
    }

    [Fact]
    public void Compile_PairsNestedSameNameStaticContainersCorrectly()
    {
        Write("Pages/Nested.razor", """
            @page "/nested"
            <div class="outer"><div class="inner"></div><button>Export</button></div>
            <div title="a > b"><div><a href="/next">Next page</a></div><button>Apply</button></div>
            """);

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));

        Assert.True(result.Success);
        var targets = Assert.Single(Assert.IsType<LiveUIManifest>(result.Manifest).Routes).Targets;
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Button && t.Label == "Export" && t.RequiresConfirmation);
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Link && t.Label == "Next page" && t.RequiresConfirmation);
        Assert.Contains(targets, t => t.Kind == LiveUITargetKind.Button && t.Label == "Apply" && t.RequiresConfirmation);
    }

    [Fact]
    public void Compile_MatchesStaticAndDynamicTargetsForNestedContainers()
    {
        Write("Static.razor", """
            @page "/static"
            <nav><a href="/tasks">Tasks</a></nav>
            <div class="toolbar"><button>Export</button></div>
            <section><p><input aria-label="Filter" /></p></section>
            """);
        Write("Dynamic.razor", """
            @page "/dynamic"
            <nav>@("")<a href="/tasks">Tasks</a></nav>
            <div class="toolbar">@("")<button>Export</button></div>
            <section><p>@("")<input aria-label="Filter" /></p></section>
            """);

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));

        Assert.True(result.Success);
        var routes = Assert.IsType<LiveUIManifest>(result.Manifest).Routes;
        var staticSet = routes.Single(r => r.Path == "/static").Targets
            .Select(t => (t.Kind, t.Label, t.RequiresConfirmation))
            .OrderBy(t => t.Kind).ThenBy(t => t.Label, StringComparer.Ordinal).ToArray();
        var dynamicSet = routes.Single(r => r.Path == "/dynamic").Targets
            .Select(t => (t.Kind, t.Label, t.RequiresConfirmation))
            .OrderBy(t => t.Kind).ThenBy(t => t.Label, StringComparer.Ordinal).ToArray();

        Assert.Equal(dynamicSet, staticSet);
        Assert.Equal(4, staticSet.Length);
    }

    [Fact]
    public void Compile_ExcludesControlsInsidePreAndCodeInStaticAndDynamicMarkup()
    {
        Write("Static.razor", """
            @page "/static"
            <pre><pre>nested</pre><button>Hidden pre button</button></pre>
            <code><a href="/hidden">Hidden code link</a></code>
            <div><button>Visible button</button></div>
            """);
        Write("Dynamic.razor", """
            @page "/dynamic"
            @if (true)
            {
                <pre><button>Hidden pre button</button></pre>
                <code><a href="/hidden">Hidden code link</a></code>
                <div><button>Visible button</button></div>
            }
            """);

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));

        Assert.True(result.Success);
        foreach (var route in Assert.IsType<LiveUIManifest>(result.Manifest).Routes)
        {
            Assert.DoesNotContain(route.Targets, t => t.Label is "Hidden pre button" or "Hidden code link");
            Assert.Contains(route.Targets, t => t.Kind == LiveUITargetKind.Button && t.Label == "Visible button" && t.RequiresConfirmation);
        }
    }

    [Fact]
    public void Compile_RequiresConfirmationForEditFormSubmitAndBoundInputs()
    {
        Write("Pages/Account.razor", """
            @page "/account"
            <EditForm Model="model" OnValidSubmit="Save">
                <button type="submit">Delete account</button>
            </EditForm>
            <form><button type="submit">Pay</button></form>
            <input type="checkbox" aria-label="Approve" @onchange="Toggle" />
            <input aria-label="Notes" @bind="notes" />
            """);

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));

        Assert.True(result.Success);
        var targets = Assert.Single(Assert.IsType<LiveUIManifest>(result.Manifest).Routes).Targets;
        foreach (var label in new[] { "Delete account", "Pay", "Approve", "Notes" })
        {
            Assert.True(Assert.Single(targets, t => t.Label == label).RequiresConfirmation, label);
        }
    }

    [Fact]
    public async Task CompiledSubmitWithoutConfirmationProviderIsDeniedBeforeDispatch()
    {
        Write("Home.razor", "@page \"/\"\n<form><button type=\"submit\">Submit report</button></form>");
        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));
        var manifest = Assert.IsType<LiveUIManifest>(result.Manifest);
        var route = Assert.Single(manifest.Routes);
        var target = Assert.Single(route.Targets, target => target.Label == "Submit report");
        var runtime = new TestRuntime();
        var orchestrator = new LiveUIOrchestrator(new TestManifestProvider(manifest), new AllowAuthorizer(), runtime,
            Options.Create(new LiveUIOptions()), new LiveUIManifestValidator());
        var action = new LiveUIAction("submit-1", LiveUISchema.CurrentVersion, "session", manifest.ContentHash,
            route.Id, target.Id, LiveUIActionType.Click, new LiveUIActionParameters(), TimeSpan.FromSeconds(1));

        var receipt = await orchestrator.ExecuteAsync(action);

        Assert.Equal(LiveUIActionOutcome.Denied, receipt.Outcome);
        Assert.Equal("approval_required", receipt.Code);
        Assert.Equal(0, runtime.Calls);
    }

    private sealed class TestManifestProvider(LiveUIManifest manifest) : ILiveUIManifestProvider
    {
        public ValueTask<LiveUIManifest?> GetCurrentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<LiveUIManifest?>(manifest);
    }

    private sealed class AllowAuthorizer : ILiveUIActionAuthorizer
    {
        public ValueTask<LiveUIAuthorizationDecision> AuthorizeAsync(LiveUIExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new LiveUIAuthorizationDecision(true, "allowed"));
    }

    private sealed class TestRuntime : ILiveUIRuntime
    {
        public int Calls { get; private set; }
        public ValueTask<LiveUIRuntimeResult> ExecuteAsync(LiveUIExecutionContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(new LiveUIRuntimeResult(LiveUIActionOutcome.Completed, "unexpected", true));
        }
    }

    [Fact]
    public void Compile_ExcludesSensitiveInputsFromLabelsMetadataAndDynamicTypes()
    {
        Write("Pages/Home.razor", """
            @page "/"
            <MudTextField Label="API key" />
            <MudTextField Label="Account PIN" />
            <MudTextField Label="Password entry" InputType="InputType.Password" />
            <MudTextField Label="Shipping address" />
            <input name="api_token" aria-label="Account" />
            <input autocomplete="cc-number" aria-label="Card entry" />
            <input type="@dynamicType" aria-label="Dynamic input" />
            """);

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));
        var targets = Assert.Single(Assert.IsType<LiveUIManifest>(result.Manifest).Routes).Targets;

        Assert.DoesNotContain(targets, target => target.Label is "API key" or "Account PIN" or "Password entry" or "api_token" or "Card entry" or "Dynamic input");
        Assert.Contains(targets, target => target.Label == "Shipping address" && target.Kind == LiveUITargetKind.Input);
    }

    [Fact]
    public void Compile_IsDeterministicAndReportsAmbiguousRepeatedTargets()
    {
        Write("Home.razor", "@page \"/\"\n<button>Refresh</button><button>Refresh</button>");
        var compiler = new RazorLiveUIManifestCompiler();
        var firstPath = Path.Combine(_root, "first.json");
        var secondPath = Path.Combine(_root, "second.json");

        var first = compiler.Compile(_root, firstPath, "stable-build");
        var second = compiler.Compile(_root, secondPath, "stable-build");

        Assert.Equal(File.ReadAllText(firstPath), File.ReadAllText(secondPath));
        Assert.Equal(2, Assert.Single(Assert.IsType<LiveUIManifest>(first.Manifest).Routes).Targets.Count(target => target.Label == "Refresh"));
        Assert.Contains(first.Diagnostics, diagnostic => diagnostic.Code == "LUI1002" && diagnostic.Severity == LiveUICompilerDiagnosticSeverity.Warning);
    }

    [Fact]
    public void Compile_FailsWhenNoPageRouteExists()
    {
        Write("Components/Widget.razor", "<button>Save</button>");

        var result = new RazorLiveUIManifestCompiler().Compile(_root, Path.Combine(_root, "manifest.json"));

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "LUI1001");
        Assert.False(File.Exists(Path.Combine(_root, "manifest.json")));
    }

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
