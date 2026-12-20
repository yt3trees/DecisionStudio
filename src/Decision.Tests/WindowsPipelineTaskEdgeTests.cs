using Decision.Core.Models;
using Decision.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Decision.Tests;

/// <summary>Windows task naming, inspection and request validation without touching the real Task Scheduler.</summary>
public class WindowsPipelineTaskEdgeTests
{
    private static readonly TaskStatusInfo Absent = new("absent");
    private static readonly TaskStatusInfo Registered = new("registered", "v1");
    private static readonly TaskStatusInfo Conflict = new("conflict");

    [Fact]
    public void ThreeKeysSharingALegacyNameAllGetDistinctAlternates()
    {
        string[] keys = ["a/b-c", "a-b/c", "a-b-c"];
        Assert.Single(keys.Select(WindowsPipelineTasks.TaskName).Distinct());
        Assert.Equal(3, keys.Select(WindowsPipelineTasks.AlternateTaskName).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // The first key owns the legacy name; the other two each fall back to their own alternate.
        var legacy = WindowsPipelineTasks.TaskName("a/b-c");
        foreach (var key in keys.Skip(1))
        {
            Assert.Equal(WindowsPipelineTasks.AlternateTaskName(key),
                WindowsPipelineTasks.ChooseName(key, n => n == legacy ? Conflict : Absent));
        }
    }

    [Fact]
    public void AlternateNameDoesNotDependOnKeyCasing()
    {
        // Keys are case-insensitive, and so are Task Scheduler names.
        Assert.Equal(WindowsPipelineTasks.AlternateTaskName("Ops/Job").ToUpperInvariant(),
            WindowsPipelineTasks.AlternateTaskName("ops/job").ToUpperInvariant());
    }

    [Fact]
    public void BothNamesTakenByOthersIsNeverCreatableOrChangeable()
    {
        var name = WindowsPipelineTasks.ChooseName("a-b/c", _ => Conflict);
        Assert.Equal(WindowsPipelineTasks.AlternateTaskName("a-b/c"), name);
        foreach (var op in new[] { "create", "update", "delete" })
        {
            Assert.False(WindowsPipelineTasks.CanChange(Conflict, new TaskRequest("a-b/c", op, "v1", Confirmed: true)));
        }
    }

    [Fact]
    public void OwnLegacyTaskWinsOverAnOwnAlternate()
    {
        var legacy = WindowsPipelineTasks.TaskName("a-b/c");
        Assert.Equal(legacy, WindowsPipelineTasks.ChooseName("a-b/c", _ => Registered));
    }

    [Fact]
    public void LegacyNameIsLookedUpFirstAndAlternateOnlyWhenNeeded()
    {
        var looked = new List<string>();
        WindowsPipelineTasks.ChooseName("ops/job", n => { looked.Add(n); return n == WindowsPipelineTasks.TaskName("ops/job") ? Registered : Absent; });
        Assert.Equal([WindowsPipelineTasks.TaskName("ops/job")], looked);
    }

    [Fact]
    public void DisabledTaskReportsNoNextRun()
    {
        var config = new PipelineScheduleConfig { Mode = "mock", IntervalMinutes = 30 };
        var xml = WindowsPipelineTasks.BuildXml("ops/job", "owner", config, @"C:\p", @"C:\q", @"C:\app\Decision.Cli.exe", null);
        var disabled = xml.Replace("</Settings>", "<Enabled>false</Enabled></Settings>");
        var status = WindowsPipelineTasks.Inspect(disabled, "owner", DateTime.Today.AddDays(1));
        Assert.Equal("registered", status.State);
        Assert.False(status.Enabled);
        Assert.Null(status.NextRun);
        Assert.NotEqual(WindowsPipelineTasks.Inspect(xml, "owner", null).Revision, status.Revision);
    }

    [Fact]
    public void ArgumentsQuoteTrailingBackslashesAndDashKeys()
    {
        var config = new PipelineScheduleConfig { Mode = "live", IntervalMinutes = 60, AllowAutoScripts = false };
        var xml = WindowsPipelineTasks.BuildXml("-dash/job", "owner", config, @"C:\my profiles\", @"C:\pipes", @"C:\app\Decision.Cli.exe", null);
        var args = System.Xml.Linq.XElement.Parse(xml).Descendants().Single(e => e.Name.LocalName == "Arguments").Value;
        // A closing quote right after a backslash would be escaped by the Windows argument parser.
        Assert.Contains("--profiles \"C:\\my profiles\\\\\"", args);
        Assert.StartsWith("pipeline-run --profile \"-dash/job\"", args);
        Assert.DoesNotContain("--allow-scripts", args);
        Assert.Equal("live", WindowsPipelineTasks.Inspect(xml, "owner", null).Mode);
    }

    [Theory]
    [InlineData("status", "", true)]
    [InlineData("create", "ops/job", false)]
    [InlineData("update", "ops/job", false)]
    [InlineData("delete", "ops/job", false)]
    [InlineData("purge", "ops/job", true)]
    public void BadRequestsAreRejectedBeforeTheSchedulerIsTouched(string op, string key, bool confirmed)
    {
        if (!OperatingSystem.IsWindows()) return;
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost", 5000);
        context.Request.Headers.Origin = "http://localhost:5000";
        context.Request.Headers["X-Decision-Studio"] = "schedule";
        var result = WindowsPipelineTasks.Handle(context.Request, new TaskRequest(key, op, Confirmed: confirmed),
            null!, NullLogger<WindowsPipelineTasks>.Instance);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }
}
