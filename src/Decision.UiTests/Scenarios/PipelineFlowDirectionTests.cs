using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Trial of the left-to-right pipeline flow: the switch, the layout, and that editing still works in it.</summary>
[Collection(UiCollection.Name)]
public sealed class PipelineFlowDirectionTests(BrowserFixture fixture)
{
    private static async Task<AppSession> OpenAsync(BrowserFixture fixture, string key)
    {
        var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{key}\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", key);
        await s.Page.Locator(".pipe-view-switch [data-view='canvas']").ClickAsync();
        // Routes appear once the profiles are loaded.
        await Expect(s.Page.Locator("#pipeCanvas .pc-col").Nth(1)).ToBeVisibleAsync();
        return s;
    }

    private static async Task<LocatorBoundingBoxResult> BoxAsync(ILocator l) => (await l.BoundingBoxAsync())!;

    [UiFact]
    public Task Switch_LaysRoutesOutDownwards_WithoutChangingThePipeline() =>
        AssertSwitchAsync("Sample/invoice-risk-batch");

    [UiFact]
    public Task Switch_LaysBranchesOutDownwards_WithoutChangingThePipeline() =>
        AssertSwitchAsync("Sample/multi-branch-triage-sample");

    private async Task AssertSwitchAsync(string key)
    {
        await using var s = await OpenAsync(fixture, key);
        var cols = s.Page.Locator("#pipeCanvas > .pc-fan-wrap > .pc-fan > .pc-col");
        var (a, b) = (await BoxAsync(cols.Nth(0)), await BoxAsync(cols.Nth(1)));
        Assert.True(b.X >= a.X + a.Width, "top-down is the default: routes sit side by side");

        await s.Page.Locator("#pipeFlowDir [data-flow-dir='lr']").ClickAsync();
        // Switching the direction chooses the diagram: even a flow too wide to fit
        // at 90% folded stays a diagram (scrolling), never the list.
        Assert.False(await s.EvalAsync<bool>("document.getElementById('pipeStudio').classList.contains('is-list')"));
        (a, b) = (await BoxAsync(cols.Nth(0)), await BoxAsync(cols.Nth(1)));
        Assert.True(b.Y >= a.Y + a.Height, "left-to-right: routes are stacked");
        var input = await BoxAsync(s.Page.Locator("#pipeCanvas [data-node='step:input']"));
        var decision = await BoxAsync(s.Page.Locator("#pipeCanvas [data-node='step:decision']"));
        Assert.True(decision.X > input.X + input.Width);
        Assert.True(a.X >= decision.X + decision.Width);
        Assert.False(await s.EvalAsync<bool>("window.chatPipelineBridge.getContext().dirty"));

        await s.Page.Locator("#pipeFlowDir [data-flow-dir='tb']").ClickAsync();
        (a, b) = (await BoxAsync(cols.Nth(0)), await BoxAsync(cols.Nth(1)));
        Assert.True(b.X >= a.X + a.Width);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task LeftToRight_LinkedProfile_KeepsTheLineClear_AndLabelsTheOuterAddButton()
    {
        await using var s = await OpenAsync(fixture, "Sample/pr-to-security-chain-sample");
        await s.Page.Locator("#pipeFlowDir [data-flow-dir='lr']").ClickAsync();
        var wrap = s.Page.Locator("#pipeCanvas .pc-act-wrap:has(> .pc-sub)").First;
        var node = await BoxAsync(wrap.Locator("> .pc-node"));
        var bar = await BoxAsync(wrap.Locator("> .pc-branch-bar"));
        var sub = await BoxAsync(wrap.Locator("> .pc-sub"));
        Assert.True(bar.Y >= node.Y + node.Height, "the buttons sit below the node");
        Assert.True(sub.X >= node.X + node.Width);
        Assert.InRange(node.Y + node.Height / 2 - (sub.Y + sub.Height / 2), -2, 2);

        var outer = await BoxAsync(s.Page.Locator("#pipeCanvas > .pc-fan-wrap > .pc-fan > .pc-col > .pc-col-foot .pc-add").First);
        var inner = await BoxAsync(wrap.Locator(".pc-sub .pc-add").First);
        Assert.True(outer.Width > inner.Width * 1.5, "the outer button shows its label");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task LeftToRight_IsRemembered_AndNodesCanBeSelectedAddedAndDragged()
    {
        await using var s = await OpenAsync(fixture, "Sample/invoice-risk-batch");
        await s.Page.Locator("#pipeFlowDir [data-flow-dir='lr']").ClickAsync();
        await s.Page.ReloadAsync();
        await Expect(s.Page.Locator("#pipeStudio")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("is-flow-lr"));
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.currentKey === 'Sample/invoice-risk-batch'");

        var first = s.Page.Locator("#pipeCanvas [data-node='action:0']");
        await first.ClickAsync();
        await Expect(first).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("is-selected"));

        // Drop the "hold" action on the "review" route.
        await first.DragToAsync(s.Page.Locator("#pipeCanvas [data-node='route:|review']"));
        Assert.Equal("review", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.postActions[0].routeId"));

        var before = await s.EvalAsync<int>("window.kitPipeline.state.pipeline.postActions.length");
        await s.Page.Locator("#pipeCanvas .pc-add").First.ClickAsync();
        await s.Page.Locator(".pipe-add-menu [data-type=script]").ClickAsync();
        Assert.Equal(before + 1, await s.EvalAsync<int>("window.kitPipeline.state.pipeline.postActions.length"));
        await s.AssertNoProblemsAsync();
    }
}
