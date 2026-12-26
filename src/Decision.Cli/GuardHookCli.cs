using System.Text;
using Decision.Core.Guard;
using Decision.Core.Storage;

/// <summary>"Decision.Cli guard-hook": the PreToolUse hook Claude Code runs. It never returns.</summary>
internal static class GuardHookCli
{
    public static async Task RunAsync(string[] args)
    {
        // Libraries may write to the console; only the answer may reach stdout.
        Console.SetOut(Console.Error);
        string? output;
        try
        {
            var at = Array.IndexOf(args, "--settings");
            using var input = Console.OpenStandardInput();
            output = await GuardHook.RunAsync(input, new GuardHookOptions
            {
                SettingsPath = UserSettingsStore.ResolveFilePath(at >= 0 && at + 1 < args.Length ? args[at + 1] : null),
                ProjectDir = Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR")
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"guard-hook: {ex.Message}");
            output = GuardHook.Output(GuardService.Failed("ja"));
        }

        if (output is not null)
        {
            using var stdout = Console.OpenStandardOutput();
            stdout.Write(Encoding.UTF8.GetBytes(output + "\n"));
            stdout.Flush();
        }

        // A model runtime may still be running; the answer must not wait for it.
        Environment.Exit(0);
    }
}
