# Kusto CLI privacy policy

Last updated: December 21, 2026.

The Kusto CLI (`kusto`) is an independent, open-source command-line tool for Azure Data Explorer (Kusto),
maintained by Damian Edwards. It is not an official Azure Data Explorer product.

This policy describes what the CLI stores on your device, which services it contacts, and the basic usage
telemetry that official builds send to the maintainer.

## Information stored on your device

The CLI keeps its state in your Kusto profile directory: `KUSTO_HOME`, the directory containing
`KUSTO_CONFIG_PATH`, or `~/.kusto` (`%USERPROFILE%\.kusto` on Windows). It stores:

- `config.json`: saved clusters (names and URLs), default databases, saved dashboards (name, ID, title,
  and description), named logins (name, tenant, account, and cloud), and settings. WAM-configured clusters
  also store a tenant ID and work account name.
- `auth/`: WAM and named-login sign-in records, with SHA-256 file names. They don't contain tokens.
- `notes.json`: notes and KQL snippets you save.
- `hint-state.json`, `update-check`, and `update-state.json`: hint throttling and update state.
- `telemetry-id` and `telemetry/`: usage telemetry state, described [below](#usage-telemetry).

Tokens for named logins and WAM are kept in an OS-protected token cache (DPAPI on Windows, Keychain on
macOS, libsecret on Linux), never in these files. Cached table schemas are stored in your platform's cache
directory (for example `%LOCALAPPDATA%\kusto\schema-cache` on Windows), or where `KUSTO_SCHEMA_CACHE_PATH`
points. Logs are written to `kusto/kusto.log` in your temporary directory.

Apart from the token cache, these files aren't encrypted by the CLI. Their protection depends on your
operating-system account, device security, and any disk encryption you use.

## Network requests and third parties

The CLI communicates directly with:

- **The Kusto clusters you use**, to run queries and management commands. They receive your requests,
  including query text, and an access token.
- **Microsoft Entra ID**, through Azure Identity, Azure CLI, named logins (`kusto auth login`), or the
  Windows account broker (WAM), to obtain access tokens.
- **The Azure Data Explorer dashboards service** (`dashboards.kusto.windows.net`), only when you use the
  experimental `kusto dashboard` commands.
- **GitHub**, to check for, download, and verify updates. Normal commands start a silent background
  update check at most once every six hours; set `KUSTO_DISABLE_SELF_UPDATES=1` to turn this off.
- **Azure Application Insights**, for usage telemetry in official builds, as described below.

These services receive the information needed for each request and ordinary network information such
as your IP address. Microsoft's handling of information is governed by
[Microsoft's privacy statement](https://privacy.microsoft.com/privacystatement), and GitHub's by the
[GitHub privacy statement](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement).

The CLI doesn't send your queries, results, notes, configuration, or logs to the maintainer.

## Usage telemetry

Official builds (the ones published by this repository's CI) collect basic usage data to help the
maintainer understand adoption, platform coverage, and reliability. Builds without the maintainer's
Application Insights connection string, including local and pull-request builds, never collect, store, or
send it: they don't show the notice, create a tracking ID, or write anything to the telemetry queue.

Usage telemetry is on by default. To turn it off, set either environment variable:

```shell
KUSTO_CLI_TELEMETRY_OPT_OUT=1   # or true (case-insensitive), yes, on
DO_NOT_TRACK=1                  # accepts the same values
```

The first time a tracked command runs in a profile, the CLI prints a notice about usage telemetry to
stderr and records nothing for that run.

### What is collected

Each tracked command records one event containing only:

- the command name, such as `table list` (never its arguments, option values, queries, or names of
  clusters, databases, tables, or dashboards)
- the outcome: `success`, `user_error`, `service_error`, `auth_error`, `network_error`, `timeout`,
  `cancelled`, or `unexpected_error`
- the CLI version and release channel (`stable`, `prerelease`, or `dev`)
- the OS type and version, and the OS and process architectures
- the name of a detected AI coding agent (such as `copilot-cli` or `claude`), or `none`
- whether you appear to use a Microsoft corporate account (see below)
- a random tracking ID, a random session ID, a random event ID, the event time, and a schema version

The Application Insights exporter also adds the versions of .NET, OpenTelemetry, and the exporter.

**Never collected:** arguments or option values, KQL text, query results, cluster, database, table, or
dashboard names and URLs, note text, error messages or stack traces, file paths, user, machine, or host
names, tokens, tenant IDs, account names, or other token claims.

Help, `--version`, parse errors, `completions`, background update checks, and internal maintenance commands
aren't tracked.

### Tracking and session IDs

The tracking ID is a random value created on first use and stored in the `telemetry-id` file in your
Kusto profile. It isn't derived from your accounts, user name, machine, or hardware. Application
Insights uses it as an anonymous user ID to count users and measure retention. It identifies a Kusto
profile, not a person across devices. Delete the file to get a new ID.

The session ID is also random. It's replaced after 30 minutes without a tracked command, or after 24
hours, and Application Insights uses it to group commands into sessions.

### Microsoft corporate account

The CLI records whether the account you use appears to be a Microsoft corporate account. It works this
out locally from the home-tenant claims in access tokens the CLI already obtains for your Kusto and
dashboard requests: no extra sign-in, network request, or process is involved. It's omitted when
unknown. Only `true` or `false`, with the time it was observed, is stored (in `telemetry/classification`),
and only `true` or `false` is sent, never the tenant ID, account name, or other claims. Once `true` is
observed, it stays `true` for 30 days even if you also use other accounts. This is a heuristic about the
identity used with the CLI, not proof of employment.

### Local queue and sending

Commands never send usage telemetry themselves; they only write events to `telemetry/pending/` in
your Kusto profile. When a send is due, a command starts a hidden background `kusto _telemetry send`
process, which doesn't delay the command. Only one sender runs at a time, it gives up after about 30
seconds, and by default it runs at most once an hour.

The queue holds at most 1,000 events. When it's full, the oldest 100 events are discarded unsent to
make room for new ones. Events older than about two days are discarded unsent, and
events are deleted after they're accepted by Application Insights. Delivery is best effort; events may
be lost.

When you opt out, the next tracked command deletes the queue, the session ID, and the account
classification. The `telemetry-id` file is kept so that you don't see the first-run notice again if you
opt back in; delete it to remove the ID.

### Processing and retention

Events are sent to Azure Application Insights in Microsoft Azure, operated for the maintainer. Azure
receives ordinary network information such as your IP address; Application Insights uses it to derive
an approximate location (city, region, and country) and, by default, doesn't store the IP address
itself. Data is currently retained for 90 days. Opting out doesn't delete data that was already
received.

## Developer telemetry (OpenTelemetry)

Developer telemetry is a separate pipeline for diagnosing the CLI, for example with an
[Aspire dashboard](https://aspire.dev/dashboard/standalone/). It's off unless you set
`OTEL_EXPORTER_OTLP_ENDPOINT` or a signal-specific `OTEL_EXPORTER_OTLP_*_ENDPOINT` variable, and it
sends data only to the endpoint you configure.

It can include command and request timings, cluster host names, database names, HTTP request URLs
(without query strings), status codes, runtime and HTTP metrics, and the same technical log messages as
the log file, which can include error messages returned by Kusto. When traces are exported, it includes
the full text of every query and management command. When logs are exported, it includes the request
and response bodies of Kusto and dashboard requests (up to 256 KiB each), which contain query text, query
results, and dashboard definitions. It never includes access tokens or the usage telemetry IDs.

Whoever configures the endpoint controls where the data goes, who can access it, and how long it's
kept. Usage telemetry opt-out doesn't turn off developer telemetry you explicitly configured. Don't send
it to a destination you don't trust.

## Your choices and deletion

- Opt out of usage telemetry with `KUSTO_CLI_TELEMETRY_OPT_OUT=1` or `DO_NOT_TRACK=1`.
- Turn off update checks with `KUSTO_DISABLE_SELF_UPDATES=1`.
- To remove local state, delete your Kusto profile directory, the schema cache directory, and the log
  file. Uninstalling the CLI doesn't remove them.

## Support information you choose to share

GitHub issues are public. Don't post tokens, query results, or other sensitive information. For
questions about this policy or the CLI, open an issue in the
[project's issue tracker](https://github.com/DamianEdwards/kusto-cli/issues).

## Changes

This policy may be updated as the CLI changes. The version in this repository describes current data
handling.
