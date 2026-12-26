using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

// What the detached Windows installer recorded about the install it was started for. Nothing waits for the installer,
// so the next command reports a failure from this file.
internal sealed class DetachedInstallResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string? Version { get; set; }
    public string? CacheResetError { get; set; }
}

internal sealed class DetachedInstallResultStore(string path, ILogger logger)
{
    public DetachedInstallResultStore(ILogger logger)
        : this(AppPaths.GetUpdateResultPath(), logger)
    {
    }

    // A result describes only the install it was written for, so scheduling another install discards it.
    public static void Discard(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The installer overwrites the file when it finishes.
        }
    }

    // Returns the recorded result and removes it so it is reported once.
    public DetachedInstallResult? Consume()
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            DetachedInstallResult? result = null;
            try
            {
                result = JsonSerializer.Deserialize(
                    File.ReadAllText(path),
                    KustoJsonSerializerContext.Default.DetachedInstallResult);
            }
            catch (JsonException ex)
            {
                logger.LogDebug(ex, "Ignoring unreadable update result {Path}", path);
            }

            File.Delete(path);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not read update result {Path}", path);
            return null;
        }
    }
}
