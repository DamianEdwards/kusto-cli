using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace Kusto.Cli;

public static class LoggingFactoryBuilder
{
    /// <summary>
    /// Creates the logger factory for a command. <paramref name="configure"/> lets telemetry add its providers
    /// (OTLP logs, usage queue) without command code depending on them.
    /// </summary>
    public static ILoggerFactory Create(
        LogLevel? requestedLogLevel,
        string? logFilePath = null,
        TextWriter? stderrWriter = null,
        Action<ILoggingBuilder>? configure = null)
    {
        var effectiveLevel = requestedLogLevel ?? LogLevel.Information;
        var resolvedLogFilePath = logFilePath ?? GetDefaultLogFilePath();
        var resolvedStderr = stderrWriter ?? Console.Error;

        return LoggerFactory.Create(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(effectiveLevel);
            builder.AddProvider(new FileLoggerProvider(resolvedLogFilePath, effectiveLevel));
            builder.AddFilter<FileLoggerProvider>(HttpBodyLog.CategoryName, LogLevel.None);
            if (requestedLogLevel.HasValue)
            {
                if (stderrWriter is null)
                {
                    builder.AddConsole(options =>
                    {
                        options.FormatterName = KustoConsoleFormatter.FormatterName;
                        options.LogToStandardErrorThreshold = LogLevel.Trace;
                    });
                    builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ConsoleFormatter, KustoConsoleFormatter>());
                    builder.AddFilter<ConsoleLoggerProvider>(UsageEvents.CategoryName, LogLevel.None);
                    builder.AddFilter<ConsoleLoggerProvider>(HttpBodyLog.CategoryName, LogLevel.None);
                }
                else
                {
                    builder.AddProvider(new StderrLoggerProvider(effectiveLevel, resolvedStderr, useAnsi: false));
                    builder.AddFilter<StderrLoggerProvider>(UsageEvents.CategoryName, LogLevel.None);
                    builder.AddFilter<StderrLoggerProvider>(HttpBodyLog.CategoryName, LogLevel.None);
                }
            }

            configure?.Invoke(builder);
        });
    }

    public static string GetDefaultLogFilePath()
    {
        return Path.Combine(Path.GetTempPath(), "kusto", "kusto.log");
    }
}

public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly object _sync = new();
    private readonly string _logFilePath;
    private readonly LogLevel _minimumLevel;

    public FileLoggerProvider(string logFilePath, LogLevel minimumLevel)
    {
        var directory = Path.GetDirectoryName(logFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _logFilePath = logFilePath;
        _minimumLevel = minimumLevel;
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new TextLogger(categoryName, _minimumLevel, WriteLine);
    }

    public void Dispose()
    {
    }

    private void WriteLine(string line)
    {
        lock (_sync)
        {
            using var stream = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(line);
            writer.Flush();
        }
    }
}

public sealed class StderrLoggerProvider(LogLevel minimumLevel, TextWriter writer, bool useAnsi) : ILoggerProvider
{
    private readonly object _sync = new();
    private readonly LogLevel _minimumLevel = minimumLevel;
    private readonly TextWriter _writer = writer;
    private readonly bool _useAnsi = useAnsi;

    public ILogger CreateLogger(string categoryName)
    {
        return new TextLogger(categoryName, _minimumLevel, WriteLine);
    }

    public void Dispose()
    {
    }

    private void WriteLine(string line)
    {
        lock (_sync)
        {
            _writer.WriteLine(ConsoleStyle.ColorizeLog(line, _useAnsi));
            _writer.Flush();
        }
    }
}

internal sealed class TextLogger(string categoryName, LogLevel minimumLevel, Action<string> writeLine) : ILogger
{
    private readonly string _categoryName = categoryName;
    private readonly LogLevel _minimumLevel = minimumLevel;
    private readonly Action<string> _writeLine = writeLine;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return NullScope.Instance;
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return logLevel != LogLevel.None && logLevel >= _minimumLevel;
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var message = formatter(state, exception);
        var line = $"{DateTimeOffset.UtcNow:O} [{logLevel}] {_categoryName}: {message}";
        if (exception is not null)
        {
            line = $"{line}{Environment.NewLine}{exception}";
        }

        _writeLine(line);
    }

    private sealed class NullScope : IDisposable
    {
        public static NullScope Instance { get; } = new();
        public void Dispose()
        {
        }
    }
}
