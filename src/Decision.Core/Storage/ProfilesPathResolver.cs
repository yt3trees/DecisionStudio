namespace Decision.Core.Storage;

public static class ProfilesPathResolver
{
    public static string Resolve(string? explicitPath = null, UserSettingsStore? settingsStore = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        var envPath = Environment.GetEnvironmentVariable("DECISION_PROFILES_DIR");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return Path.GetFullPath(envPath);
        }

        var savedPath = (settingsStore ?? new UserSettingsStore()).GetProfilesDir();
        if (!string.IsNullOrWhiteSpace(savedPath))
        {
            return Path.GetFullPath(savedPath);
        }

        return ResolveDefault();
    }

    public static string ResolveDefault(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        var envPath = Environment.GetEnvironmentVariable("DECISION_PROFILES_DIR");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return Path.GetFullPath(envPath);
        }

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var current = new DirectoryInfo(start);
            for (var depth = 0; depth < 6 && current is not null; depth++)
            {
                var candidate = Path.Combine(current.FullName, "profiles");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                current = current.Parent;
            }
        }

        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "profiles"));
    }
}
