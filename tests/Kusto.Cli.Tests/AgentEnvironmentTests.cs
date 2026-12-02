namespace Kusto.Cli.Tests;

public sealed class AgentEnvironmentTests
{
    public static TheoryData<string, string?, string?> DetectionCases => new()
    {
        { "CLAUDECODE", "1", "claude" },
        { "CLAUDE_CODE_ENTRYPOINT", "cli", "claude" },
        { "CLAUDE_CODE_IS_COWORK", "1", "cowork" },
        { "CURSOR_TRACE_ID", "abc", "cursor" },
        { "GEMINI_CLI", "1", "gemini" },
        { "COPILOT_CLI", "1", "copilot-cli" },
        { "GH_COPILOT_WORKING_DIRECTORY", "C:\\src", "copilot-cli" },
        { "AI_AGENT", "github_copilot_app_agent", "copilot-app" },
        { "AI_AGENT", "github_copilot_vscode_agent", "copilot-vscode" },
        { "COPILOT_AGENT", "1", "copilot-vscode" },
        { "CODEX_SANDBOX", "seatbelt", "codex" },
        { "OR_APP_NAME", "Aider", "aider" },
        { "OR_APP_NAME", "OpenHands", "openhands" },
        { "OR_APP_NAME", "SomethingElse", null },
        { "OPENCODE", "1", "opencode" },
        { "OPENCODE", "0", null },
        { "OPENCODE_PID", "", "opencode" },
        { "CLINE_TASK_ID", "", null },
        { "WINDSURF_SESSION", "x", "windsurf" },
        { "AGENT_CLI", "1", "generic_agent" },
        { "AI_AGENT", "some_future_agent", "ai_agent" },
        { "AI_AGENT", "  ", null },
        { "PATH", "C:\\Windows", null },
    };

    [Theory]
    [MemberData(nameof(DetectionCases))]
    public void Detect_UsesKnownAgentVariables(string variable, string? value, string? expectedName)
    {
        var agent = AgentEnvironment.Detect(name => name == variable ? value : null);

        Assert.Equal(expectedName, agent?.Name);
    }

    [Fact]
    public void Detect_ReturnsNullForEmptyEnvironment()
    {
        Assert.Null(AgentEnvironment.Detect(_ => null));
    }

    [Fact]
    public void Detect_ReportsAllMatchedAgentsInRuleOrderWithoutDuplicates()
    {
        var environment = new Dictionary<string, string>
        {
            ["COPILOT_AGENT"] = "1",
            ["AI_AGENT"] = "github_copilot_vscode_agent",
            ["CLAUDECODE"] = "1",
        };

        var agent = AgentEnvironment.Detect(name => environment.GetValueOrDefault(name));

        Assert.Equal("claude, copilot-vscode", agent?.Name);
    }
}
