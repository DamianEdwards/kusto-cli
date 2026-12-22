using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>
/// The usage-telemetry files in the user's Kusto profile: the tracking ID (<c>telemetry-id</c>) and, under
/// <c>telemetry/</c>, the event queue, send throttle and lock, session, and account classification.
/// </summary>
internal sealed class TelemetryStorage
{
    public TelemetryStorage(string idPath, string telemetryDirectory, TimeProvider clock, ILogger logger)
    {
        Clock = clock;
        Logger = logger;
        Ids = new TelemetryIdStore(idPath, logger);
        Queue = new TelemetryQueue(telemetryDirectory, clock, logger);
        Session = new TelemetrySessionStore(Path.Combine(telemetryDirectory, "session"), clock, logger);
        Classifier = new TelemetryAccountClassifier(Path.Combine(telemetryDirectory, "classification"), clock, logger);
    }

    public TimeProvider Clock { get; }

    public ILogger Logger { get; }

    public TelemetryIdStore Ids { get; }

    public TelemetryQueue Queue { get; }

    public TelemetrySessionStore Session { get; }

    public TelemetryAccountClassifier Classifier { get; }

    public static TelemetryStorage CreateDefault(ILogger logger)
        => new(AppPaths.GetTelemetryIdPath(), AppPaths.GetTelemetryDirectory(), TimeProvider.System, logger);

    /// <summary>Deletes queued events, the session, and the account classification (the ID is kept).</summary>
    public void PurgeTrackedData()
    {
        Queue.Purge();
        Session.Delete();
        TelemetryFiles.TryDelete(Classifier.Path, Logger);
    }
}
