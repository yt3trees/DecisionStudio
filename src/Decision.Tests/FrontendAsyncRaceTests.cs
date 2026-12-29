using System.Text.RegularExpressions;
using Xunit;

namespace Decision.Tests;

public sealed class FrontendAsyncRaceTests
{
    private static string WwwRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "src", "Decision.Web", "wwwroot");
                if (Directory.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static string Read(string file) => File.ReadAllText(Path.Combine(WwwRoot(), file));

    [Fact]
    public void Guard_SeparatesSaveGenerationFromPollingLoad()
    {
        var js = Read("guard.js");
        Assert.Contains("if (gd.saving > 0) return;", js);
        Assert.Contains("const saveSeq = ++gd.saveSeq;", js);
        Assert.Contains("if (saveSeq !== gd.saveSeq) return;", js);
        Assert.Contains("seq !== gd.seq || saveSeq !== gd.saveSeq || gd.saving > 0", js);
        Assert.Contains("!gd.busy && !gd.saving", js);
    }

    [Fact]
    public void App_ChecksSequenceCountersInNavigateApplyRouteSelectProfileAndLoadHistory()
    {
        var js = Read("app.js");

        var navMatch = Regex.Match(js, @"async function navigateTo\([^)]*\)\s*\{[\s\S]*?\n\}");
        Assert.True(navMatch.Success);
        Assert.Contains("const seq = ++state.navSeq;", navMatch.Value);
        Assert.Contains("seq !== state.navSeq", navMatch.Value);

        var routeMatch = Regex.Match(js, @"async function applyRoute\([^)]*\)\s*\{[\s\S]*?\n\}");
        Assert.True(routeMatch.Success);
        Assert.Contains("const seq = ++state.navSeq;", routeMatch.Value);
        Assert.Contains("seq !== state.navSeq", routeMatch.Value);

        var profileMatch = Regex.Match(js, @"async function selectProfile\([^)]*\)\s*\{[\s\S]*?\n\}");
        Assert.True(profileMatch.Success);
        Assert.Contains("const seq = ++state.profileSeq;", profileMatch.Value);
        Assert.Contains("if (seq !== state.profileSeq) return false;", profileMatch.Value);

        var historyMatch = Regex.Match(js, @"async function loadHistory\([^)]*\)\s*\{[\s\S]*?\n\}");
        Assert.True(historyMatch.Success);
        Assert.Contains("const seq = ++state.historySeq;", historyMatch.Value);
        Assert.Contains("if (seq !== state.historySeq) return;", historyMatch.Value);
    }

    [Fact]
    public void PipelineAndChat_CheckSequenceCountersAcrossAsyncLoads()
    {
        var pipeline = Read("pipeline.js");
        var loadRun = Regex.Match(pipeline, @"async function loadSavedPipelineRun\([^)]*\)\s*\{[\s\S]*?\n  \}");
        Assert.True(loadRun.Success);
        Assert.Contains("const seq = pState.runLoadSeq = (pState.runLoadSeq || 0) + 1;", loadRun.Value);
        Assert.True(Regex.Matches(loadRun.Value, @"seq !== pState\.runLoadSeq").Count >= 2);

        var chat = Read("chat.js");
        var openChat = Regex.Match(chat, @"async function openChatSession\([^)]*\)\s*\{[\s\S]*?\n\}");
        Assert.True(openChat.Success);
        Assert.Contains("const seq = ++chat.sessionSeq;", openChat.Value);
        Assert.True(Regex.Matches(openChat.Value, @"seq !== chat\.sessionSeq").Count >= 2);

        var showLog = Regex.Match(chat, @"async function showChatLog\([^)]*\)\s*\{[\s\S]*?\n\}");
        Assert.True(showLog.Success);
        Assert.Contains("const seq = ++chat.logSeq;", showLog.Value);
        Assert.Contains("chat.chatId !== chatId", showLog.Value);
    }

    [Fact]
    public void AskAndLearn_GuardPendingOperationsAndFlushFinalNdjsonLine()
    {
        var ask = Read("ask.js");
        var startFn = Regex.Match(ask, @"async function start\(\)\s*\{[\s\S]*?\n  \}");
        Assert.True(startFn.Success);
        Assert.Contains("S.starting", startFn.Value);
        Assert.Contains("buffered += decoder.decode(value, { stream: !done });", ask);
        Assert.Contains("buffered = done ? '' : lines.pop();", ask);

        var learn = Read("learn.js");
        var writeFn = Regex.Match(learn, @"async function write\(kind\)\s*\{[\s\S]*?\n  \}");
        Assert.True(writeFn.Success);
        Assert.Contains("if (S.busy || S.pending || !S.ai || !S.work) return;", writeFn.Value);
        Assert.Contains("mine.pending = true;", writeFn.Value);
        Assert.Contains("if (mine !== S || !S.work) return;", writeFn.Value);
        Assert.Contains("rest = end ? '' : lines.pop();", learn);

        var runFn = Regex.Match(learn, @"async function run\(\)\s*\{[\s\S]*?\n  \}");
        Assert.True(runFn.Success);
        Assert.Contains("if (S.busy || S.pending || !S.work) return;", runFn.Value);
        Assert.Contains("mine.pending = true;", runFn.Value);
    }
}
