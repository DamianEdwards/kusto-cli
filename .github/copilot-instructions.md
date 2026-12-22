# Copilot instructions for `kusto`

## Build and test commands

Use these from the repository root:

```powershell
# Build all projects
dotnet build kusto.slnx

# Run the full test suite
dotnet test kusto.slnx

# Run a single test (xUnit filter by fully-qualified name)
dotnet test .\tests\Kusto.Cli.Tests\Kusto.Cli.Tests.csproj --filter "FullyQualifiedName~ParserTests.Parse_DatabaseList_AcceptsFilterAndTake"
```

There is no separate lint command configured in this repository.

## High-level architecture

### 1) CLI composition and command wiring
- `src/Kusto.Cli/Program.cs` is the minimal entry point: it builds the root command via `CommandFactory.CreateRootCommand()` and invokes parsing/execution.
- `src/Kusto.Cli/CommandFactory.cs` defines the command surface (`cluster`, `database`, `table`, `query`) and binds each action through `CliRunner.RunAsync(...)`; `src/Kusto.Cli/NotesCommands.cs` builds the `notes` group (alias `note`) and its scope-resolution rules, `ContextCommands.cs` builds `context`, `AuthCommands.cs` builds `auth` (named logins), `MaintenanceCommands.cs` builds `config`/`update`/`completions`, and `DashboardCommands.cs` builds the experimental `dashboard` group.
- `dashboard` commands (ADX dashboards via the unsupported `https://dashboards.kusto.windows.net` API) never use cluster/database defaults. `AdxDashboardService` sends Azure CLI tokens (`AzureCliCredential`, RTD Metadata Service scope) only to that fixed origin with redirects off; updates require the caller's original `eTag` and are never retried. Saved dashboards (`KustoConfig.Dashboards`, `KnownDashboard`: name, id, title, description) are managed by `dashboard add/remove`, `create --save`, and `delete`; every dashboard argument resolves through `DashboardReferences.Resolve` (saved name, then UUID or trusted `https://dataexplorer.azure.com/dashboards/<id>` URL). `validate` is offline against schemas bundled in `DashboardSchemas/` (regenerate with `scripts/Update-DashboardSchemas.ps1`); `create`/`update` run the same check first and only warn on stderr (`DashboardSchemaValidator.TryFindProblem`, silent for unbundled versions). Schema errors come from walking hierarchical output through failing nodes only, so rejected `oneOf` branches aren't reported. `DashboardHints` builds the `save-dashboard` (unsaved dashboard referenced by UUID/URL) and `dashboard-test-queries` (after `export`, `kusto query` commands per Kusto data source plus parameter variables to declare) hints; the `context` hint is suppressed only for `dashboard list --saved`.

### 2) Runtime composition and execution flow
- `src/Kusto.Cli/CliRunner.cs` is the command execution wrapper: it parses common options (`--format`, `--log-level`), constructs runtime dependencies, formats output, and centralizes error handling.
- `CliRunner.CreateRuntime(...)` wires `FileConfigStore`, `KustoConnectionResolver`, `AzureTokenProvider`, `KustoHttpService`, `OfflineTableDataStore`, `FileNotesStore`, `TableSchemaProvider`, `TableOfflineDataManager`, `NotesManager`, `ContextManager`, the confirmation prompt, and `OutputFormatter` into a `CliRuntime`.
- `src/Kusto.Cli/Contracts.cs` defines the core interfaces (`IConfigStore`, `IKustoService`, `IKustoConnectionResolver`, `ITableSchemaProvider`, `ITableOfflineDataManager`, `INotesStore`, `INotesManager`, `IContextManager`, `IConfirmationPrompt`, `IOutputFormatter`) and the `CliRuntime` container.

### 3) Data/config and connection resolution
- `src/Kusto.Cli/FileConfigStore.cs` persists config to `%USERPROFILE%\.kusto\config.json` (or `KUSTO_CONFIG_PATH` override).
- `src/Kusto.Cli/ClusterUtilities.cs` normalizes cluster URLs and config values; defaults and lookups rely on normalized URLs. `ClusterUtilities.ResolveClusterReference` is the single resolver for user-supplied `--cluster` values and note-ref clusters: saved name, absolute http(s) URL, saved cluster host, bare Kusto host (known cloud/proxy suffix or 2+ dots), then short name `x`/`x.region` → `https://x[.region].kusto.windows.net`. Every cluster label the CLI prints must resolve through it; unsaved clusters use default auth.
- `src/Kusto.Cli/KustoConnectionResolver.cs` resolves effective cluster/database from explicit options (via `ClusterUtilities.ResolveClusterReference`) or configured defaults.
- `src/Kusto.Cli/OfflineTableDataStore.cs` persists offline table data per normalized cluster/database in the schema-cache directory; entries hold cached schema JSON only. The legacy `DatabaseSchemaCacheEntry.TableNotes` field is read for migration and v1 import but never written.
- `src/Kusto.Cli/TableSchemaProvider.cs` reads/refreshes cached schema data for `table show`, while `src/Kusto.Cli/TableOfflineDataManager.cs` owns `table notes` and offline-data import/export/purge/clear flows.
- `src/Kusto.Cli/FileNotesStore.cs` (`INotesStore`) persists user-authored notes in `<app home>/notes.json` (`AppPaths.GetNotesPath()`, `KUSTO_NOTES_PATH` override). Notes are scoped global/cluster/database/table (`NoteScope`, `NotesDocument` in `NotesModels.cs`). Reads are lock-free; writes take `notes.json.lock` and replace the file atomically. On Windows the lock file is opened `DeleteOnClose` so it doesn't linger; on Unix it is never deleted (unlinking a flock file lets writers lock different inodes). First access migrates legacy schema-cache table notes (backup file + `migrations` marker as commit point). Markers are per cache directory (`schema-cache-table-notes:<normalized full path>`, lower-cased on Windows/macOS), so switching `KUSTO_SCHEMA_CACHE_PATH`/`schemaCache.path` migrates the new directory too; a bare `schema-cache-table-notes` marker from older builds only covers the platform default cache directory. Reads never lock or write unless legacy notes exist (`OfflineTableDataStore.HasLegacyTableNotesAsync`); if that migration can't lock or write, the read returns existing + legacy notes in memory and leaves the marker unset. `ReadAsync` is for display only: anything that deletes or rewrites schema-cache entries must first call `INotesStore.EnsureMigratedAsync` (throws if legacy notes can't be moved) and only then pass `legacyNotesMigrated: true` to `OfflineTableDataStore.WriteEntryAsync`; without it, `WriteEntryAsync` keeps the entry's legacy notes (from the entry or the file on disk). `TableSchemaProvider` falls back to a display read and keeps legacy notes when migration fails. Access-denied on the lock fails within ~100ms (only Windows delete-pending lock files are retried briefly).
- Stored cluster URLs (notes, offline data) are untrusted: bulk commands that contact clusters from stored data (`notes purge`, `table --purge-offline-data`) only contact `ClusterUtilities.IsTrustedClusterUrl` clusters (saved, or https on a known Kusto cloud/proxy domain), and imports reject non-https URLs unless saved (`EnsureImportableClusterUrl`). `notes purge` marks a database stale only when probing it returns Kusto's `BadRequest_EntityNotFound` (`KustoServiceErrorException`, attached as the inner exception of HTTP failures).
- `src/Kusto.Cli/NotesManager.cs` (`INotesManager`) implements `notes list/show/add/update/delete/clear/purge/export/import` on top of `INotesStore`, plus the inline-notes and inherited-notes pointer helpers used by `cluster show`, `database show`, and `table show`. Bare `kusto notes` runs `notes list`. `notes show` and `notes list --full` render human/markdown output as a `--- <ref> (<scope> note|kql snippet <name>) ---` header plus raw text (`NotesManager.RenderNotesText`), not table cells; JSON is unchanged. Read/write results set `CliOutput.NoteScopesSeen`. `src/Kusto.Cli/NoteReferences.cs` formats/parses compact refs (`global#1`, `<cluster>[/<db>[/<table>]]#<n>`, cluster = saved name else host) and resolves cluster references without applying defaults.
- `src/Kusto.Cli/KqlSnippets.cs`: saved KQL snippets are `NoteEntry` items with `kind: "kql"`, a `name`, and an optional `description` (absent `kind` = text, so older notes.json files load unchanged; no format version bump). Names are plain KQL identifiers, unique per scope (case-insensitive); text must parse with a query appended (`let ...;`). A snippet's description is `--description`, else its leading `//` comment block (`KqlSnippets.GetDescription`); listings, `notes show`, and `context` show it plus a `KqlSnippets.BuildUseCommand` command with the full cluster URL. `query --use a,b` resolves names nearest-scope-first (table, database, cluster, global; table snippets are disambiguated by tables named in the query), fails locally with `UserFacingException` for unknown names, and prepends the snippet text in the requested order before validation and execution.
- `src/Kusto.Cli/NoteGuidance.cs`: `NoteGuidance.Hygiene` is the shared "don't save one-off results or temporary time windows; fix a note with `kusto notes update <ref>`" line used by `notes add` help, the `save-notes` hint, and context's getting-started text. `NotesManager` writes non-blocking `kusto: warning:` lines to stderr when a KQL snippet (add or update) contains `datetime(...)` literals (found via the Kusto.Language syntax tree, so comments don't count), and when `notes add` text starts with "Correction" or refers to a note (`note #2`, `global#1`, `help/Samples#2`).
- `src/Kusto.Cli/ContextManager.cs` (`IContextManager`) builds `kusto context`: an offline overview from config, `OfflineTableDataStore` entries, and `INotesStore` only (never `IKustoService`, tokens, or HTTP). Sections (defaults, global notes, clusters, known databases, saved dashboards, focused notes, KQL snippets, notes index, next steps) are filled greedily in that priority order until the rendered output of the chosen format reaches `--max-chars` (default 4000); human length is measured by mirroring Hex1b text normalization instead of rendering each candidate. Context JSON is compact (`ContextResult`, unindented, nulls omitted). Next steps target the focus, else the database with notes/snippets (default database first), else defaults; the `query --use` example only pairs a snippet with a cluster/database where it resolves.

### 4) Kusto transport layer
- `src/Kusto.Cli/KustoHttpService.cs` calls Kusto REST endpoints:
  - management commands: `/v1/rest/mgmt`
  - queries: `/v2/rest/query`
- Response parsing handles both object payloads (`Tables`) and frame-array payloads (`FrameType == DataTable`), then selects `PrimaryResult` when available.
- Errors inside an HTTP 200 stream (`DataSetCompletion` HasErrors/Cancelled/OneApiErrors, a frame `error`, an object row in a DataTable, or a failed `QueryStatus` row) always discard the whole result. `src/Kusto.Cli/KustoExecutionErrors.cs` reads the OneApiError (`code`, `@message` over `message`, `@type`, `@permanent`) and builds the `UserFacingException`: timeouts (code/type containing `Timeout`, or "timed out"/"execution timeout" text) get `KustoTimeouts.Guidance`; limits (`LimitsExceeded`, `E_QUERY_RESULT_SET_TOO_LARGE`/`80DA0003`, low-memory, runaway) get summarize/take/narrow guidance; anything else appends Kusto's first message line (no stack frames, capped). No details falls back to `KustoExecutionErrors.GenericMessage`. HTTP 400 responses whose body starts with `LimitsExceeded:` (or is a OneApiError JSON body with a limit code) get the same limit advice via `KustoExecutionErrors.CreateRequestLimitMessage`.
- Request payloads and output JSON use source-generated serializers (`src/Kusto.Cli/KustoJsonSerializerContext.cs`) for AOT-safe serialization.
- Timeouts (`src/Kusto.Cli/KustoTimeouts.cs`): the shared `HttpClient` has an infinite timeout; `KustoHttpService` applies a per-request timeout of Kusto's 4-minute server default plus 30s, or `query --timeout` (sets the `servertimeout` request option too, max 1h). Timeout failures (client or server) map to an actionable message mentioning `--timeout` and narrowing the query.
- `query` is queries-only: `QueryValidator.EnsureNotControlCommand` fails locally for text starting with a control command (`.show ...`). For `.show tables`/`.show databases` (optionally `| where <Name> contains|has|startswith|endswith|== "x"`, `| take n`, `| project <Name>`) and `.show table T [schema]`, it names the exact `table list`/`database list`/`table show` command with the resolved cluster label and database (`<database>` if none) and `--filter` anchors; otherwise it points at `database list`/`table list`/`table show`. Never route `query` text to `/v1/rest/mgmt`.
- The `webExplorerUrl` (gzip-encoded full query, including `--use` snippets) stays in default output; `query --no-explorer-url` or `KUSTO_EXPLORER_URL=off` (`ExplorerUrlSettings`) omits it from every format.

### 5) Output and logging pipeline
- `src/Kusto.Cli/OutputFormatter.cs` supports `human`, `json`, and `markdown` output; human output now uses Hex1b-backed rendering plus text-table formatting for static terminal output.
- Query result tables are flagged with `CliOutput.IsQueryResultTable` for query-specific table styling/alignment.
- `CliOutput.Footer` renders after the table in human/markdown output. `CliOutput.JsonPayload` (`CliJsonPayload.Create(value, KustoJsonSerializerContext.Default.X)`) replaces the default JSON shape for `--format json`; register payload types in `KustoJsonSerializerContext` to stay AOT-safe.
- `src/Kusto.Cli/Logging.cs` configures always-on file logging (`%TEMP%\kusto\kusto.log`) and optional stderr logging when `--log-level` is explicitly set.
- `src/Kusto.Cli/KustoConsoleFormatter.cs` and `src/Kusto.Cli/ConsoleStyling.cs` apply console styling (light-gray logs, red errors, ANSI-aware behavior).
- `src/Kusto.Cli/Hints.cs`: command handlers add `CliHint`s to `CliRuntime.Hints` (`HintCollector`); on success only, `CliRunner.RunAsync` emits at most 2 to stderr (prefix `kusto hint: `) after stdout and before the update notice. Hints are on by default (`KUSTO_HINTS` env wins over `"hints"` in config.json), throttled per (hint id, scope) via best-effort `<app home>/hint-state.json`, and must be computed from local state only. Never write hints to stdout.
- `src/Kusto.Cli/AgentEnvironment.cs` detects AI coding agents from environment variables (kept in sync with the Aspire CLI / .NET SDK lists). Detection only changes hint wording; it must not change stdout or command behavior.
- `src/Kusto.Cli/NoteHints.cs` builds the hint kinds: `notes-available` (`query`, `table list`, `database show`; skips scopes the command already prints or points to on stdout, and scopes recorded in `hint-state.json` `notesSeen` within 4h — `CliRunner` records `CliOutput.NoteScopesSeen` from `notes show/list`, focused `context`, and `notes add/update`; for `query`, table notes match by case-insensitive whole-identifier tokens against noted table names, no KQL parsing), `save-notes` (`query` that references external data — i.e. fails semantic analysis against an empty schema, so `print`/`range` don't count — against a database with no database/table notes; tells writers to phrase notes as instructions and use `--table` only for one-table facts, and points at `notes add --kql` / `query --use`), and `context` (agents only; added centrally by `CliRunner`, suppressed by `notes` commands via `HintCollector.SuppressContextHint()` and by `kusto context` via `RecordContextRun()`). Hint failures are caught and logged, never surfaced.

### 6) Chart rendering pipeline
- `src/Kusto.Cli/KustoVisualizationExtractor.cs` parses Kusto `render` annotations from query responses into `QueryVisualization`.
- `src/Kusto.Cli/KustoChartCompatibilityAnalyzer.cs` is the compatibility gate for chart rendering. It maps Kusto render kinds to `QueryChartKind`, validates columns/layouts, and produces either a `HumanChart`, a `MarkdownChart`, or explicit reasons why rendering is not supported.
- `src/Kusto.Cli/Models.cs` defines the chart model surface: `QueryChartKind` (`Column`, `Bar`, `Line`, `Pie`) and `QueryChartLayout` (`Simple`, `Grouped`, `Stacked`, `Stacked100`).
- `src/Kusto.Cli/Hex1bChartRenderer.cs` is the terminal renderer used for human output. It renders `Column`, `Bar`, `Line`, and `Pie`.
- `src/Kusto.Cli/MermaidChartRenderer.cs` is the markdown renderer. It renders Mermaid `xychart` output for cartesian charts and Mermaid `pie` output for pie charts.
- In `src/Kusto.Cli/CommandFactory.cs`, `query --chart` chooses Hex1b for `human` output and Mermaid for `markdown`/`md`; JSON output does not support chart rendering.

### 7) Telemetry
- Command and service code depends only on `ILogger`, `Activity` (`KustoInstrumentation.ActivitySource`), and `Meter` (`KustoInstrumentation.Meter`, `kusto.cli.*` instruments). OpenTelemetry and Azure Monitor types are confined to `DevTelemetry.cs`, `TelemetrySender.cs`, and logging-provider registration. `Program.cs` creates `CliTelemetry.Start(parseResult)` and sets the ambient `CliTelemetry.Current` (a no-op `Disabled` instance otherwise); `CliRunner` calls `BeginTrackedCommand()` before building the runtime, adds `ConfigureLogging` to the logger factory, wraps the token provider, and calls `CommandCompleted(loggerFactory, ErrorMapper.Categorize(...))` in `finally`. `update` does the same but never starts a send.
- Developer telemetry (`DevTelemetry`, `TelemetrySettings.GetDevSignals`): live OTLP per signal, only when a standard `OTEL_EXPORTER_OTLP_*ENDPOINT` is set; root `kusto <command>` span joins `TRACEPARENT`. The resource has no generated `service.instance.id` (`AddService(..., autoGenerateServiceInstanceId: false)`), so every run is the same `kusto-cli` source in dashboards. Independent of the usage opt-out. Kusto request spans set `db.query.text`. `HttpBodyLog` logs request/response bodies (capped at `MaxBodyLength`, never headers) at Debug under the `Kusto.Cli.Http.Bodies` category; `LoggingFactoryBuilder` filters that category out of the file, console, and stderr loggers, and `DevTelemetry.ConfigureLogging` enables it for the OTLP provider regardless of `--log-level`. Pass HTTP services a logger for that category (`KustoHttpService`, `AdxDashboardService`).
- Usage telemetry is store-and-forward, active only when the build embeds `ApplicationInsightsConnectionString` assembly metadata (`KUSTO_APPLICATIONINSIGHTS_CONNECTION_STRING` at build time, validated by the csproj) and neither `KUSTO_CLI_TELEMETRY_OPT_OUT` nor `DO_NOT_TRACK` is truthy (opted-out tracked commands `PurgeTrackedData()`). `TelemetryIdStore` creates `<app home>/telemetry-id` atomically; the creating process prints the stderr notice (`CliTelemetry.CreateNotice`) and records nothing, later runs arm `TrackedUsageRecorder`. The only data source is the `Kusto.Cli.Usage` log category (`UsageEvents.CommandCompleted` → `UsageQueueLoggerProvider`, filtered out of console/file logs), which writes one allow-listed `QueuedUsageEvent` (schema v1) to `<app home>/telemetry/pending/` (file names start with the UTC timestamp; at `TelemetryQueue.MaxPendingEvents` (1,000) `TryEnqueue` deletes the oldest `EvictionBatchSize` (100) before writing). `TelemetrySessionStore` rotates the session after 30 min idle or 24h; `TelemetryAccountClassifier` derives only a Microsoft-internal boolean from token `idp`/`tid` claims via `ClassifyingTokenProvider`/`ClassifyingTokenCredential`.
- Commands never send inline: when the queue's `last-send` is older than the interval (default 60 min, `KUSTO_CLI_TELEMETRY_SEND_INTERVAL_MINUTES` override), `CommandCompleted` launches hidden `kusto _telemetry send --background` (`BackgroundProcessLauncher`). `TelemetrySender` holds the exclusive `send.lock`, rechecks due-ness, touches `last-send` before sending, validates and drops expired/invalid files (`QueuedUsageEvent.IsValid`), replays events through an OpenTelemetry logger into `AzureMonitorLogExporter` with the original timestamp, and deletes files only after a successful export. `BatchLogRecordExportProcessor.ForceFlush` returning true only means the batch was read, not that the POST finished, so the sender waits on `ExportResultTracker.WaitForExports` (records exported, within the deadline) before deciding sent/failed/timed out. It has a 30s deadline plus a process watchdog. `enduser.pseudo.id` maps to `ai.user.id` and `microsoft.session.id` to `ai.session.id`; the exporter gets no resource, so no host name or role instance is sent.

## Key repository conventions

1. **User-facing errors must be actionable and implementation-agnostic**
   - Use `UserFacingException` for expected CLI/user errors.
   - Let `ErrorMapper`/`CliRunner` surface concise messages; do not expose stack traces or raw HTTP status-code wording to users.

2. **Authentication is routed per cluster**
   - Token acquisition is routed by `RoutingTokenProvider` based on each `ResolvedCluster`'s authentication mode.
   - Clusters with no `authentication` (or `mode: default`) use `DefaultAzureCredential` (`AzureTokenProvider`); for those, credential/access failures guide the user to run `az login` and also suggest binding a named login (`DefaultAuthenticationGuidance.SuggestNamedLogin`: `cluster set-login` for saved clusters, `cluster add --login` for unsaved ones), since the active Azure CLI account may be the wrong account or tenant. This is failure-path text only; no `az` account detection.
   - Clusters with `mode: login` (`login: <name>`) use a named login from `KustoConfig.Logins` via `LoginTokenProvider`. Logins are opt-in per cluster; there is no default login, so clusters without their own `authentication` (including unsaved clusters) always use `DefaultAzureCredential`. Logins sign in with Azure CLI's public client ID (`LoginConstants.ClientId`, first-party and preauthorized for ADX, so no per-tenant consent) unless overridden by a saved per-login `KnownLogin.ClientId` (`auth login --client-id`) or `KUSTO_LOGIN_CLIENT_ID` (`LoginProfiles.GetClientId`) through `kusto auth login` (`AuthCommands`, `LoginAuthenticator`) and keep tokens in a CLI-owned OS-protected cache (`<WAM cache name>-logins`) plus sign-in records under `<config dir>/auth/logins`. Query-time login auth is silent, validates the token's `tid`, rejects clusters in another cloud, never falls back to another credential, and guides to `kusto auth login <name>` — never `az login` (network/temporary Entra failures, `LoginErrors.IsTransientFailure`, get a retry message instead). Sign-in record authorities are compared per cloud alias set (`LoginClouds.IsSameAuthorityHost`; China records use `login.partner.microsoftonline.cn`). Logout/remove and account/client/cloud changes evict the account from the token cache via `LoginTokenCache` (MSAL + `MsalCacheHelper` with storage settings mirroring Azure Identity's `<name>.nocae`/`.cae` caches) unless another login shares the same account, client ID, and cloud.
   - Clusters with `mode: wam` use the Windows broker (`WamTokenProvider`), acquire tokens silently, and must never fall back to `DefaultAzureCredential`. WAM failures must guide the user to `kusto cluster login <cluster>` — never `az login`.
   - Query-time WAM auth is strictly silent (no UI). Interactive sign-in happens only through the explicit `cluster login`/`logout` commands (`IClusterAuthenticationService`).

3. **Always normalize cluster URLs before persistence or lookup**
   - Use `ClusterUtilities.NormalizeClusterUrl(...)` and `ClusterUtilities.NormalizeConfig(...)`.
   - Default database mappings are keyed by normalized cluster URL.

4. **List filtering behavior is centralized**
   - `database list` and `table list` filtering/take logic goes through `ListQueryBuilder.Build(...)`.
   - `--filter` supports anchor semantics:
     - `value` => `contains`
     - `^prefix` => `startswith`
     - `suffix$` => `endswith`
     - `^exact$` => startswith + endswith
   - Invalid `--filter`/`--take` must fail locally with `UserFacingException` before sending a request.

5. **Output formatting contract**
   - Command handlers should return `CliOutput` (`Message`, `Properties`, `Table`) and rely on `OutputFormatter`.
   - Prefer returning structured data and let formatter handle rendering differences across output modes.

6. **Offline table data is keyed by normalized cluster URL + database**
   - Reuse the schema-cache directory and normalize cluster URLs before persisting or looking up offline table data.
   - `table show` should render table metadata in `Properties`, column details in `Table`, and surface stored notes in the text output.
   - Notes are stored per scope (global/cluster/database/table) with sequential IDs derived from list order; do not invent separate GUID-style note identifiers. Refs (`<scope>#<n>`) are positional and shift after deletes.
   - Note read commands (`notes list`, `notes show` without a ref) never apply configured default cluster/database. Write commands (`notes add`, `notes clear`) require an explicit scope option; the narrowest option picks the scope and missing ancestors fall back to defaults.
   - Keep note listings bounded (default `--take 50`, one-line summaries, truncation footer and JSON `total`/`returned`/`truncated`).
   - KQL snippets are notes, not a separate store: show them with their kind and name (`[kql <name>]` in human/markdown, `kind`/`name` in JSON) and keep them out of the regular note sections of `kusto context` (they have their own section). Docs recommend Kusto stored functions when the user has permission to create them; snippets are for when they don't.

7. **Hints are stderr-only, local-only, and agent-aware in wording only**
   - Show hints to humans too; when an agent is detected, address it ("AI agents: ...") and always tell it to ask the user before saving notes.
   - Every hint includes a copy-pasteable command with resolved names (`NoteReferences.GetClusterLabel`, `NotesManager.BuildShowCommand`).
   - Tests that spawn the CLI and assert on stderr must set `KUSTO_HINTS=off`, since the test host may itself be an agent.
   - The test assembly's `TestIsolation` module initializer points `KUSTO_HOME`, `KUSTO_CONFIG_PATH`, `KUSTO_NOTES_PATH`, and `KUSTO_SCHEMA_CACHE_PATH` at a per-process temp root so tests never touch real user state. It also sets `KUSTO_CLI_TELEMETRY_OPT_OUT=1` and clears OTLP endpoint and `TRACEPARENT` variables. Tests that change these variables must restore them and run in the non-parallel `Console` collection; tests that rely on `schemaCache.path` from config should use `TestIsolation.CreateSchemaCacheResolver()` (the environment variable otherwise wins).

8. **Destructive offline-data actions must confirm unless forced**
   - `notes clear`, `notes purge`, `table notes --clear`, `table --purge-offline-data`, and `table --clear-offline-data` should prompt unless `--force` is supplied.
   - `notes purge` only removes database/table notes whose database or table is missing on a reachable cluster; unreachable clusters are skipped and reported, and cluster/global notes are never purged. Offline-data clear/purge never removes notes.
   - Keep destructive-operation prompts explicit and route behavior through the confirmation prompt abstraction rather than ad-hoc console reads in command handlers.

9. **Chart compatibility rules are centralized**
   - Always route render-kind and layout decisions through `KustoChartCompatibilityAnalyzer`; do not duplicate chart compatibility logic in command handlers or formatters.
   - Current render-kind mapping is:
     - `columnchart` => `QueryChartKind.Column`
     - `barchart` => `QueryChartKind.Bar`
     - `linechart` and `timechart` => `QueryChartKind.Line`
     - `piechart` => `QueryChartKind.Pie`
   - Any other Kusto render kind should surface an explicit "not supported" reason rather than silently falling back.

10. **Human vs markdown chart support differs intentionally**
   - Terminal (`human` + `--chart`) currently supports `columnchart`, `barchart`, `linechart`/`timechart`, and `piechart`.
   - Markdown (`markdown`/`md` + `--chart`) supports those same chart kinds.
   - `piechart` terminal output should render via Hex1b's donut/pie support and include a legend with values/percentages when feasible.
   - Mermaid cartesian output currently requires `Simple` layout and exactly one series; if the chart can't be represented faithfully, preserve the table and emit the markdown reason instead of approximating.

11. **Layout support is chart-kind specific**
   - For line charts, supported human layouts are `default`/`unstacked`, `stacked`, and `stacked100`.
   - For column/bar charts, supported human layouts are `default`/`unstacked`, `grouped`, `stacked`, and `stacked100`.
   - Invalid or unsupported layouts must fail compatibility analysis with a clear reason before rendering.

12. **Telemetry must stay private, allow-listed, and out of the command's way**
   - Instrument with `ILogger`, `Activity`, and `Meter` only; never reference OpenTelemetry or Azure Monitor types from command or service code.
   - Never add query text, arguments, option values, names or URLs of clusters/databases/tables/dashboards, paths, user/host names, tokens, or claims to usage events. New usage fields need a schema change in `QueuedUsageEvent` (with `IsValid` checks), `TelemetrySender.CreateAttributes`, and `PRIVACY.md`.
   - Tracked commands only write to the local queue; all network sends happen in the single locked background sender with a deadline. Builds without an embedded connection string must not touch telemetry state at all (no notice, ID, session, classification, or queue file): `BeginTrackedCommand` returns before creating storage when `IsTrackingConfigured` is false. Telemetry failures are swallowed and logged, never surfaced or allowed to change exit codes or stdout. The first-run notice goes to stderr only.
   - Keep `PRIVACY.md`, the first-run notice, and the README Telemetry section in sync with what's collected.
