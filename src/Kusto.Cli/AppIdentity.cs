namespace Kusto.Cli;

internal static class AppIdentity
{
    public const string ProductName = "Kusto CLI";
    public const string CommandName = "kusto";
    public const string DefaultRepository = "DamianEdwards/kusto-cli";
    public const string HomeEnvVar = "KUSTO_HOME";
    public const string DisableSelfUpdatesEnvVar = "KUSTO_DISABLE_SELF_UPDATES";
    public const string UpdateSourceEnvVar = "KUSTO_UPDATE_SOURCE";
    public const string UpdateRepositoryEnvVar = "KUSTO_UPDATE_REPOSITORY";
    public const string TelemetryOptOutEnvVar = "KUSTO_CLI_TELEMETRY_OPT_OUT";
    public const string DoNotTrackEnvVar = "DO_NOT_TRACK";
    public const string TelemetrySendIntervalEnvVar = "KUSTO_CLI_TELEMETRY_SEND_INTERVAL_MINUTES";
    public const string PrivacyPolicyUrl = "https://github.com/DamianEdwards/kusto-cli/blob/main/PRIVACY.md";

    public static string GetExecutableFileName()
        => OperatingSystem.IsWindows() ? $"{CommandName}.exe" : CommandName;

    public static bool IsWindowsExecutablePayloadFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWindowsDataPayloadFile(string path)
        => path.Equals("LICENSE", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);
}
