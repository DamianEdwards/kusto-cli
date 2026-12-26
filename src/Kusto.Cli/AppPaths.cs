namespace Kusto.Cli;

internal static class AppPaths
{
    public static string GetAppHomeDirectory()
    {
        var configuredHome = Environment.GetEnvironmentVariable(AppIdentity.HomeEnvVar);
        if (!string.IsNullOrWhiteSpace(configuredHome))
        {
            return Path.GetFullPath(ExpandUserProfile(configuredHome));
        }

        var configuredConfig = Environment.GetEnvironmentVariable("KUSTO_CONFIG_PATH");
        if (!string.IsNullOrWhiteSpace(configuredConfig))
        {
            var configDirectory = Path.GetDirectoryName(Path.GetFullPath(ExpandUserProfile(configuredConfig)));
            if (!string.IsNullOrWhiteSpace(configDirectory))
            {
                return configDirectory;
            }
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".kusto");
    }

    public const string NotesPathEnvVar = "KUSTO_NOTES_PATH";

    public static string GetNotesPath()
    {
        var configuredPath = Environment.GetEnvironmentVariable(NotesPathEnvVar);
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return Path.GetFullPath(ExpandUserProfile(configuredPath));
        }

        return Path.Combine(GetAppHomeDirectory(), "notes.json");
    }

    public static string GetUpdateStatePath()
        => Path.Combine(GetAppHomeDirectory(), "update-state.json");

    public static string GetUpdateLockPath()
        => Path.Combine(GetAppHomeDirectory(), ".update-lock");

    public static string GetUpdateCheckPath()
        => Path.Combine(GetAppHomeDirectory(), "update-check");

    public static string GetUpdateResultPath()
        => Path.Combine(GetAppHomeDirectory(), "update-result.json");

    public static string GetHintStatePath()
        => Path.Combine(GetAppHomeDirectory(), "hint-state.json");

    public static string GetTelemetryIdPath()
        => Path.Combine(GetAppHomeDirectory(), "telemetry-id");

    public static string GetTelemetryDirectory()
        => Path.Combine(GetAppHomeDirectory(), "telemetry");

    private static string ExpandUserProfile(string path)
    {
        if (!path.StartsWith('~'))
        {
            return path;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            path[1..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }
}
