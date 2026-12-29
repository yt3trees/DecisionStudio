using System.Diagnostics;
using Xunit;

namespace Decision.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cli-tests").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string DotnetExe()
    {
        if (Environment.ProcessPath is { } proc && Path.GetFileNameWithoutExtension(proc).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return proc;
        }
        return "dotnet";
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(params string[] args)
    {
        var start = new ProcessStartInfo(DotnetExe())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Decision.Cli.dll"));
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(cts.Token);
        return (process.ExitCode, await stdout, await stderr);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("-0.1")]
    [InlineData("NaN")]
    public async Task Threshold_InvalidOrOutOfRange_ExitsWithCode2(string value)
    {
        var (exit, _, stderr) = await RunCliAsync("list", "--profiles", _dir, "--threshold", value);
        Assert.Equal(2, exit);
        Assert.Contains("--threshold", stderr);
    }

    [Fact]
    public async Task Threshold_MissingTrailingValue_ExitsWithCode2()
    {
        var (exit, _, stderr) = await RunCliAsync("list", "--profiles", _dir, "--threshold");
        Assert.Equal(2, exit);
        Assert.Contains("--threshold", stderr);
    }

    [Fact]
    public async Task Threshold_UsesInvariantCultureAndAcceptsValidRange()
    {
        var (exit, stdout, stderr) = await RunCliAsync("list", "--profiles", _dir, "--threshold", "0.75");
        Assert.True(exit == 0, stderr);
        Assert.DoesNotContain("--threshold", stderr);
        Assert.NotNull(stdout);
    }

    [Fact]
    public async Task HelpAndUnknownCommand_WorkPredictably()
    {
        var (helpExit, helpOut, _) = await RunCliAsync("--help");
        Assert.Equal(0, helpExit);
        Assert.Contains("Decision", helpOut);

        var (unknownExit, _, _) = await RunCliAsync("no-such-command-xyz", "--profiles", _dir);
        Assert.NotEqual(0, unknownExit);
    }

    [Fact]
    public async Task ListTestAndRun_WorkEndToEndInMockMode()
    {
        var store = new Decision.Core.Storage.DecisionProfileStore(_dir);
        var profile = new Decision.Core.Models.DecisionProfile
        {
            Id = "smoke",
            Name = "Smoke",
            PrimaryQuestion = "urgent",
            Threshold = 0.5,
            Questions = [new Decision.Core.Models.DecisionQuestionDef { Kind = "boolean", Name = "urgent", Instructions = "Is it urgent?" }],
            Routes =
            [
                new Decision.Core.Models.DecisionRouteDef
                {
                    Id = "high",
                    Label = "HIGH",
                    Condition = new Decision.Core.Models.DecisionRouteCondition { Question = "urgent", Operator = "gte", Value = 0.5 }
                },
                new Decision.Core.Models.DecisionRouteDef
                {
                    Id = "low",
                    Label = "LOW",
                    Condition = new Decision.Core.Models.DecisionRouteCondition { IsDefault = true }
                }
            ]
        };
        var suite = new Decision.Core.Models.DecisionTestSuite
        {
            ProfileId = "smoke",
            Cases =
            [
                new Decision.Core.Models.DecisionTestCase { Id = "t1", ContextText = "hello", ExpectedRoute = "low" }
            ]
        };
        store.SaveProfile("ops/smoke", profile, suite);

        var (listExit, listOut, listErr) = await RunCliAsync("list", "--profiles", _dir);
        Assert.True(listExit == 0, listErr);
        Assert.Contains("ops/smoke", listOut);

        var (testExit, testOut, testErr) = await RunCliAsync("test", "ops/smoke", "--profiles", _dir, "--mode", "mock");
        Assert.True(testExit == 0, testErr + testOut);

        var (runExit, runOut, runErr) = await RunCliAsync("run", "ops/smoke", "--profiles", _dir, "--mode", "mock", "--text", "hello");
        Assert.True(runExit == 0, runErr);
        Assert.Contains("\"route\"", runOut);
    }
}
