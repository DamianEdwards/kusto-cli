using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

public static class CliRunner
{
    private static readonly OutputFormat[] DefaultSupportedFormats =
    [
        OutputFormat.Human,
        OutputFormat.Json,
        OutputFormat.Markdown
    ];

    private static readonly OutputFormat[] RecognizedFormats =
    [
        OutputFormat.Human,
        OutputFormat.Json,
        OutputFormat.Markdown,
        OutputFormat.Csv
    ];

    public static Task<int> RunAsync(
        string formatToken,
        string? logLevelToken,
        Func<CliRuntime, CancellationToken, Task<CliOutput>> commandAction,
        CancellationToken cancellationToken)
        => RunAsync(formatToken, logLevelToken, commandAction, cancellationToken, DefaultSupportedFormats);

    public static Task<int> RunAsync(
        string formatToken,
        string? logLevelToken,
        Func<CliRuntime, CancellationToken, Task<CliOutput>> commandAction,
        CancellationToken cancellationToken,
        params OutputFormat[] supportedFormats)
        => RunAsync(formatToken, logLevelToken, commandAction, static logLevel => CreateRuntime(logLevel), cancellationToken, supportedFormats);

    internal static Task<int> RunAsync(
        string formatToken,
        string? logLevelToken,
        Func<CliRuntime, CancellationToken, Task<CliOutput>> commandAction,
        Func<LogLevel?, CliRuntime> runtimeFactory,
        CancellationToken cancellationToken,
        params OutputFormat[] supportedFormats)
        => RunCoreAsync(formatToken, logLevelToken, commandAction, runtimeFactory, cancellationToken, supportedFormats, checkForUpdates: true);

    internal static Task<int> RunOfflineAsync(
        string formatToken,
        string? logLevelToken,
        Func<CliRuntime, CancellationToken, Task<CliOutput>> commandAction,
        CancellationToken cancellationToken)
        => RunCoreAsync(formatToken, logLevelToken, commandAction, static logLevel => CreateRuntime(logLevel),
            cancellationToken, DefaultSupportedFormats, checkForUpdates: false);

    private static async Task<int> RunCoreAsync(
        string formatToken,
        string? logLevelToken,
        Func<CliRuntime, CancellationToken, Task<CliOutput>> commandAction,
        Func<LogLevel?, CliRuntime> runtimeFactory,
        CancellationToken cancellationToken,
        OutputFormat[] supportedFormats,
        bool checkForUpdates)
    {
        OutputFormat format;
        LogLevel? logLevel;
        supportedFormats = supportedFormats is { Length: > 0 }
            ? supportedFormats
            : DefaultSupportedFormats;

        try
        {
            format = ParseOutputFormatToken(formatToken);
            logLevel = ParseLogLevelToken(logLevelToken);
            EnsureSupportedOutputFormat(formatToken, format, supportedFormats);
        }
        catch (Exception ex)
        {
            ConsoleOutput.WriteError(ErrorMapper.Map(ex));
            return 1;
        }

        var telemetry = CliTelemetry.Current;
        telemetry.BeginTrackedCommand();
        var runtime = runtimeFactory(logLevel);
        var updateChecker = checkForUpdates ? BackgroundUpdateChecker.Create(runtime.Logger) : null;
        var outcome = CommandOutcomes.Success;

        try
        {
            updateChecker?.TryStart();
            var output = await commandAction(runtime, cancellationToken);
            runtime.Hints.RecordNotesSeen(output.NoteScopesSeen);
            var renderedOutput = runtime.OutputFormatter.Format(output, format);
            if (!string.IsNullOrWhiteSpace(renderedOutput))
            {
                Console.Out.WriteLine(renderedOutput);
            }

            await EmitHintsAsync(runtime, cancellationToken);
            return 0;
        }
        catch (Exception ex)
        {
            outcome = ErrorMapper.Categorize(ex, cancellationToken.IsCancellationRequested);
            runtime.Logger.LogError(ex, "Command execution failed.");
            ConsoleOutput.WriteError(ErrorMapper.Map(ex));
            return 1;
        }
        finally
        {
            telemetry.CommandCompleted(runtime.LoggerFactory, outcome);
            var notice = updateChecker?.GetNotice();
            runtime.Dispose();
            if (notice is not null)
            {
                Console.Error.WriteLine(ConsoleStyle.ColorizeWarning(
                    notice, ConsoleRendering.ShouldUseAnsiForStandardError()));
            }
        }
    }

    private static async Task EmitHintsAsync(CliRuntime runtime, CancellationToken cancellationToken)
    {
        if (runtime.HintEmitter is null)
        {
            return;
        }

        try
        {
            NoteHints.AddContextHintIfApplicable(runtime.Hints);
            await runtime.HintEmitter.EmitAsync(
                runtime.Hints,
                runtime.ConfigStore,
                Console.Error,
                ConsoleRendering.ShouldUseAnsiForStandardError(),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Hints are advisory; never fail a successful command because of them.
            runtime.Logger.LogDebug(ex, "Could not emit hints.");
        }
    }

    public static OutputFormat ParseOutputFormatToken(string formatToken)
    {
        return formatToken.ToLowerInvariant() switch
        {
            "human" => OutputFormat.Human,
            "json" => OutputFormat.Json,
            "markdown" => OutputFormat.Markdown,
            "md" => OutputFormat.Markdown,
            "csv" => OutputFormat.Csv,
            _ => throw new UserFacingException(
                $"'{formatToken}' is not a valid output format. Use one of: {DescribeOutputFormats(RecognizedFormats)}.")
        };
    }

    public static LogLevel? ParseLogLevelToken(string? logLevelToken)
    {
        if (string.IsNullOrWhiteSpace(logLevelToken))
        {
            return null;
        }

        if (Enum.TryParse<LogLevel>(logLevelToken, true, out var parsed))
        {
            return parsed;
        }

        throw new UserFacingException(
            $"'{logLevelToken}' is not a valid log level. Use Trace, Debug, Information, Warning, Error, Critical, or None.");
    }

    public static CliRuntime CreateRuntime(LogLevel? requestedLogLevel, string? configPath = null, TextWriter? stderrWriter = null, string? logFilePath = null)
        => CreateRuntime(requestedLogLevel, configPath, stderrWriter, logFilePath, hints: null, hintEmitterFactory: null);

    internal static CliRuntime CreateRuntime(
        LogLevel? requestedLogLevel,
        string? configPath,
        TextWriter? stderrWriter,
        string? logFilePath,
        HintCollector? hints,
        Func<ILogger, HintEmitter>? hintEmitterFactory)
    {
        var telemetry = CliTelemetry.Current;
        var loggerFactory = LoggingFactoryBuilder.Create(requestedLogLevel, logFilePath, stderrWriter, telemetry.ConfigureLogging);
        telemetry.UseLogger(loggerFactory);
        var logger = loggerFactory.CreateLogger("kusto");
        var configStore = new FileConfigStore(configPath);
        var connectionResolver = new KustoConnectionResolver();

        var configDirectory = FileConfigStore.ResolveConfigDirectory(configPath);
        var tokenCacheName = WamTokenCacheName.Resolve(configDirectory);
        var authDirectory = Path.Combine(configDirectory, "auth");

        var platform = SystemPlatform.Instance;
        var windowHandleProvider = new SystemWindowHandleProvider();
        var brokerCredentialFactory = new WamBrokerCredentialFactory();
        var authenticationRecordStore = new AuthenticationRecordStore(
            authDirectory,
            loggerFactory.CreateLogger<AuthenticationRecordStore>());

        // Metadata is read from the cluster's unauthenticated endpoint over a dedicated
        // client that never follows redirects, so a request can never be steered off-origin.
        var metadataHttpClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        var metadataProvider = new KustoAuthMetadataProvider(
            metadataHttpClient,
            loggerFactory.CreateLogger<KustoAuthMetadataProvider>());

        var defaultTokenProvider = new AzureTokenProvider();
        var wamTokenProvider = new WamTokenProvider(
            platform,
            metadataProvider,
            authenticationRecordStore,
            brokerCredentialFactory,
            windowHandleProvider,
            tokenCacheName,
            loggerFactory.CreateLogger<WamTokenProvider>());

        var loginTokenCacheName = $"{tokenCacheName}-logins";
        var loginCredentialFactory = new LoginCredentialFactory();
        var loginRecordStore = new AuthenticationRecordStore(
            Path.Combine(authDirectory, "logins"),
            loggerFactory.CreateLogger<AuthenticationRecordStore>());
        var loginTokenProvider = new LoginTokenProvider(
            configStore,
            loginCredentialFactory,
            loginRecordStore,
            loginTokenCacheName,
            loggerFactory.CreateLogger<LoginTokenProvider>());
        var loginAuthenticator = new LoginAuthenticator(
            loginCredentialFactory,
            loginRecordStore,
            new LoginTokenCache(),
            loginTokenCacheName,
            stderrWriter ?? Console.Error,
            loggerFactory.CreateLogger<LoginAuthenticator>());
        var tokenProvider = telemetry.WrapTokenProvider(new RoutingTokenProvider(defaultTokenProvider, wamTokenProvider, loginTokenProvider));

        var clusterAuthenticationService = new WamClusterAuthenticator(
            platform,
            metadataProvider,
            authenticationRecordStore,
            brokerCredentialFactory,
            windowHandleProvider,
            tokenCacheName,
            loggerFactory.CreateLogger<WamClusterAuthenticator>());

        // Request timeouts are applied per request by KustoHttpService (Kusto's 4-minute default plus a margin,
        // or 'query --timeout'), so the client-wide 100-second default must not cut queries short.
        var httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var kustoService = new KustoHttpService(
            httpClient,
            tokenProvider,
            loggerFactory.CreateLogger<KustoHttpService>(),
            loggerFactory.CreateLogger(HttpBodyLog.CategoryName));
        var settingsResolver = new SchemaCacheSettingsResolver();
        var offlineTableDataStore = new OfflineTableDataStore(settingsResolver, loggerFactory.CreateLogger<OfflineTableDataStore>());
        var notesStore = new FileNotesStore(
            AppPaths.GetNotesPath(),
            offlineTableDataStore,
            stderrWriter ?? Console.Error,
            loggerFactory.CreateLogger<FileNotesStore>());
        var tableSchemaProvider = new TableSchemaProvider(
            kustoService,
            offlineTableDataStore,
            notesStore,
            settingsResolver,
            loggerFactory.CreateLogger<TableSchemaProvider>());
        var tableOfflineDataManager = new TableOfflineDataManager(
            kustoService,
            offlineTableDataStore,
            notesStore,
            loggerFactory.CreateLogger<TableOfflineDataManager>());
        var confirmationPrompt = new ConsoleConfirmationPrompt(Console.In, stderrWriter ?? Console.Error);
        var notesManager = new NotesManager(
            notesStore,
            kustoService,
            confirmationPrompt,
            stderrWriter ?? Console.Error,
            loggerFactory.CreateLogger<NotesManager>());
        var formatter = new OutputFormatter();
        var contextManager = new ContextManager(
            notesStore,
            offlineTableDataStore,
            formatter,
            loggerFactory.CreateLogger<ContextManager>());

        return new CliRuntime(
            loggerFactory,
            logger,
            httpClient,
            configStore,
            connectionResolver,
            kustoService,
            clusterAuthenticationService,
            tableSchemaProvider,
            tableOfflineDataManager,
            notesStore,
            notesManager,
            contextManager,
            confirmationPrompt,
            formatter,
            metadataHttpClient)
        {
            Hints = hints ?? new HintCollector(AgentEnvironment.Detect()),
            HintEmitter = hintEmitterFactory?.Invoke(logger) ?? HintEmitter.CreateDefault(logger),
            LoginAuthenticator = loginAuthenticator
        };
    }

    private static void EnsureSupportedOutputFormat(string formatToken, OutputFormat format, IReadOnlyCollection<OutputFormat> supportedFormats)
    {
        if (supportedFormats.Contains(format))
        {
            return;
        }

        throw new UserFacingException(
            $"'{formatToken}' is not supported for this command. Use one of: {DescribeOutputFormats(supportedFormats)}.");
    }

    private static string DescribeOutputFormats(IEnumerable<OutputFormat> formats)
    {
        var uniqueFormats = new HashSet<OutputFormat>(formats);
        var tokens = new List<string>();

        if (uniqueFormats.Contains(OutputFormat.Human))
        {
            tokens.Add("human");
        }

        if (uniqueFormats.Contains(OutputFormat.Json))
        {
            tokens.Add("json");
        }

        if (uniqueFormats.Contains(OutputFormat.Markdown))
        {
            tokens.Add("markdown");
            tokens.Add("md");
        }

        if (uniqueFormats.Contains(OutputFormat.Csv))
        {
            tokens.Add("csv");
        }

        return string.Join(", ", tokens);
    }
}
