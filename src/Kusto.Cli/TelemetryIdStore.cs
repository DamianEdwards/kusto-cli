using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

internal enum TelemetryIdOrigin
{
    /// <summary>The ID existed before this process started, so the first-run notice was already shown.</summary>
    Existing,

    /// <summary>This process created the ID and is responsible for showing the first-run notice.</summary>
    Created,

    /// <summary>Another process created the ID concurrently; it shows the notice, and this process records nothing.</summary>
    CreatedByAnotherProcess
}

internal readonly record struct TelemetryId(Guid Value, TelemetryIdOrigin Origin);

/// <summary>
/// The random usage-telemetry tracking ID stored as plain text in <c>&lt;app home&gt;/telemetry-id</c>.
/// The file's existence also records that the first-run telemetry notice has been shown.
/// </summary>
internal sealed class TelemetryIdStore(string path, ILogger logger)
{
    public string Path { get; } = path;

    public Guid? TryRead() => Read(out var id) == ReadStatus.Valid ? id : null;

    /// <summary>
    /// Returns the existing ID, or atomically creates one. Returns null when the profile can't be read or written,
    /// which disables usage telemetry for this process.
    /// </summary>
    public TelemetryId? GetOrCreate()
    {
        switch (Read(out var existing))
        {
            case ReadStatus.Valid:
                return new TelemetryId(existing, TelemetryIdOrigin.Existing);
            case ReadStatus.Unreadable:
                return null;
            case ReadStatus.Corrupt:
                // A corrupt ID file is replaced; the notice was already shown when it was first created.
                var replacement = Guid.NewGuid();
                return TryWrite(replacement, overwrite: true)
                    ? new TelemetryId(replacement, TelemetryIdOrigin.Existing)
                    : null;
        }

        var created = Guid.NewGuid();
        if (TryWrite(created, overwrite: false))
        {
            return new TelemetryId(created, TelemetryIdOrigin.Created);
        }

        return Read(out var winner) == ReadStatus.Valid
            ? new TelemetryId(winner, TelemetryIdOrigin.CreatedByAnotherProcess)
            : null;
    }

    private ReadStatus Read(out Guid id)
    {
        id = Guid.Empty;
        if (!TelemetryFiles.TryReadAllText(Path, logger, out var text))
        {
            return text is null ? ReadStatus.Missing : ReadStatus.Unreadable;
        }

        return Guid.TryParse(text.Trim(), out id) && id != Guid.Empty ? ReadStatus.Valid : ReadStatus.Corrupt;
    }

    private enum ReadStatus
    {
        Missing,
        Valid,
        Corrupt,
        Unreadable
    }

    private bool TryWrite(Guid id, bool overwrite)
    {
        var temporaryPath = Path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(temporaryPath, id.ToString("D"));
            File.Move(temporaryPath, Path, overwrite);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not write the telemetry ID.");
            return false;
        }
        finally
        {
            TelemetryFiles.TryDelete(temporaryPath, logger);
        }
    }
}

internal static class TelemetryFiles
{
    private const int ReadAttempts = 5;

    /// <summary>
    /// Reads a small telemetry file, sharing it with concurrent writers and renames. Returns false with a null
    /// <paramref name="text"/> when the file doesn't exist, and false with an empty one when it can't be read.
    /// Briefly retries sharing violations, which happen while another process is moving a file into place.
    /// </summary>
    public static bool TryReadAllText(string path, ILogger logger, [NotNullWhen(true)] out string? text)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                text = null;
                return false;
            }
            catch (IOException) when (attempt < ReadAttempts)
            {
                Thread.Sleep(10 * attempt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not read telemetry file {Path}.", path);
                text = string.Empty;
                return false;
            }
        }
    }

    public static bool TryDelete(string path, ILogger logger)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not delete telemetry file {Path}.", path);
            return false;
        }
    }

    /// <summary>Writes <paramref name="contents"/> to a temporary file and moves it over <paramref name="path"/>.</summary>
    public static bool TryWriteAtomically(string path, string contents, ILogger logger)
    {
        var temporaryPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporaryPath, contents);
            File.Move(temporaryPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not write telemetry file {Path}.", path);
            return false;
        }
        finally
        {
            TryDelete(temporaryPath, logger);
        }
    }
}
