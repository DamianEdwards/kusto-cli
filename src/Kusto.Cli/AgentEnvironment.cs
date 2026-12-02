namespace Kusto.Cli;

/// <summary>
/// An AI coding agent detected from the process environment. <see cref="Name"/> is the
/// comma-separated list of matched agent identifiers (for example <c>claude</c> or
/// <c>copilot-cli, copilot-app</c>).
/// </summary>
public sealed record DetectedAgent(string Name);

/// <summary>
/// Detects whether the CLI is being run by an AI coding agent, using environment variables
/// set by known agents.
/// </summary>
/// <remarks>
/// The rules and their order match the Aspire CLI's <c>CodingAgentDetector</c>
/// (https://github.com/microsoft/aspire/blob/main/src/Aspire.Cli/Telemetry/CodingAgentDetector.cs),
/// which is kept in sync with the .NET SDK's <c>LLMEnvironmentDetectorForTelemetry</c>
/// (https://github.com/dotnet/sdk/blob/main/src/Cli/dotnet/Telemetry/LLMEnvironmentDetectorForTelemetry.cs).
/// Aspire's list is a superset of the SDK's (it adds the <c>OPENCODE_AI</c>, <c>OPENCODE=1</c> and
/// <c>OPENCODE_PID</c> OpenCode markers). Keep this list in sync with those sources.
/// In addition, any other non-empty <c>AI_AGENT</c> value is treated as a generic agent marker.
/// </remarks>
public static class AgentEnvironment
{
    private static readonly DetectionRule[] s_detectionRules =
    [
        new("cowork", ["CLAUDE_CODE_IS_COWORK"]),
        new("claude", ["CLAUDECODE", "CLAUDE_CODE", "CLAUDE_CODE_ENTRYPOINT"]),
        new("cursor", ["CURSOR_EDITOR", "CURSOR_AI", "CURSOR_TRACE_ID", "CURSOR_AGENT"]),
        new("gemini", ["GEMINI_CLI"]),
        new("copilot-cli", ["COPILOT_CLI", "GITHUB_COPILOT_CLI_MODE", "GH_COPILOT_WORKING_DIRECTORY", "COPILOT_MODEL", "COPILOT_ALLOW_ALL", "COPILOT_GITHUB_TOKEN"]),
        new("copilot-app", ["AI_AGENT"], "github_copilot_app_agent"),
        new("copilot-vscode", ["AI_AGENT"], "github_copilot_vscode_agent"),
        new("copilot-vscode", ["COPILOT_AGENT"]),
        new("codex", ["CODEX_CLI", "CODEX_SANDBOX", "CODEX_CI", "CODEX_THREAD_ID"]),
        new("aider", ["OR_APP_NAME"], "Aider"),
        new("plandex", ["OR_APP_NAME"], "plandex"),
        new("amp", ["AMP_HOME"]),
        new("qwen", ["QWEN_CODE"]),
        new("droid", ["DROID_CLI"]),
        new("opencode", ["OPENCODE_AI"]),
        new("opencode", ["OPENCODE"], "1"),
        new("opencode", ["OPENCODE_PID"], allowEmptyValue: true),
        new("zed", ["ZED_ENVIRONMENT", "ZED_TERM"]),
        new("kimi", ["KIMI_CLI"]),
        new("openhands", ["OR_APP_NAME"], "OpenHands"),
        new("goose", ["GOOSE_TERMINAL", "GOOSE_PROVIDER"]),
        new("cline", ["CLINE_TASK_ID"]),
        new("roo", ["ROO_CODE_TASK_ID"]),
        new("windsurf", ["WINDSURF_SESSION"]),
        new("replit", ["REPL_ID"]),
        new("augment", ["AUGMENT_AGENT"]),
        new("antigravity", ["ANTIGRAVITY_AGENT"]),
        new("generic_agent", ["AGENT_CLI"])
    ];

    internal const string GenericAiAgentVariable = "AI_AGENT";
    internal const string GenericAiAgentName = "ai_agent";

    public static DetectedAgent? Detect() => Detect(Environment.GetEnvironmentVariable);

    public static DetectedAgent? Detect(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var names = new List<string>();
        foreach (var rule in s_detectionRules)
        {
            if (rule.IsMatch(getEnvironmentVariable) && !names.Contains(rule.AgentName, StringComparer.Ordinal))
            {
                names.Add(rule.AgentName);
            }
        }

        if (names.Count == 0 && !string.IsNullOrWhiteSpace(getEnvironmentVariable(GenericAiAgentVariable)))
        {
            names.Add(GenericAiAgentName);
        }

        return names.Count > 0 ? new DetectedAgent(string.Join(", ", names)) : null;
    }

    private sealed class DetectionRule(string agentName, string[] variableNames, string? expectedValue = null, bool allowEmptyValue = false)
    {
        public string AgentName { get; } = agentName;

        public bool IsMatch(Func<string, string?> getEnvironmentVariable)
        {
            foreach (var variableName in variableNames)
            {
                var value = getEnvironmentVariable(variableName);
                if (expectedValue is null)
                {
                    if (value is not null && (allowEmptyValue || value.Length > 0))
                    {
                        return true;
                    }
                }
                else if (string.Equals(value, expectedValue, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
