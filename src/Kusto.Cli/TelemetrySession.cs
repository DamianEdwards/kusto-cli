using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

internal sealed class TelemetrySessionState
{
    public Guid Id { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset LastActivityAt { get; set; }
}

/// <summary>
/// The usage-telemetry session in <c>&lt;app home&gt;/telemetry/session</c>. A session is a random ID that
/// rotates after 30 minutes without a recorded command or 24 hours after it started. Concurrent writers
/// race benignly: the last writer wins.
/// </summary>
internal sealed class TelemetrySessionStore(string path, TimeProvider clock, ILogger logger)
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

    public string Path { get; } = path;

    /// <summary>Returns the current session ID, starting a new session when needed, and records activity now.</summary>
    public Guid Touch()
    {
        var now = clock.GetUtcNow();
        var state = TryRead();
        if (state is null
            || state.Id == Guid.Empty
            || state.StartedAt > now
            || state.LastActivityAt > now
            || now - state.LastActivityAt > IdleTimeout
            || now - state.StartedAt > MaxDuration)
        {
            state = new TelemetrySessionState { Id = Guid.NewGuid(), StartedAt = now };
        }

        state.LastActivityAt = now;
        TelemetryFiles.TryWriteAtomically(
            Path,
            JsonSerializer.Serialize(state, KustoJsonSerializerContext.Default.TelemetrySessionState),
            logger);
        return state.Id;
    }

    public void Delete() => TelemetryFiles.TryDelete(Path, logger);

    private TelemetrySessionState? TryRead()
    {
        if (!TelemetryFiles.TryReadAllText(Path, logger, out var text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(text, KustoJsonSerializerContext.Default.TelemetrySessionState);
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Could not read the telemetry session.");
            return null;
        }
    }
}
