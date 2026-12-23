# `kusto`

A native command-line tool for Azure Data Explorer (Kusto), focused on quick exploration and query execution from a terminal.

## Install now on Windows

In a Windows PowerShell 5.1 or PowerShell 7 terminal (x64 or ARM64 Windows):

```PowerShell
irm https://kusto.damianedwards.dev/install.ps1 | iex
```

## Install on macOS or Linux

In a terminal:

```bash
curl -fsSL https://raw.githubusercontent.com/DamianEdwards/kusto-cli/install-scripts/install.sh | bash
```

## What this CLI supports

- Manage known clusters (`cluster` command group)
- Manage databases and defaults (`database` command group)
- Browse tables, schema details, and offline table data (`table` command group)
- Run KQL from inline text, files, or stdin (`query`), with `--timeout` to allow long-running queries up to 1 hour
- Show copy/paste-ready examples and aliases (`examples`)
- Include Azure Data Explorer Web Explorer deeplinks in query results (omit them with `--no-explorer-url` to keep output small)
- Surface Kusto `render` metadata in query results when visualization annotations are returned
- Render compatible `render` results as terminal charts with `--chart`, as Mermaid in markdown output, or as PNG images via `--output-chart`
- Show optional query execution statistics with `--show-stats`
- Basic public, US Government, and China cloud support for token audience selection and Web Explorer links
- Named, CLI-managed sign-ins for many accounts and Entra tenants side by side (`auth login`/`list`), bound per cluster with `cluster add --login` or `cluster set-login`
- Optional per-cluster Windows Account Manager (WAM) work-account sign-in for cross-tenant clusters (`cluster login`/`logout`, Windows-only, Azure Public Cloud)
- Multiple output formats (`human`, `json`, `markdown`/`md`, plus query-only `csv`)
- Saved notes scoped globally or to a cluster, database, or table (`notes`), with bounded listings, search, and inheritance into `show` commands
- Saved KQL snippets (`notes add --kql`) that are prepended to queries with `query --use`, resolved from the nearest table, database, cluster, or global scope
- A bounded, offline starting overview of defaults, clusters, known databases, and saved notes for people and AI agents (`context`)
- Short hints on stderr that point to relevant saved notes and suggest saving useful facts, with wording for AI agents when one is detected (turn off with `KUSTO_HINTS=off`)
- Optional offline table data with TTL-based schema revalidation and import/export support
- Configurable log verbosity with structured console/file logging
- OpenTelemetry traces, metrics, and logs for diagnostics when standard `OTEL_EXPORTER_OTLP_*` variables are set, and basic usage telemetry in official builds (opt out with `KUSTO_CLI_TELEMETRY_OPT_OUT=1`; see [Telemetry](#telemetry))
- Signed and attested installers plus checksum/provenance-verifying self-update
- Generated completion scripts for bash, zsh, fish, and PowerShell
- GitHub Actions workflows for PR validation, versioned native release assets, and release promotion

## Authentication

By default the CLI authenticates with `DefaultAzureCredential`. If your current credential chain cannot authenticate to Kusto, sign in with Azure CLI:

```powershell
az login
```

For sovereign clouds, set Azure CLI to the matching cloud before signing in (for example `az cloud set --name AzureUSGovernment` or `az cloud set --name AzureChinaCloud`). The CLI currently auto-selects Kusto token audiences and Web Explorer bases for public, US Government, and China cluster URLs.

### Named logins (multiple accounts and tenants)

`az login` keeps one active account, which gets in the way when clusters live in different Entra tenants or need different accounts. `kusto auth` signs in directly and keeps any number of named logins side by side. Logins are opt-in per cluster: a cluster bound to a login always uses it, so its queries never depend on which account Azure CLI has selected. Clusters without a login (including clusters passed by URL) keep using your Azure credentials (`DefaultAzureCredential`, for example `az login`). When one of those clusters rejects your credentials, the error suggests the exact `kusto auth login` / `kusto cluster set-login` commands to give it its own account.

```powershell
# Sign in once per account/tenant (opens a browser; --device-code for SSH/headless)
kusto auth login contoso --tenant contoso.onmicrosoft.com
kusto auth login fabrikam-guest --tenant 22222222-2222-2222-2222-222222222222 --account you@contoso.com

# Bind clusters to logins
kusto cluster add telemetry https://telemetry.westus.kusto.windows.net --login fabrikam-guest
kusto cluster set-login help contoso

kusto auth list                 # account, tenant, signed-in state, bound clusters
kusto auth logout contoso       # sign out but keep the login and its bindings
kusto auth remove contoso       # delete a login (fails while clusters are bound to it)
```

Notes:

- Sign-in uses Azure CLI's public client ID (`04b07795-8ddb-461a-bbee-02f9e1bf7b46`), the same Microsoft first-party client `az login` and Azure Identity's interactive credentials use. It's preauthorized for Azure Data Explorer, so no app registration or admin consent is needed in each tenant. Tenant Conditional Access policies still apply. To use a different public client (for example your own app registration), set `KUSTO_LOGIN_CLIENT_ID` for all logins, or pass `--client-id <guid>` to `auth login` to save one for that login (`--client-id default` clears it). Changing a login's client ID requires signing in again.
- `--tenant` accepts a tenant GUID, a tenant domain, or `organizations` (the default, which signs in to the account's home tenant). For guest access, use the resource tenant. The resolved tenant GUID and account are saved, and later sign-ins to the same login must use that account (pass `--account` to change it).
- Logins are per cloud (`--cloud public|usgovernment|china`); a cluster in another cloud fails instead of sending a token there.
- Query-time authentication is strictly silent. Access tokens are refreshed automatically from the cached sign-in; when the sign-in has expired or been revoked, the command fails with `kusto auth login <name>` guidance and never falls back to another credential. Network or temporary Entra ID failures are reported as such instead.
- `auth logout` and `auth remove` delete the login's sign-in record and remove the account's tokens from the cache, unless another login signs in as the same account with the same client ID and cloud (for example a guest login in another tenant), since they share the account's refresh token. Changing a login's account, client ID, or cloud removes the previous account's tokens the same way.
- Tokens are kept in an OS-protected token cache owned by `kusto` (DPAPI on Windows, Keychain on macOS, libsecret on Linux), separate from Azure CLI's. Config holds only the login name, tenant, account, cloud, and optional client ID; sign-in records live under the config directory's `auth/logins` folder.
- `cluster login <cluster>` signs in to the cluster's login. `cluster logout` doesn't sign out a shared login; use `kusto auth logout <name>`.

### Per-cluster WAM (work account) authentication — Windows only

Individual clusters can opt in to Windows Account Manager (WAM) brokered sign-in, which is useful when a cluster lives in a **different Entra tenant** than your default credential. WAM binds a cluster to a specific work account and tenant and acquires tokens silently through the native Windows broker; it never falls back to `DefaultAzureCredential`.

```powershell
# Configure a cluster for WAM (tenant GUID + work account UPN are both required)
kusto cluster add cross-tenant https://cross-tenant.eastus2.kusto.windows.net --auth wam `
    --tenant 11111111-1111-1111-1111-111111111111 --account you@contoso.com

# Sign in (opens the Windows account picker once, then caches the sign-in)
kusto cluster login cross-tenant

# Run queries — token acquisition is silent from here on
kusto query "MyTable | take 5" --cluster cross-tenant

# Sign out (removes the stored sign-in but keeps the cluster configured)
kusto cluster logout cross-tenant
```

Notes:

- WAM is **Windows-only**. On other platforms WAM-configured clusters fail with an actionable message.
- Only Azure Public Cloud `*.kusto.windows.net` clusters are supported for WAM today. The client app id is read from the cluster's own `/v1/rest/auth/metadata` endpoint.
- Query-time authentication is strictly silent. If no valid sign-in exists (never signed in, or the cached sign-in expired), the command fails with `kusto cluster login <cluster>` guidance and never shows a UI.
- `cluster login` accepts optional `--tenant`/`--account` to set or update the account binding before signing in; the values are saved for future logins.
- Tokens are never written to config, sign-in records, logs, or output. Sign-in records live under an `auth` subdirectory of the config directory with SHA-256 filenames (no account name on disk).

## Quick start

```powershell
# 1) Add a cluster (first cluster becomes default automatically)
kusto cluster add help https://help.kusto.windows.net/

# Or add and make it the default in one step
kusto cluster add help https://help.kusto.windows.net/ --use

# 2) Set default database for that cluster
kusto database set-default Samples --cluster https://help.kusto.windows.net

# 3) Run a query
kusto query "StormEvents | take 5"

# Render a compatible chart directly in the terminal
kusto query --chart "StormEvents | summarize Count=count() by State | top 5 by Count desc | render columnchart"

# Save the chart as a PNG image
kusto query --output-chart ./top-states.png "StormEvents | summarize Count=count() by State | top 5 by Count desc | render columnchart"

# Emit Mermaid markdown for a compatible render query
kusto query --format markdown --chart "StormEvents | summarize Count=count() by State | top 5 by Count desc | render piechart"

# Redirect query results directly to CSV
kusto query "StormEvents | summarize EventCount = count() by State | top 10 by EventCount desc" --format csv > top-states.csv

# Need copy/paste examples?
kusto examples
```

## Configuration

The CLI stores configuration at:

- Default: `%USERPROFILE%\.kusto\config.json`
- Override with environment variable: `KUSTO_CONFIG_PATH`

Example (PowerShell):

```powershell
$env:KUSTO_CONFIG_PATH = "C:\temp\kusto\config.json"
```

Clusters that use the default `DefaultAzureCredential` flow have no `authentication` node. A WAM-configured cluster serializes an `authentication` object alongside its name and URL (never any token or secret):

```json
{
  "clusters": [
    {
      "name": "cross-tenant",
      "url": "https://cross-tenant.eastus2.kusto.windows.net",
      "authentication": {
        "mode": "wam",
        "tenantId": "11111111-1111-1111-1111-111111111111",
        "account": "you@contoso.com"
      }
    }
  ]
}
```

WAM sign-in records are stored separately from `config.json`, under an `auth` subdirectory of the config directory, using SHA-256 filenames.

### Hints

After a successful command, `kusto` may print up to two short tips to stderr, prefixed with `kusto hint: `. Hints never change stdout, so piped or redirected output is unaffected. When the CLI detects that it is being run by an AI coding agent (using the same environment variables as the .NET SDK and Aspire CLI), hint wording is addressed to the agent. Each hint is throttled; throttle state is kept best-effort in `hint-state.json` in the Kusto profile directory. See [Using kusto with AI agents](#using-kusto-with-ai-agents) for the hint kinds.

Hints are on by default. Turn them off with `"hints": "off"` in `config.json`, or with the `KUSTO_HINTS` environment variable (`on` or `off`), which takes precedence over `config.json`:

```powershell
$env:KUSTO_HINTS = "off"
```

## Chart rendering

`query --chart` is output-format aware:

- `human`: renders compatible chart types directly in the terminal after the tabular results
- `markdown`: emits Mermaid chart syntax for compatible chart kinds after the markdown table
- `json` / `csv`: rejected, because terminal/markdown chart rendering doesn't apply to JSON or CSV output

Supported render kinds:

| Kusto `render` kind | `human --chart` | `markdown --chart` | `--output-chart` (PNG) | Notes |
|---|---|---|---|---|
| `columnchart` | yes | yes | yes | Human output renders a terminal column chart; markdown emits Mermaid `xychart`; PNG draws via ScottPlot. |
| `barchart` | yes | yes | yes | Human output renders a terminal bar chart; markdown emits Mermaid `xychart horizontal`; PNG draws via ScottPlot. |
| `linechart` | yes | yes | yes | Human output renders a terminal line chart; markdown emits Mermaid `xychart`; PNG draws via ScottPlot. |
| `timechart` | yes | yes | yes | Alias of `linechart`. |
| `piechart` | yes | yes | yes | Human output renders a terminal pie chart with a legend; markdown emits Mermaid `pie`; PNG draws a pie with a value/percentage legend. |

Layout support:

- `linechart` and `timechart` support `default`/`unstacked`, `stacked`, and `stacked100` for terminal and PNG rendering
- `columnchart` and `barchart` support `default`/`unstacked`, `grouped`, `stacked`, and `stacked100` for terminal and PNG rendering
- Mermaid cartesian output currently requires the simple/default layout and exactly one series

### Image output (PNG)

`--output-chart <path.png>` writes the rendered chart to a PNG file using [ScottPlot](https://scottplot.net/) (MIT, headless SkiaSharp backend). It is orthogonal to `--chart`: the file is always written when supplied and works alongside any `--format`, including `json` and `csv`. For display formats (`human`, `markdown`, `json`) the raw tabular data is suppressed and only a chart-written confirmation (plus any stats/visualization metadata) is emitted. For `--format csv` the CSV stream is preserved on stdout so `... --format csv --output-chart x.png > data.csv` writes both the PNG (as a side effect) and the CSV data; the chart-written confirmation goes to stderr in that case. Use it when you want a chart that's readable by image viewers, embeddable in docs, or consumable by multimodal LLMs.

Third-party licenses for the rendering stack are summarized in [THIRD-PARTY-NOTICES.md](./THIRD-PARTY-NOTICES.md).

```powershell
# Save a PNG alongside human terminal output
kusto query --chart --output-chart ./top-states.png "StormEvents | summarize Count=count() by State | top 5 by Count desc | render columnchart"

# Save a PNG while emitting CSV to stdout
kusto query --format csv --output-chart ./top-states.png "StormEvents | summarize Count=count() by State | top 5 by Count desc | render columnchart" > top-states.csv

# Custom dimensions
kusto query --output-chart ./pie.png --output-chart-width 1600 --output-chart-height 900 "StormEvents | summarize Count=count() by State | top 5 by Count desc | render piechart"
```

Image-output options:

| Option | Default | Notes |
|---|---|---|
| `--output-chart <path>` | _(off)_ | Path must end in `.png`. Parent directories are created if missing. |
| `--output-chart-width <pixels>` | `1200` | Range 200..8192. Requires `--output-chart`. |
| `--output-chart-height <pixels>` | `675` | Range 200..8192. Requires `--output-chart`. |

Behavior notes:

- The image renderer consumes the same compatibility analysis as the terminal renderer, so any chart kind/layout that renders in the terminal will render to PNG.
- The PNG palette is a neutral, high-contrast set (white background, dark axes/text, saturated, well-separated series colors) chosen for legibility under OCR and multimodal LLM ingestion rather than to match the Hex1b terminal palette pixel-for-pixel.
- If the query has no `render` annotation or the kind is unsupported, `--output-chart` fails with the same reason `--chart` would have surfaced.

Example terminal renderings captured as plain text:

- These examples use the exact Unicode block characters produced by the terminal renderer, shown in fenced code blocks so they can live in the README without screenshots.
- Exact spacing can vary a little by font and viewport width.
- Pie charts are supported in the terminal too, but they rely more heavily on terminal color, so the text-only README examples below focus on column, bar, and line charts.

Column chart example:

```text
                                             Top states
         4,701                    3,166                    2,014                    1,580
████████████████████████
████████████████████████
████████████████████████
████████████████████████
████████████████████████
████████████████████████
████████████████████████ ▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁▁
████████████████████████ ████████████████████████
████████████████████████ ████████████████████████
████████████████████████ ████████████████████████
████████████████████████ ████████████████████████
████████████████████████ ████████████████████████
████████████████████████ ████████████████████████ ████████████████████████
████████████████████████ ████████████████████████ ████████████████████████
████████████████████████ ████████████████████████ ████████████████████████ ████████████████████████
████████████████████████ ████████████████████████ ████████████████████████ ████████████████████████
████████████████████████ ████████████████████████ ████████████████████████ ████████████████████████
████████████████████████ ████████████████████████ ████████████████████████ ████████████████████████
████████████████████████ ████████████████████████ ████████████████████████ ████████████████████████
████████████████████████ ████████████████████████ ████████████████████████ ████████████████████████
████████████████████████ ████████████████████████ ████████████████████████ ████████████████████████
         TEXAS                    KANSAS                   NEVADA                    UTAH
```

Bar chart example:

```text
                                           Top databases
             ███████████████████████████████████████████████████████████████████████████████
             ███████████████████████████████████████████████████████████████████████████████
Samples      ███████████████████████████████████████████████████████████████████████████████ 942
             ███████████████████████████████████████████████████████████████████████████████
             ███████████████████████████████████████████████████████████████████████████████

             ████████████
             ████████████
StormEvents  ████████████                                                                    143
             ████████████
             ████████████

             ████▉
             ████▉
NetDefaultDB ████▉                                                                           58
             ████▉
             ████▉

             █▊
             █▊
Weather      █▊                                                                              21
             █▊
             █▊
```

Line chart example:

```text
                                           Request volume
                                                           ⣀⠤⠒⠉⠒⠢⠤⣀⡀
                                                       ⣀⠤⠒⠉        ⠈⠉⠒⠢⠤⣀
                                                   ⣀⠤⠒⠉                  ⠉⠑⠒⠤⢄⣀
                                               ⣀⠤⠒⠉                            ⠉⠑⠢⣀
                                           ⢀⠤⠒⠉                                    ⠑⠤⡀
                                          ⡠⠃                                         ⠈⠒⢄
  400                                    ⡔⠁                                             ⠉⠢⣀
                                       ⢀⠜                                                  ⠑⠤⡀
                                      ⢠⠊                                                     ⠈⠒⢄
                                     ⡰⠁                                                         ⠉⠢⣀
                                    ⡜                                                              ⠑
                                  ⢀⠎
                                 ⡠⠃
  200                           ⡔⠁
                              ⢀⠜
                             ⢠⠊
                            ⡰⠁
      ⠒⠢⠤⢄⣀⡀               ⡜
           ⠈⠉⠑⠒⠢⠤⢄⣀⡀     ⢀⠎
                   ⠈⠉⠑⠒⠢⠤⠃

    0
      00:00           04:00              08:00             12:00              16:00            20:00
```

If a query returns visualization metadata but `--chart` is omitted, the CLI will hint when the result is compatible with terminal chart rendering. If a render kind or layout can't be mapped faithfully to Hex1b or Mermaid, the CLI will keep the table output and show an explanatory message instead.

## Offline table data

`table show` uses on-disk offline table data by default for repeated schema discovery. The CLI caches database schema snapshots, revalidates expired entries with `.show database ['<db>'] schema if_later_than "<version>" as json`, includes table and column docstrings in `table show`, and echoes saved table notes in `table show`. Notes are saved separately from the cache in `notes.json` in the kusto home directory, so clearing the cache never removes them (see [Saved notes](#saved-notes)).

For configuration, cache locations, disable/override behavior, and offline-data management examples, see [docs/schema-cache.md](docs/schema-cache.md).

## Context (start here)

`kusto context` prints one bounded overview of what's configured and what's been learned, so an AI agent (or you) can start without being told cluster, database, or table names. It reads only local state (config, the schema cache, and saved notes) and never contacts a cluster or signs in.

```powershell
kusto context
kusto context --cluster help --database Samples
kusto context --format json --max-chars 8000
```

Sections, in priority order:

1. **Defaults**: default cluster (name and URL) and its default database.
2. **Global notes**: full text. If they'd use more than half the budget, summaries plus `kusto notes show --global`.
3. **Clusters**: URL, default database, authentication mode when not default, and note count (including its databases and tables).
4. **Databases**: every database known from default-database mappings, the schema cache, or notes, with cached table count and date, note count, and the tables that have notes. Tables aren't otherwise listed.
5. **Focused notes**: with `--cluster`/`--database`, that cluster's and database's notes in full and its table notes as summaries.
6. **KQL snippets**: name, ref, description, and a ready-to-run `kusto query --use` command for each [saved KQL snippet](#saved-kql-snippets), most relevant to the focus first.
7. **Notes index**: one-line summaries of the remaining notes, most relevant to the focus first.
8. **Next steps**: copy-pasteable `notes show`, `table show`, `query --use` (when snippets exist), and `notes add` commands for the focused database, else the database that has notes or snippets (the default database first), else your defaults. The `query --use` example always uses a cluster and database where the snippet resolves.

- `--max-chars` (default 4,000, minimum 1,000) caps the rendered output of the chosen `--format`. Sections fill greedily in priority order; whenever anything is dropped or shortened, a footer says how much was left out. JSON output has `truncated` and `omitted` counts instead.
- `--cluster`/`--database` focus the output: the focused cluster and databases are listed first and their notes are shown in more detail, but nothing else is hidden. `--database` without `--cluster` matches that database on every cluster. Your configured defaults are reported but never used as the focus.
- `--format json` is written compactly (no indentation, null fields omitted) so the budget holds more.
- On a fresh install it explains how to add a cluster and how notes work.
## Saved notes

`kusto notes` stores durable knowledge (which tables to use, key columns, filters, gotchas) so later sessions, including AI agents, can find it without being told again. Notes are scoped:

| Scope | Applies to | Ref example |
|---|---|---|
| global | everything | `global#1` |
| cluster | one cluster | `help#1` |
| database | one database | `help/Samples#2` |
| table | one table | `help/Samples/StormEvents#1` |

A ref is `<cluster>[/<database>[/<table>]]#<n>`, where `<cluster>` is the saved cluster name or else the cluster host, and `<n>` is the note's position within its scope. Refs shift after a delete in the same scope. Scopes whose database or table name contains `/` or `#` (or proxy clusters with a URL path and no saved name) have no ref; use the option form (`--cluster`/`--database`/`--table` with `--id`) instead.

- **Reads never use your defaults.** `notes list` (or just `kusto notes`) with no options lists every note; `notes show` with no options shows global notes. `--cluster` accepts a saved name, URL, host, or short name (see [Cluster references](#cluster-references)).
- **Writes need an explicit scope.** `notes add` requires `--global`, `--cluster`, `--database`, or `--table`; the narrowest option picks the scope and a missing cluster/database falls back to your defaults. The output echoes the resolved scope.
- **Write notes for the next session.** Phrase notes as instructions (for example "Prefer DeviceId over MachineId because ...") and save facts that apply to the whole database at `--database` scope; use `--table` only for facts about that one table.
- **Keep notes durable.** Don't save one-off results or temporary time windows; they go stale and cost context in every later session. To fix a note, use `kusto notes update <ref>` instead of adding a correction. `notes add` prints a warning on stderr (and still saves) when the text starts with "Correction" or refers to another note (`note #2`, `help/Samples#2`).
- **Bounded listings.** `notes list` returns an index (ref, scope, one-line summary, size, last update), 50 notes by default (`--take`). When truncated, a footer says how many were omitted. `--search` matches note text and scope names (space-separated terms must all match), `--exact-scope` skips descendant scopes, and `--full` includes full text. Use `--format json` for a structured `{ total, returned, truncated, notes }` result.
- **Plain-text full notes.** `notes show` and `notes list --full` print each note as a header line (`--- <ref> (<scope> note) ---`, or `<scope> kql snippet <name>`) followed by its raw text, so long notes and snippets aren't padded into table cells. JSON output is unchanged.
- **Inheritance.** `notes show --cluster C --database D --table T` shows global, cluster, database, and table notes together (`--no-inherited` for just the exact scope). `table show`, `database show`, and `cluster show` print notes for their own scope plus one line pointing to notes inherited from parent scopes.
- **Size.** Keep the first line of a note a short summary. Notes over 2,000 characters print a warning (KQL snippets don't, since a reusable base query can be long); the limit is 16,000 for both. Pass `-` as the text to read a multi-line note from stdin.
- **Cleanup.** `notes clear` removes a scope and everything under it (`--all` for every note) and prompts unless `--force`. `notes purge` checks the live clusters and removes database and table notes whose database or table no longer exists; cluster and global notes are never purged, and clusters that can't be reached are skipped and reported. A database missing from `.show databases` is only treated as deleted when Kusto reports it doesn't exist; if you just can't see it right now (for example expired access or a different account), its notes are kept and reported as skipped. Purge only contacts saved clusters and https clusters on known Kusto domains, so a cluster URL from an imported file never receives your token; others are skipped. `notes import` and `table --import-offline-data` reject non-https cluster URLs unless the cluster is saved.

`table notes` still works as a table-scoped alias for older scripts.

### Saved KQL snippets

A snippet is a named note of kind `kql` holding reusable KQL, typically `let` statements (functions, unions that hoist properties) you'd otherwise paste at the top of every query. Snippets use the same scopes, store, and `notes` commands as other notes.

```powershell
# Save from inline text, stdin ('-'), or --file. Names are KQL identifiers, unique within a scope.
kusto notes add --kql --name stormStates --cluster help --database Samples --description "Distinct US states with storm events" "let stormStates = StormEvents | distinct State;"
Get-Content .\storm-summary.kql | kusto notes add --kql --name stormSummary --database Samples -
kusto notes add --kql --name stormSummary --database Samples --file .\storm-summary.kql

# Prepend one or more snippets (comma-separated or repeated) to inline, --file, or stdin queries
kusto query --use stormStates "stormStates | take 5" --cluster help --database Samples
kusto query --use stormStates,bigStorms --file .\queries\report.kql

# List snippets only; describe an existing snippet
kusto notes list --kql
kusto notes update help/Samples#1 --description "Distinct US states with storm events"
```

- Snippet text must parse as statements a query can follow: each `let` ends with `;`. It's checked when saved or updated.
- Snippets with fixed `datetime(...)` values go stale, so `notes add --kql` and `notes update` print a warning on stderr (and still save). Prefer a function with start/end parameters, such as `let events = (start:datetime, end:datetime) { T | where Timestamp between (start .. end) };`.
- `query --use` resolves each name from the query's cluster and database with inheritance; the nearest scope wins (table, database, cluster, then global). A table snippet applies when only one table in the database defines that name, or when exactly one of the tables that define it appears in the query. Unknown names fail before anything is sent.
- A snippet's description is its `--description`, or else a leading `//` comment block in its text. `notes list` shows snippets as `[kql <name>] <description>` (falling back to the first line) plus a ready-to-run `kusto query --use` command with the full cluster URL; `notes show` and `kusto context` show the description and command too (JSON adds `kind`, `name`, `description`, and `useCommand`).
- After saving a snippet, `notes add` prints how to run it and suggests a database note saying when to use it, so the next session reaches for the snippet instead of rewriting the query.
- If you have permission to create [stored functions](https://learn.microsoft.com/kusto/management/functions) in the database, prefer them: they're shared with everyone who queries it. Snippets are for when you can't create functions, or want reusable KQL that stays on your machine.

## Using kusto with AI agents

`kusto` is designed to be driven by AI coding agents (GitHub Copilot, Claude Code, Cursor, Codex, Gemini CLI, and others) as well as people. `kusto --help` and `kusto examples` include a short agent workflow:

1. `kusto context --format json` — offline overview of configured clusters, defaults, known databases, and saved notes. See [Context](#context-start-here).
2. `kusto notes list` (or `kusto notes`) for the index, and `kusto notes show --cluster <c> --database <d> [--table <t>]` — full text of the notes that apply, including global, cluster, and database notes.
3. `kusto table show <t>` — schema, plus that table's notes.
4. `kusto query "<kql>" --format json --no-explorer-url` — run the query. `--no-explorer-url` (or `KUSTO_EXPLORER_URL=off`) drops the Data Explorer link, which encodes the whole query (including `--use` snippets) and costs 1-2k characters per result, to save context.
5. `kusto notes add ...` — only after asking the user, save durable facts they shared (which tables to use, key columns, filters, gotchas), written as instructions for the next session, at the [scope](#saved-notes) that fits: `--global` for everything, `--cluster`, `--database` for facts about the whole database, or `--table` for one table. Reusable KQL preambles the user keeps pasting can be saved (again, after asking) as [snippets](#saved-kql-snippets) with `--kql --name <name> --description "..."` and reused with `kusto query --use <name>`; add a database note saying when to use the snippet.

### Hints for agents and people

After a successful command, `kusto` may print up to two hints to stderr (never stdout), prefixed with `kusto hint: `. They're computed from local state only (config, saved notes, and `hint-state.json`) and never contact a cluster.

| Hint | When | Shown at most |
|---|---|---|
| Notes available | `query`, `table list`, or `database show` against a database where saved notes apply that the command didn't print. For `query`, table notes count only when the table name appears as a whole word in the query text. Scopes you read (`notes show`, `notes list`, focused `kusto context`) or wrote (`notes add`/`update`) in the last 4 hours are skipped. | Once per 4 hours per database (and set of referenced tables) |
| Save notes | `query` that reads a table succeeds against a database with no database or table notes. Self-contained queries such as `print 1` don't trigger it. | Once per 24 hours per database |
| Run `kusto context` | An AI agent is detected and runs any command except `context`, `notes`, or `dashboard list --saved`, and `kusto context` hasn't run in the last 12 hours. | Once per 12 hours |
| Save dashboard | `dashboard show`, `export`, `update`, `open`, or `create` (without `--save`) targets a dashboard that isn't saved. Suggests a `kusto dashboard add` command with a name based on the title. | Once per 24 hours per dashboard |
| Test tile queries | `dashboard export` of a dashboard with Kusto data sources. Gives a `kusto query` command for each data source (up to two) and names any dashboard parameters you'll need to declare with `let`. | Once per 12 hours per dashboard |

`dashboard create` and `dashboard update` also check the definition against the bundled schema (versions 20 and 93) before sending it. If the check fails, a `kusto: warning:` line on stderr names the failing paths, but the write still goes ahead.

Hints are shown to people too. When an agent is detected (from the same environment variables the .NET SDK and Aspire CLI use), the wording is addressed to the agent and always tells it to ask the user before saving notes. Every hint includes a copy-pasteable command with resolved cluster and database names. Turn hints off with `KUSTO_HINTS=off` or `"hints": "off"` in `config.json` (see [Hints](#hints)).

## Global options

These options are available on all commands:

| Option | Values | Default | Description |
|---|---|---|---|
| `--format` | `human`, `json`, `markdown`, `md`, `csv` | `human` | Output format. `csv` is currently supported only for `query`. |
| `--log-level` | `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, `None` | not set | Enables console logging at the selected level (logs are always written to file). |
| `-h`, `--help` | n/a | n/a | Show help. |
| `--version` | n/a | n/a | Show version. |

## Experimental ADX dashboards

`kusto dashboard` manages Azure Public Cloud Azure Data Explorer dashboards using the unsupported API behind the ADX web app. The API can change without notice. It does not use Kusto cluster or database defaults. For remote commands, install Azure CLI and run `az login` as a user in the dashboard's tenant. Dashboard permissions still apply. Fabric dashboards, sovereign clouds, WAM, and non-user authentication are not supported.

```powershell
kusto dashboard add buildout https://dataexplorer.azure.com/dashboards/<id> --description "UI delay trends"
kusto dashboard list --format json
kusto dashboard list --saved
kusto dashboard show buildout --format json
kusto dashboard export buildout --output .\dashboard.json
kusto dashboard validate .\dashboard.json
kusto dashboard create .\dashboard.json --save buildout-copy --format json
kusto dashboard update buildout .\dashboard.json
kusto dashboard open buildout
kusto dashboard delete buildout-copy
kusto dashboard remove buildout
```

**Saved dashboards.** `dashboard add <name> <id-or-url>` checks the dashboard with ADX and saves its name, ID, title, and optional `--description` in `config.json`. After that, any command that takes a dashboard accepts the saved name, UUID, or `https://dataexplorer.azure.com/dashboards/<id>` link. `kusto context` lists saved dashboards offline, so agents can find them without IDs. `create --save <name>` saves a new dashboard as soon as it's created. `update` refreshes the saved title, `delete` also forgets the saved entry, and `remove` (alias `rm`) only forgets it locally.

`list` shows your ADX dashboard catalog with saved names, plus saved dashboards that aren't in the catalog (for example, ones shared by link). `list --saved` shows only saved dashboards and doesn't contact ADX. `show --format json` returns the service document; `export` emits the dashboard JSON on stdout unless `--output` is supplied (it won't overwrite a file). `validate`, `create`, and `update` accept `-` for stdin. Offline `validate` supports published schema versions 20 and 93; it doesn't run KQL, verify permissions, or check data-source connectivity. `create` ignores the input's dashboard ID and eTag and returns a new ID and link.

For updates, start from an export of the **target** dashboard. Keep its original `eTag` in the file, or pass the original revision via `--etag` if the file omits it. If another edit wins, export again and merge your changes before retrying. `delete` prompts for confirmation unless you pass `--force`.

## Command reference

| Command | Purpose | Arguments | Options |
|---|---|---|---|
| `examples` | Show usage examples, aliases, and quick-start commands. | none | global options |
| `context` | Offline, bounded overview of defaults, clusters, known databases, and saved notes. | none | `--cluster`, `--database`, `--max-chars`, global options |
| `update` | Check for and install a verified CLI update. | none | `--check`, `--pre-release`, `--stable-only`, `--dry-run`, `--skip-provenance-checks` |
| `completions script [<shell>]` | Generate completion for bash, zsh, fish, or PowerShell. | optional shell | `--command-name` |
| `config` | Show configuration or set the prerelease update preference. | none | `--set include_prerelease_updates=true\|false`, global options |
| `cluster list` | List configured clusters and defaults. | none | global options |
| `cluster show <cluster>` | Show details for one known cluster. | `cluster` (name or URL) | global options |
| `cluster add <name> <url>` | Add a cluster to local config. | `name`, `url` | `--use`, `--auth`, `--tenant`, `--account`, `--login`, global options |
| `cluster remove <cluster>` | Remove a known cluster and its default DB mapping. | `cluster` (name or URL) | global options |
| `cluster set-default <cluster>` | Set the default cluster. | `cluster` (name or URL) | global options |
| `cluster set-login <cluster> [<login>]` | Bind a saved cluster to a named login, or return it to default authentication. | `cluster` (name or URL), optional `login` | `--clear`, global options |
| `cluster login <cluster>` | Sign in to a WAM-configured cluster and store its sign-in record (Windows only), or sign in to the cluster's named login. | `cluster` (name or URL) | `--tenant`, `--account` (WAM only), global options |
| `cluster logout <cluster>` | Remove the stored sign-in for a WAM-configured cluster; the cluster stays configured. | `cluster` (name or URL) | global options |
| `auth list` | List named logins with account, tenant, cloud, sign-in state, and bound clusters. Alias: `ls`. | none | global options |
| `auth login <name>` | Create or refresh a named login by signing in (browser or device code). | `name` | `--tenant`, `--account`, `--cloud`, `--client-id`, `--device-code`, global options |
| `auth logout <name>` | Sign out of a login and remove its cached tokens (kept while another login uses the same account); the login and its cluster bindings are kept. | `name` | global options |
| `auth remove <name>` | Sign out of and delete a login that no cluster is bound to. Aliases: `rm`, `delete`. | `name` | global options |
| `database list` | List databases in a cluster. | none | `--cluster`, `--filter`, `--take`, global options |
| `database show <database>` | Show details for one database. | `database` | `--cluster`, global options |
| `database set-default <database>` | Set default database for a cluster. | `database` | `--cluster`, global options |
| `table [<table>]` | Manage offline table data at the root command level. | optional `table` | `--export-offline-data`, `--import-offline-data`, `--purge-offline-data`, `--clear-offline-data`, `--cluster`, `--database`, `--force`, global options |
| `table list` | List tables in a database. | none | `--cluster`, `--database`, `--filter`, `--take`, global options |
| `table show <table>` | Show table details, column schema, docstrings, and stored notes. | `table` | `--cluster`, `--database`, `--refresh-offline-data`, global options |
| `table notes [<table>]` | Table-scoped notes (compatibility alias for `notes`). | optional `table` | `--cluster`, `--database`, `--add`, `--id`, `--delete`, `--clear`, `--force`, global options |
| `notes list` | Bounded index of saved notes. Alias: `ls`. Bare `kusto notes` runs it. | none | `--cluster`, `--database`, `--table`, `--global`, `--search`, `--take`, `--exact-scope`, `--full`, `--kql`, global options |
| `notes show [<ref>]` | Full text of one note, or of a scope including inherited notes. | optional `ref` | `--cluster`, `--database`, `--table`, `--global`, `--id`, `--no-inherited`, global options |
| `notes add [<text\|->]` | Save a note or named KQL snippet to an explicit scope. | optional `text` | `--file`, `--kql`, `--name`, `--description`, `--cluster`, `--database`, `--table`, `--global`, global options |
| `notes update <ref> [<text\|->]` | Replace a note's text, or a snippet's description. Alias: `edit`. | `ref`, optional `text` | `--description`, global options |
| `notes delete <ref>` | Delete one note. Aliases: `rm`, `remove`. | `ref` | global options |
| `notes clear` | Clear a scope and everything under it, or every note. | none | `--cluster`, `--database`, `--table`, `--global`, `--all`, `--force`, global options |
| `notes purge` | Remove notes for databases/tables that no longer exist. | none | `--cluster`, `--database`, `--force`, global options |
| `notes export <file>` / `notes import <file>` | Export notes to JSON, or merge notes from a notes export, offline-data export, or migration backup. | `file` | global options |
| `query [<query>]` | Run KQL from inline text, file, or stdin. | optional `query` | `--file`, `--cluster`, `--database`, `--use`, `--timeout`, `--chart`, `--output-chart`, `--output-chart-width`, `--output-chart-height`, `--show-stats`, global options |

## Command-specific option details

| Option | Commands | Description |
|---|---|---|
| `--cluster <name\|url\|host>` | `database *`, `table *`, `query`, `notes *`, `context` | Cluster to use: saved name, URL, host, or short name (see [Cluster references](#cluster-references)). If omitted, the default cluster is used (except for `notes` reads and `context`). |
| `--cluster`, `--database` | `context` | Focus the overview on a cluster and/or database. Defaults are never applied as focus. |
| `--max-chars <int>` | `context` | Maximum characters of rendered output (default 4000, minimum 1000). |
| `--database <database>` | `table *`, `query` | Database to use. Alias: `--db`. If omitted, default DB for selected cluster is used. |
| `--filter <value>` | `database list`, `table list` | Name filter. Supports contains/startswith/endswith semantics using anchors (see below). |
| `--take <int>` | `database list`, `table list` | Limits number of rows returned. Alias: `--limit`. Must be a positive integer. |
| `--refresh-offline-data` | `table show` | Force a live schema refresh and update the local offline table data. Alias: `-r`. |
| `--add <note>` | `table notes <table>` | Add a note for the specified table. Alias: `-a`. |
| `--id <int>` | `table notes <table>` | Show a specific note by its sequential ID. |
| `--delete <int>` | `table notes <table>` | Delete a specific note by its sequential ID. Alias: `-d`. |
| `--clear` | `table notes`, `table [<table>]` | Clear table notes or clear offline table data, depending on the command context. Alias: `-c`. |
| `--export-offline-data <path>` | `table` | Export all offline table data to JSON. |
| `--import-offline-data <path>` | `table` | Import offline table data from JSON. |
| `--purge-offline-data` | `table` | Remove offline data for tables that no longer exist. Alias: `-p`. |
| `--clear-offline-data` | `table [<table>]` | Clear offline data for one table or for all tables. Alias: `-c`. |
| `--force` | destructive `table` / `table notes` / `notes clear` / `notes purge` actions | Skip the confirmation prompt when clearing or purging. Alias: `-f`. |
| `--force` | `dashboard delete` | Skip the dashboard deletion confirmation prompt. Alias: `-f`. |
| `--use` | `cluster add` | Also set the added cluster as the active/default cluster. |
| `--auth <default\|wam\|login>` | `cluster add` | Authentication mode for the cluster. Default is `default` (`DefaultAzureCredential`, for example `az login`). `wam` uses Windows broker sign-in and requires `--tenant` and `--account`. `login` uses a named login and requires `--login`. |
| `--login <name>` | `cluster add` | Named login (from `auth login`) the cluster uses. Implies `--auth login`. |
| `--tenant <tenantId>` | `cluster add`, `cluster login` | Entra tenant GUID to authenticate against. Required with `--auth wam`; on `cluster login` it sets/updates the saved tenant. |
| `--tenant <tenant>` | `auth login` | Tenant GUID, tenant domain, or `organizations` (home tenant, the default for new logins). Use the resource tenant for guest access. |
| `--account <user@domain>` | `cluster add`, `cluster login` | Work account UPN that sign-in is bound to. Required with `--auth wam`; on `cluster login` it sets/updates the saved account. |
| `--account <user@domain>` | `auth login` | Account to sign in as; used as the sign-in hint and enforced on later sign-ins to the login. |
| `--cloud <public\|usgovernment\|china>` | `auth login` | Azure cloud for the login. Default: `public`. |
| `--device-code` | `auth login` | Sign in with a device code instead of a browser. |
| `--client-id <guid\|default>` | `auth login` | Public client ID to sign in with, saved with the login. `default` clears it (falls back to `KUSTO_LOGIN_CLIENT_ID`, else Azure CLI's client ID). |
| `--clear` | `cluster set-login` | Return a cluster to default authentication. |
| `--file <path>` | `query` | Read query text from file. Append `:<start>-<end>` to read an inclusive 1-based line range. Alias: `-f`. Cannot be combined with inline query argument. |
| `--use <name[,name]>` | `query` | Prepend saved [KQL snippets](#saved-kql-snippets) resolved from the query's table, database, cluster, then global notes. Repeatable. Unknown names fail before the query is sent. |
| `--kql`, `--name <name>` | `notes add` | Save a named KQL snippet for `query --use`. `--kql` on `notes list` lists only snippets. |
| `--description <text>` | `notes add --kql`, `notes update` | One line saying what a KQL snippet produces and when to use it. Without it, a leading `//` comment in the snippet is used. |
| `--timeout <duration>` | `query` | Server and client timeout for the query, such as `90s`, `10m`, `1h`, or `00:10:00` (max `1h`). Default: Kusto's 4-minute limit. |
| `--no-explorer-url` | `query` | Omit the Data Explorer link (`webExplorerUrl` in JSON, `Open in Web Explorer` in human/markdown) from every format. It encodes the whole query, so dropping it saves context for AI agents. Same as setting `KUSTO_EXPLORER_URL=off`. |
| `--file <path>` | `notes add` | Read the note or snippet text from a file. Alias: `-f`. |
| `--chart` | `query` | Render compatible query results as a chart for `human` or `markdown` output. Not supported with `json` or `csv`. |
| `--output-chart <path>` | `query` | Write the rendered chart as a PNG to the given path. Works with any `--format`. For `human`/`markdown`/`json` the raw tabular data is suppressed and a chart-written confirmation is emitted on stdout. For `csv` the CSV stream stays on stdout and the chart-written confirmation goes to stderr. Path must end in `.png`. Parent directories are created automatically. |
| `--output-chart-width <pixels>` | `query` | PNG width in pixels for `--output-chart`. Default: `1200`. Range: 200–8192. Requires `--output-chart`. |
| `--output-chart-height <pixels>` | `query` | PNG height in pixels for `--output-chart`. Default: `675`. Range: 200–8192. Requires `--output-chart`. |
| `--show-stats` | `query` | Include query execution statistics when Kusto returns them. Not supported with `csv`. |

## Optional aliases

Canonical command names are used in the examples above. These aliases are still available when you want shorter forms:

| Canonical | Aliases |
|---|---|
| `examples` | `example`, `aliases` |
| `cluster` | `clusters` |
| `database` | `databases`, `db` |
| `table` | `tables` |
| `notes` | `note` |
| `query` | `run`, `exec` |
| `list` | `ls` |
| `show` | `get` (`table show` also supports `schema`) |
| `remove` | `rm`, `delete` |
| `notes delete` | `rm`, `remove` |
| `notes update` | `edit` |
| `set-default` | `use` |
| `--database` | `--db` |
| `--take` | `--limit` |
| `--refresh-offline-data` | `-r` |
| `--add` | `-a` |
| `--delete` | `-d` |
| `--clear`, `--clear-offline-data` | `-c` |
| `--purge-offline-data` | `-p` |
| `--file` | `-f` |
| `--force` | `-f` |

### `--filter` semantics

`--filter` is evaluated before request submission and translated to KQL safely:

- `value` -> `contains`
- `^prefix` -> `startswith`
- `suffix$` -> `endswith`
- `^exact$` -> both `startswith` and `endswith`

Invalid values are rejected locally (for example `^$`, empty/whitespace, or misplaced `^`/`$`) and no query is sent.

## Realistic examples

### Cluster commands

```powershell
# Add and inspect a cluster
kusto cluster add help https://help.kusto.windows.net/
kusto cluster show help
kusto cluster list

# Set and remove defaults/clusters
kusto cluster set-default help
kusto cluster remove help
```

### Database commands

```powershell
# List databases from default cluster
kusto database list

# List using explicit cluster and filter/take
kusto database list --cluster https://help.kusto.windows.net --filter "^Sam" --take 5
kusto database list --cluster https://help.kusto.windows.net --filter "ples$"

# Show one database
kusto database show Samples --cluster https://help.kusto.windows.net

# Set default DB for a cluster
kusto database set-default Samples --cluster https://help.kusto.windows.net
```

### Table commands

```powershell
# List tables using default DB for selected/default cluster
kusto table list --cluster https://help.kusto.windows.net --database Samples

# Filtered table listing
kusto table list --cluster https://help.kusto.windows.net --database Samples --filter "^Storm" --take 10

# Show a specific table schema/details
kusto table show StormEvents --cluster https://help.kusto.windows.net --database Samples

# Force a live refresh of the cached table details
kusto table show StormEvents --cluster https://help.kusto.windows.net --database Samples --refresh-offline-data

# Save, find, and read notes
kusto notes add --cluster help --database Samples --table StormEvents "Use this table for weather samples."
kusto notes add --global "Telemetry clusters require the corp VPN."
Get-Content .\gotchas.md | kusto notes add --cluster help --database Samples -
kusto notes list --search "weather"
kusto notes show --cluster help --database Samples --table StormEvents
kusto notes show help/Samples/StormEvents#1

# Save and use a reusable KQL snippet
kusto notes add --kql --name stormStates --cluster help --database Samples "let stormStates = StormEvents | distinct State;"
kusto query --use stormStates "stormStates | take 5" --cluster help --database Samples
# Edit, delete, or clean up notes
kusto notes update help/Samples/StormEvents#1 "Use StormEvents for US weather samples."
kusto notes delete help/Samples/StormEvents#1
kusto notes clear --cluster help --database Samples --force
kusto notes purge

# Export/import or clear offline data
kusto table --export-offline-data .\offline-table-data.json
kusto table --import-offline-data .\offline-table-data.json
kusto table StormEvents --cluster https://help.kusto.windows.net --database Samples --clear-offline-data --force
kusto table --purge-offline-data --force
```

### Query command

```powershell
# Inline query
kusto query "StormEvents | summarize Count=count() by State | top 10 by Count desc" --cluster https://help.kusto.windows.net --database Samples

# Query from file
kusto query --file .\queries\top-states.kql --cluster https://help.kusto.windows.net --database Samples

# Query a specific line range from a file containing multiple statements
kusto query --file .\queries\top-states.kql:12-15 --cluster https://help.kusto.windows.net --database Samples

# Query from stdin
@"
StormEvents
| where StartTime > ago(7d)
| take 20
"@ | kusto query - --cluster https://help.kusto.windows.net --database Samples

# Query with execution statistics when available
kusto query "StormEvents | summarize Count=count() by State" --cluster https://help.kusto.windows.net --database Samples --show-stats

# Render a terminal bar chart
kusto query "StormEvents | summarize Count=count() by State | top 5 by Count desc | render barchart" --cluster https://help.kusto.windows.net --database Samples --chart

# Render a terminal time series chart (`timechart` is an alias of `linechart`)
kusto query "StormEvents | summarize Count=count() by bin(StartTime, 1d) | render timechart" --cluster https://help.kusto.windows.net --database Samples --chart

# Emit Mermaid pie chart output in markdown
kusto query "StormEvents | summarize Count=count() by State | top 5 by Count desc | render piechart" --cluster https://help.kusto.windows.net --database Samples --format markdown --chart

# Save a column chart as a PNG (default 1200×675)
kusto query "StormEvents | summarize Count=count() by State | top 5 by Count desc | render columnchart" --cluster https://help.kusto.windows.net --database Samples --output-chart ./top-states.png

# Save a PNG and render in the terminal at the same time
kusto query "StormEvents | summarize Count=count() by State | top 5 by Count desc | render columnchart" --cluster https://help.kusto.windows.net --database Samples --chart --output-chart ./top-states.png

# Save a PNG at a custom size
kusto query "StormEvents | summarize Count=count() by State | top 5 by Count desc | render piechart" --cluster https://help.kusto.windows.net --database Samples --output-chart ./pie.png --output-chart-width 1600 --output-chart-height 900

# Save a PNG while still streaming results as CSV
kusto query "StormEvents | summarize Count=count() by State | top 5 by Count desc | render columnchart" --cluster https://help.kusto.windows.net --database Samples --format csv --output-chart ./top-states.png > top-states.csv

# Save a PNG while capturing results as JSON (chartOutputPath appears in the envelope)
kusto query "StormEvents | summarize Count=count() by State | top 5 by Count desc | render columnchart" --cluster https://help.kusto.windows.net --database Samples --format json --output-chart ./top-states.png

# Allow a long-running query up to 10 minutes (default: Kusto's 4-minute limit; at most 1h)
kusto query "StormEvents | summarize Count=count() by State, bin(StartTime, 1h)" --cluster help --database Samples --timeout 10m
```

- `--timeout <duration>` (`90s`, `10m`, `1h`, or `00:10:00`) sets Kusto's `servertimeout` request option and how long the CLI waits (plus a 30-second margin). Without it, the CLI waits for Kusto's default 4-minute limit. A timeout error says how to narrow the query or raise `--timeout`.
- `query` runs KQL queries only. Text that starts with a control command (such as `.show tables`) fails before anything is sent. When there's a direct equivalent, the error names the exact command for the resolved cluster and database: `.show tables | where TableName contains "x"` suggests `kusto table list --cluster <c> --database <d> --filter x` (`startswith`, `endswith`, and `==` map to the `^`/`$` [filter anchors](#--filter-semantics), and `take`/`limit` to `--take`), `.show databases` suggests `kusto database list`, and `.show table T [schema]` suggests `kusto table show T`. Otherwise it points to `kusto database list`, `kusto table list`, or `kusto table show`. This keeps `kusto query` read-only rather than routing commands to the management endpoint.

## Cluster references

Every `--cluster` option (and note refs) accepts, in this order:

1. A saved cluster name (`help`).
2. A cluster URL (`https://help.kusto.windows.net`).
3. The host of a saved cluster, or any Kusto host (`help.kusto.windows.net`, `help.westus.kusto.windows.net`, sovereign-cloud and proxy hosts).
4. As a last resort, a short name `x` or `x.region`, expanded to `https://x[.region].kusto.windows.net`.

So every cluster label the CLI prints (in `kusto context`, note refs, hints, and next steps) works as `--cluster`. Clusters that aren't saved use default authentication; save one with `kusto cluster add <name> <url>` to give it a name or WAM authentication.

## Output formats

```powershell
# Human-friendly terminal rendering
kusto table list --cluster https://help.kusto.windows.net --database Samples --format human

# JSON for scripts/tools
kusto database list --cluster https://help.kusto.windows.net --format json

# Markdown for docs/issues
kusto query "StormEvents | take 3" --cluster https://help.kusto.windows.net --database Samples --format markdown

# CSV for redirecting query results
kusto query "StormEvents | summarize EventCount = count() by State | top 10 by EventCount desc" --cluster https://help.kusto.windows.net --database Samples --format csv > top-states.csv
```

Human and markdown output show a short `Open in Web Explorer` link when available instead of printing the raw `webExplorerUrl`; JSON output still includes `webExplorerUrl`, and `--show-stats` adds `statistics`. `--no-explorer-url` (or `KUSTO_EXPLORER_URL=off`) omits the link from every format. CSV output is query-only and writes just the tabular result data to stdout, so `--chart` and `--show-stats` are rejected with `--format csv`.

Kusto can report an execution failure after returning `200 OK` and some rows.
The CLI rejects completion errors, cancellation, inline error rows, and failure
records in query-status tables instead of returning partial results as success.
These checks apply regardless of `--show-stats`. The error keeps Kusto's reason
as one line (no stack trace): server timeouts point to `--timeout` and narrowing
the query, and query limits (such as `E_QUERY_RESULT_SET_TOO_LARGE` or memory
limits) point to `summarize`, `take`, or a narrower range. Any results from a
failed request must not be used.

## Logging

- Log file path (default): `%TEMP%\kusto\kusto.log`
- Use `--log-level` to emit console logs in addition to file logs.

```powershell
kusto query "StormEvents | take 1" --cluster https://help.kusto.windows.net --database Samples --log-level Information
```

## Telemetry

`kusto` has two independent kinds of telemetry, both built on OpenTelemetry. See [PRIVACY.md](PRIVACY.md) for exactly what's collected, where it's stored, and how it's handled.

### Usage telemetry

Official builds send basic usage data to the maintainer's Azure Application Insights to help improve the CLI: the command name (never its arguments, queries, results, or cluster/database names), its outcome category, the CLI version and channel, the OS and architecture, a detected AI agent name, whether you appear to use a Microsoft corporate account, and random tracking and session IDs. Builds without an embedded connection string, including local and pull-request builds, never collect it: they don't create a tracking ID or write anything to the telemetry queue.

Usage telemetry is on by default. To opt out, set either environment variable to `1` or `true` (case-insensitive; `yes` and `on` also work). Opting out also deletes queued usage data on the next command:

```powershell
$env:KUSTO_CLI_TELEMETRY_OPT_OUT = "1"   # or "true"; $env:DO_NOT_TRACK accepts the same values
```

- The first tracked command in a Kusto profile prints a notice to stderr and records nothing. The notice isn't shown again once the `telemetry-id` file exists.
- Commands never send usage data themselves. They write one small event file to `telemetry/pending/` in the Kusto profile directory, and when a send is due they start a hidden background `kusto _telemetry send --background` process without waiting for it. Only one sender runs at a time, it gives up after about 30 seconds, and by default sends happen at most once an hour. Queued events are kept until accepted, for about two days. The queue holds at most 1,000 events; when it's full, the oldest 100 are dropped unsent to make room for new ones.
- Help, `--version`, parse errors, `completions`, background update checks, and internal maintenance commands aren't tracked.
- `kusto _telemetry status` shows whether usage telemetry is on, the tracking ID, the queue size, and the last send attempt. `kusto _telemetry send` sends queued events immediately. `KUSTO_CLI_TELEMETRY_SEND_INTERVAL_MINUTES` overrides the send interval, which is useful for testing.

### Developer telemetry (OpenTelemetry)

To diagnose the CLI, export its traces, metrics, and logs with the standard OTLP environment variables, for example to a local [Aspire dashboard](https://aspire.dev/dashboard/standalone/):

```powershell
# Start a standalone dashboard; it prints its login URL and OTLP endpoints (gRPC 4317, HTTP 4318).
aspire dashboard run

# In another terminal:
$env:OTEL_EXPORTER_OTLP_ENDPOINT = "http://localhost:4317"
kusto query "StormEvents | take 5" --cluster help --database Samples

# Inspect the results in the dashboard UI, or from the terminal:
aspire otel traces --dashboard-url "<dashboard login URL>"
aspire otel logs --dashboard-url "<dashboard login URL>"
```

Without the Aspire CLI, run the dashboard container instead: `docker run --rm -it -p 18888:18888 -p 4317:18889 mcr.microsoft.com/dotnet/aspire-dashboard:latest`.

- Developer telemetry is off unless `OTEL_EXPORTER_OTLP_ENDPOINT` or a signal-specific `OTEL_EXPORTER_OTLP_{TRACES|METRICS|LOGS}_ENDPOINT` is set. Only the configured signals are exported. `OTEL_SDK_DISABLED=true` or `OTEL_{TRACES|METRICS|LOGS}_EXPORTER=none` turns signals off, and the other standard variables (protocol, headers, `OTEL_SERVICE_NAME`, `OTEL_RESOURCE_ATTRIBUTES`) apply. The default service name is `kusto-cli`.
- All runs report as one `kusto-cli` service without a `service.instance.id`, so dashboards show them as a single source (set `OTEL_RESOURCE_ATTRIBUTES=service.instance.id=<id>` to tell sources apart). Background update checks inherit the variables and export their own `kusto update` trace.
- Traces have a root `kusto <command>` span with child spans for Kusto requests, token acquisition, schema cache lookups, dashboard requests, and update checks, plus HTTP client and Azure SDK spans. Set `TRACEPARENT` (and optionally `TRACESTATE`) to make the command join an existing trace.
- Successful commands that sign in with the default Azure credential can show as errors in trace lists: off Azure, its managed identity check fails fast (`GET 169.254.169.254`) before it falls back to developer credentials such as the Azure CLI. Set `AZURE_TOKEN_CREDENTIALS=dev` to skip that check.
- Metrics include `kusto.cli.command.duration`, `kusto.cli.request.duration`, `kusto.cli.auth.token.duration`, and `kusto.cli.schema_cache.lookups`, plus .NET HTTP and runtime metrics (the HTTP metrics also count the exporter's own requests to your OTLP endpoint). Logs include the messages written to the log file.
- Kusto request spans carry the full query or command text as `db.query.text`. When logs are exported, each Kusto and dashboard request also logs its request and response bodies as Debug entries correlated with the request span (`kusto.http.request.body` / `kusto.http.response.body` attributes, the first 256 KiB of each). These entries are exported regardless of `--log-level` and are never written to the log file or stderr. Response bodies contain query results, so only export to an endpoint you trust.
- Developer telemetry never includes tokens or the usage telemetry IDs. It's independent of the usage telemetry opt-out.

## Installer scripts

The repository publishes signed and attested installer candidates as immutable snapshots. The protected `install-scripts` branch serves the promoted installer at `https://kusto.damianedwards.dev/install.ps1`.

Example usage:

```powershell
# Stable (default)
irm https://kusto.damianedwards.dev/install.ps1 | iex

# Include prereleases
& ([scriptblock]::Create((irm 'https://kusto.damianedwards.dev/install.ps1'))) -Quality PreRelease

# Development build (unsigned assets): prompts for confirmation unless -Force is supplied
& ([scriptblock]::Create((irm 'https://kusto.damianedwards.dev/install.ps1'))) -Quality Dev -Force

# Install to a custom location without modifying PATH
& ([scriptblock]::Create((irm 'https://kusto.damianedwards.dev/install.ps1'))) -TargetPath 'C:\tools\kusto\bin' -UpdatePath:$false
```

```bash
# Stable (default)
curl -fsSL https://raw.githubusercontent.com/DamianEdwards/kusto-cli/install-scripts/install.sh | bash

# Include official prereleases
curl -fsSL https://raw.githubusercontent.com/DamianEdwards/kusto-cli/install-scripts/install.sh |
  bash -s -- --quality PreRelease

# Install to a custom location without modifying a shell profile
curl -fsSL https://raw.githubusercontent.com/DamianEdwards/kusto-cli/install-scripts/install.sh |
  bash -s -- --target-path "$HOME/bin" --no-update-path
```

Installer behavior:

- Script paths in this repo: `scripts/install/install-kusto-cli.ps1` and `scripts/install/install-kusto-cli.sh`
- Supports `-Quality Dev|PreRelease|Stable` (default: `Stable`)
- Supports a target path (default: `%USERPROFILE%\.kusto\bin` or `~/.kusto/bin`)
- Supports `-UpdatePath` (default: `true`)
- Prints concise progress messages by default during download, verification, and install
- Supports `-Verbose` for opt-in download and provenance diagnostics
- Selects the highest matching semantic version instead of relying on GitHub API order
- Treats `Stable` as strictly stable; prereleases require explicit opt-in
- Always verifies archive SHA256 and release metadata, including development builds
- Requires tag-bound GitHub artifact attestations before extracting official archives on every platform
- On Windows, also requires Authenticode for every `.exe` and `.dll`, and rejects payload files other than those binaries, root `LICENSE`, `.md`, and `.json`. The PowerShell installer downloads a hash-pinned verifier; no additional tools are needed.
- Installs the complete payload transactionally and updates PATH plus shell completion setup

## Self-update and completions

```powershell
kusto update --check
kusto update
kusto update --pre-release
kusto update --stable-only
kusto update --dry-run

kusto config --set include_prerelease_updates=true
kusto completions script pwsh
```

Stable installations consider stable updates by default. Official prerelease installations can advance to newer official prereleases or RTM, and development builds can advance to any newer channel. Set `KUSTO_DISABLE_SELF_UPDATES=1` to disable update checks. `KUSTO_UPDATE_REPOSITORY` overrides the GitHub repository; `KUSTO_UPDATE_SOURCE` points to a local release bundle for testing. Updating to an official build from a trusted local source requires explicit `--skip-provenance-checks`, but checksum and metadata verification still run.

Normal commands launch a silent background update check at most once every six hours (30 minutes after a check fails), without waiting for the network. When a newer version is known, a reminder with the version and update command is written to stderr after command output (yellow in interactive terminals); stdout remains unchanged for scripts. A newly discovered update may first be announced on the next command. Help, version, completions, internal diagnostics, and commands run through `dotnet` do not launch checks.

The check cache is the `update-check` file in the Kusto profile directory (`KUSTO_HOME`, the directory containing `KUSTO_CONFIG_PATH`, or `~/.kusto`). Its last-write time tracks check attempts and its contents hold the newer version, if any. Concurrent checks use a separate, non-blocking lock; cache access failures never fail normal commands. Failed or interrupted checks retain a previously discovered version and are retried after 30 minutes. Explicit `kusto update --check` bypasses the throttle and refreshes the cache; successful installation resets it. Installation/recovery state is stored separately.

Updates validate the complete extracted payload before installation. Windows replacement runs in a detached helper after the active process exits; Unix replacement runs as a transactional file swap. Both retain a backup until the new binary passes the packaged `_diag chart-self-test` startup check, then remove it. Failed swaps restore the prior payload. On Windows, the update helper and the installer rename installed files into the backup instead of overwriting or deleting them, so files that another process is running or has loaded don't block the update; those files stay in the backup until a later update or install removes it. An installation that never finishes (for example because the machine restarted) stops blocking new updates after 10 minutes.

Because `kusto update` exits before the Windows helper runs, it can only say that the update is staged. The helper records its outcome in `update-result.json` in the Kusto profile directory. If the install failed, the next command prints the reason to stderr once, names the file that couldn't be replaced when that was the cause, and says the previous version is still installed and how to retry. Nothing retries automatically: run `kusto update` again. A successful install reports nothing.

### Manually verify Windows provenance checks

The installer's Windows provenance logic has two supporting scripts:

- `scripts/Verify-WindowsBinaryIssuer.ps1` reuses the installer's trust helpers and verifies signature validity, certificate-chain/timestamp validity, and the installer's configured immediate-issuer and parent-issuer thumbprints.
- `scripts/Test-InstallerProvenance.ps1` stages positive and negative scenarios so you can make the trust checks fail on demand and inspect them with `-Verbose`.

Use a signed `kusto.exe` from a release when you want to validate the installer's actual expected subject and issuer-thumbprint configuration, including parent-intermediate fallback:

```powershell
pwsh .\scripts\Verify-WindowsBinaryIssuer.ps1 -BinaryPath .\artifacts\signed\kusto.exe -Verbose
pwsh .\scripts\Test-InstallerProvenance.ps1 -Scenario InstallerDefaults -BinaryPath .\artifacts\signed\kusto.exe -Verbose
```

To create an unsigned local Windows bundle that exercises the checksum, metadata, and unsigned-binary failure paths:

```powershell
Remove-Item .\artifacts\local-release, .\artifacts\local-bundle -Recurse -Force -ErrorAction SilentlyContinue
pwsh .\scripts\Publish-NativeAsset.ps1 -RuntimeIdentifier win-x64 -Version 0.1.0-local -ArtifactsDirectory .\artifacts\local-release
Get-ChildItem .\artifacts\local-release
dotnet .\scripts\merge-release-bundle.cs -- --input-directory .\artifacts\local-release --output-directory .\artifacts\local-bundle --release-version 0.1.0-local
Get-ChildItem .\artifacts\local-bundle
Expand-Archive -Path .\artifacts\local-bundle\kusto-win-x64.zip -DestinationPath .\artifacts\local-bundle\extract -Force
```

After `Publish-NativeAsset`, `.\artifacts\local-release` should contain `kusto-win-x64.zip`, `kusto-win-x64.zip.sha256`, and `kusto-win-x64.json`.

After `merge-release-bundle.cs`, `.\artifacts\local-bundle` should contain `kusto-win-x64.zip`, `checksums.txt`, and `release-metadata.json`. An `extract` directory on its own is just a previous expansion target; it does not mean the bundle zip was created.

Then run the staged failure scenarios:

```powershell
pwsh .\scripts\Test-InstallerProvenance.ps1 -Scenario UnsignedBinary -BinaryPath .\artifacts\local-bundle\extract\kusto.exe -Verbose
pwsh .\scripts\Test-InstallerProvenance.ps1 -Scenario ChecksumMismatch -ArchivePath .\artifacts\local-bundle\kusto-win-x64.zip -ChecksumsPath .\artifacts\local-bundle\checksums.txt -Verbose
pwsh .\scripts\Test-InstallerProvenance.ps1 -Scenario MetadataMismatch -ArchivePath .\artifacts\local-bundle\kusto-win-x64.zip -ChecksumsPath .\artifacts\local-bundle\checksums.txt -ReleaseMetadataPath .\artifacts\local-bundle\release-metadata.json -Verbose
```

For generic signature-path exercises, you can use any signed Windows executable. For example, `pwsh.exe` is convenient for validating the positive path and forced subject/thumbprint/signature failures:

```powershell
$pwshPath = (Get-Command pwsh).Source
pwsh .\scripts\Test-InstallerProvenance.ps1 -Scenario GoodBinary -BinaryPath $pwshPath -Verbose
pwsh .\scripts\Test-InstallerProvenance.ps1 -Scenario TamperedBinary -BinaryPath $pwshPath -Verbose
pwsh .\scripts\Test-InstallerProvenance.ps1 -Scenario WrongSubject -BinaryPath $pwshPath -Verbose
pwsh .\scripts\Test-InstallerProvenance.ps1 -Scenario WrongIssuer -BinaryPath $pwshPath -Verbose
```

Expected outcomes by scenario:

- `InstallerDefaults` succeeds only when the binary matches the installer's configured signer subject and either a configured immediate issuer thumbprint or, when needed, a configured parent intermediate issuer thumbprint. Root certificates are never used for fallback.
- `GoodBinary` succeeds for a valid signed Windows executable when the expected values are taken from that binary.
- `UnsignedBinary` fails with an Authenticode signature validation error.
- `TamperedBinary` fails with an Authenticode signature validation error after a single-byte mutation invalidates the signature.
- `WrongSubject` fails with a signer-subject mismatch.
- `WrongIssuer` fails when neither the immediate issuer nor the parent intermediate issuer matches the configured allow-lists.
- `ChecksumMismatch` fails with a `SHA256 mismatch` error.
- `MetadataMismatch` fails because `release-metadata.json` no longer matches `checksums.txt`.

The harder timestamp or certificate-chain failure cases still need a lab-signed binary or another controlled fixture, but the verbose output from these scripts shows the exact signer, immediate issuer, parent issuer fallback candidate, timestamp, chain elements, thumbprints, and whether parent-intermediate fallback was attempted.

## Build and test

```powershell
dotnet build kusto.slnx
dotnet test kusto.slnx
```

## CI and release workflow

The release system is split into narrowly scoped workflows:

- `pr.yml` validates scripts, restore/build/test behavior, NativeAOT, and packaged runtime behavior.
- `ci.yml` runs on main pushes or manual dispatch, calculates versions, publishes six development and six promotable archives, creates a versioned development prerelease, and advances `release-state`.
- `bump-version.yml` moves the release state between `pre`, `rc`, and `rtm`.
- **Start App Release** (`publish-release.yml`) is the normal manual entry point for an app release. It validates a successful `main` CI run, creates its annotated version tag, and dispatches finalization.
- **Finalize App Release** (`release.yml`) runs automatically after **Start App Release**. It promotes the exact prebuilt bundle without rebuilding, requires production approval, signs every Windows executable payload, attests final archives, publishes generated release notes, and advances release state. Run it manually only to recover a failed dispatch after the release tag was created.
- **Start Install Script Release** (`install-scripts.yml`) signs the Windows installer and creates an immutable candidate tag without updating the public branch.
- **Finalize Install Script Release** (`attest-install-scripts.yml`) runs automatically after **Start Install Script Release**. It attests the immutable installer snapshot and publishes its non-latest release. Run it manually only to recover a failed dispatch on the generated snapshot tag.
- **Promote Tested Install Scripts** (`promote-install-scripts.yml`) verifies the tested snapshot and advances the protected `install-scripts` branch without rebuilding.
- `releases-cleanup.yml` retains a configurable number of development and installer snapshots.

Mutable version state lives in `version-state.json` on the workflow-managed `release-state` branch. Release-state writers share one concurrency group.

Official builds embed the Application Insights connection string for [usage telemetry](#usage-telemetry) from the `KUSTO_APPLICATIONINSIGHTS_CONNECTION_STRING` repository variable, which `ci.yml` passes only to the development and promotable publish steps. Pull-request and local builds don't set it, so they never collect usage telemetry. The build fails if the value isn't a connection string with an `InstrumentationKey` and an `https` `IngestionEndpoint`. The default send interval is 60 minutes; set the `KUSTO_TELEMETRY_SEND_INTERVAL_MINUTES` build property (at least 5) to change it.

See [Release, signing, provenance, and self-update](docs/release-and-provenance.md)
for the repository-specific architecture, trust model, setup, recovery, and
verification procedures.

### Typical maintainer flow

1. Open a pull request and let `pr.yml` validate restore/build/test behavior.
2. Merge to `main`, which lets `ci.yml` calculate versions, publish native assets, create a versioned development prerelease, and update `release-state`.
3. When you want to move between `pre`, `rc`, or `rtm`, run `bump-version.yml`.
4. Run **Start App Release** (`publish-release.yml`) for the successful CI run to tag and promote its already-built official bundle.
5. Approve the `production` deployment. The release workflow signs, attests, and publishes the exact tagged bundle.
6. Run **Start Install Script Release** (`install-scripts.yml`) when installer source changes, then approve its signed immutable snapshot.

## Native release asset layout

CI publishes unsigned native assets for:

- `win-x64`
- `win-arm64`
- `linux-x64`
- `linux-arm64`
- `osx-x64`
- `osx-arm64`

Release assets are intentionally shaped for stable download URLs and easy platform-specific downloads:

- Windows: zip archives such as `kusto-win-x64.zip`
- Linux/macOS: tarballs such as `kusto-linux-x64.tar.gz`
- Archive contents: `kusto[.exe]`, required SkiaSharp/HarfBuzzSharp native sidecars (plus the MSAL runtime where the platform has one, and Hex1b's terminal interop library on Linux/macOS), license/notices, and `payload-manifest.json`
- Debug symbols: published separately as `kusto-<rid>-symbols.zip` (Windows `.pdb`) or `kusto-<rid>-symbols.tar.gz` (Linux `.dbg`, macOS `.dSYM` bundle), so installs don't carry them
- Bundles always include `checksums.txt` and `release-metadata.json`
- `release.yml` signs every Windows executable payload, regenerates hashes/metadata, and attests all final archives (including the symbol archives) before publishing

If you want to generate the same release-shaped outputs locally, use the helper scripts instead of calling `dotnet publish` directly:

```powershell
pwsh .\scripts\Publish-NativeAsset.ps1 -RuntimeIdentifier win-x64 -Version 0.1.0 -ArtifactsDirectory .\artifacts\local-release
dotnet .\scripts\merge-release-bundle.cs -- --input-directory .\artifacts\local-release --output-directory .\artifacts\local-bundle --release-version 0.1.0
```

## NativeAOT prerequisites

Building from source requires the .NET 11 SDK. NativeAOT publishing also needs platform-specific native toolchains:

- Windows: Visual Studio C++ tools / Desktop development with C++ (ARM64 publishing also needs ARM64 C++ tools)
- Linux ARM64 cross-publish on Ubuntu: `clang`, `llvm`, `binutils-aarch64-linux-gnu`, `gcc-aarch64-linux-gnu`, and `zlib1g-dev:arm64`
- macOS: Xcode command line tools

The GitHub workflows install or configure the required toolchains for CI. When publishing locally, make sure the NativeAOT prerequisites for your target runtime are available first.

## Run from source

```powershell
.\kusto.cmd query "StormEvents | take 5" --cluster https://help.kusto.windows.net --database Samples
```

## Publish the native executable locally

Windows:

```powershell
dotnet publish .\src\Kusto.Cli\ --os win [--arch <arch>]
```

macOS:

```bash
dotnet publish ./src/Kusto.Cli/ --os osx [--arch <arch>]
```

Linux:

```bash
dotnet publish ./src/Kusto.Cli/ --os linux [--arch <arch>]
```

`<arch>` can be `x64` or `arm64`. If omitted, the current machine's architecture is used.

## License

MIT
