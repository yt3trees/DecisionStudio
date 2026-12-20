using Decision.Core.Models;
using Decision.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Decision.Tests;

public class WindowsPipelineTaskTests
{
    [Theory]
    [InlineData("192.0.2.20", "http://localhost:5000", true)]
    [InlineData("127.0.0.1", "https://example.org", true)]
    [InlineData("127.0.0.1", "http://localhost:5000", false)]
    public void RejectsNonLocalOrCrossOriginRequestsBeforeAccessingScheduler(string ip, string origin, bool header)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost", 5000);
        context.Request.Headers.Origin = origin;
        if (header) context.Request.Headers["X-Decision-Studio"] = "schedule";
        var result = WindowsPipelineTasks.Handle(context.Request, new("ops/job", "delete", Confirmed: true),
            null!, NullLogger<WindowsPipelineTasks>.Instance);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Theory]
    [InlineData("live", true, 37)]
    [InlineData("mock", false, 10080)]
    public void NativeTaskDefinitionRoundTripsWithoutRegistration(string mode, bool scripts, int minutes)
    {
        var config = new PipelineScheduleConfig { Mode = mode, AllowAutoScripts = scripts, IntervalMinutes = minutes };
        var xml = WindowsPipelineTasks.BuildXml("ops/作業 & O'Brien", "test-owner", config,
            @"C:\my profiles", @"C:\pipelines", scripts ? @"C:\app\Decision.Cli.exe" : null, @"C:\project");
        if (OperatingSystem.IsWindows())
        {
            dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
            dynamic task = scheduler.NewTask(0);
            task.XmlText = xml;
            xml = task.XmlText;
        }
        Assert.Contains("--exact-key", xml);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", xml);
        Assert.Contains("<ExecutionTimeLimit>PT24H</ExecutionTimeLimit>", xml);
        Assert.Contains("pipeline-run", xml);
        Assert.Equal(!scripts, xml.Contains("run --project"));
        var next = DateTime.Today.AddDays(1);
        var status = WindowsPipelineTasks.Inspect(xml, "test-owner", next);
        Assert.Equal("registered", status.State);
        Assert.Equal(mode, status.Mode);
        Assert.Equal(scripts, status.Scripts);
        Assert.Equal(minutes, status.Minutes);
        Assert.Equal(next, status.NextRun);
        Assert.Equal("conflict", WindowsPipelineTasks.Inspect(xml, "another-owner", next).State);
    }

    [Fact]
    public void OnlyConfirmedOperationsOnExpectedRegistrationAreAllowed()
    {
        var absent = new TaskStatusInfo("absent");
        var registered = new TaskStatusInfo("registered", "v1");
        var create = new TaskRequest("ops/job", "create", Confirmed: true);
        Assert.True(WindowsPipelineTasks.CanChange(absent, create));
        Assert.False(WindowsPipelineTasks.CanChange(registered, create));
        Assert.False(WindowsPipelineTasks.CanChange(absent, create with { Confirmed = false }));
        foreach (var op in new[] { "update", "delete" })
        {
            var request = new TaskRequest("ops/job", op, "v1", Confirmed: true);
            Assert.True(WindowsPipelineTasks.CanChange(registered, request));
            Assert.False(WindowsPipelineTasks.CanChange(registered, request with { Confirmed = false }));
            Assert.False(WindowsPipelineTasks.CanChange(registered, request with { Revision = "old" }));
            Assert.False(WindowsPipelineTasks.CanChange(registered with { State = "conflict" }, request));
            Assert.False(WindowsPipelineTasks.CanChange(absent, request));
        }
    }

    [Fact]
    public void CollidingKeysGetDistinctTaskNamesOnlyWhenTheLegacyNameIsTaken()
    {
        var registered = new TaskStatusInfo("registered", "v1");
        var absent = new TaskStatusInfo("absent");
        var conflict = new TaskStatusInfo("conflict");
        Assert.Equal(WindowsPipelineTasks.TaskName("a/b-c"), WindowsPipelineTasks.TaskName("a-b/c"));
        Assert.NotEqual(WindowsPipelineTasks.AlternateTaskName("a/b-c"), WindowsPipelineTasks.AlternateTaskName("a-b/c"));

        var legacy = WindowsPipelineTasks.TaskName("a-b/c");
        var alternate = WindowsPipelineTasks.AlternateTaskName("a-b/c");
        // Free legacy name: keep it (no rename for existing users).
        Assert.Equal(legacy, WindowsPipelineTasks.ChooseName("a-b/c", n => absent));
        // Legacy name already ours: keep it.
        Assert.Equal(legacy, WindowsPipelineTasks.ChooseName("a-b/c", n => n == legacy ? registered : absent));
        // Legacy name belongs to another key: use the disambiguated name.
        Assert.Equal(alternate, WindowsPipelineTasks.ChooseName("a-b/c", n => n == legacy ? conflict : absent));
        // Later lookups find the disambiguated task even once the other key's task is gone.
        Assert.Equal(alternate, WindowsPipelineTasks.ChooseName("a-b/c", n => n == alternate ? registered : absent));
    }

    [Fact]
    public void InvalidIntervalIsReportedSeparatelyFromSaveFirst()
    {
        var saved = new PipelineScheduleConfig { Enabled = true, IntervalMinutes = 10081, Mode = "mock" };
        Assert.Equal("invalidInterval", WindowsPipelineTasks.CheckSchedule(saved, saved));
        saved.IntervalMinutes = 0;
        Assert.Equal("invalidInterval", WindowsPipelineTasks.CheckSchedule(saved, saved));
        saved.IntervalMinutes = 60;
        Assert.Null(WindowsPipelineTasks.CheckSchedule(saved, new PipelineScheduleConfig { Enabled = true, IntervalMinutes = 60, Mode = "mock" }));
        Assert.Equal("saveFirst", WindowsPipelineTasks.CheckSchedule(saved, new PipelineScheduleConfig { Enabled = true, IntervalMinutes = 30, Mode = "mock" }));
        Assert.Equal("saveFirst", WindowsPipelineTasks.CheckSchedule(saved, null));
    }
}
