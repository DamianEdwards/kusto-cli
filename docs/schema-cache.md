# Offline table data

`table show` uses on-disk offline table data by default. The CLI caches database schema snapshots, revalidates expired entries with `.show database ['<db>'] schema if_later_than "<version>" as json`.

That means the offline data currently covers:

- cached table schema details used by `table show`
- table-level docstrings
- column-level docstrings when Kusto returns them in the schema payload

Notes created with `kusto notes` (or `table notes`) are user data, not cache, and are stored separately (see [Saved notes](#saved-notes)). `table show` still echoes a table's notes.

## Defaults

- Default automatic schema caching: enabled
- Default cache paths:
  - Windows: `%LOCALAPPDATA%\kusto\schema-cache`
  - Linux: `$XDG_CACHE_HOME\kusto\schema-cache` or `~/.cache/kusto/schema-cache`
  - macOS: `~/Library/Caches/kusto/schema-cache`

## Environment overrides

- `KUSTO_SCHEMA_CACHE_ENABLED`
- `KUSTO_SCHEMA_CACHE_PATH`
- `KUSTO_SCHEMA_CACHE_TTL_SECONDS`

Set `KUSTO_SCHEMA_CACHE_ENABLED=false` or `"enabled": false` in `config.json` if you want to turn off automatic schema reuse for `table show`.

Manual offline-data operations still use the same on-disk location, and `table show --refresh-offline-data` can repopulate the cache on demand.

## Saved notes

Notes are stored in `notes.json` in the kusto home directory (`KUSTO_HOME`, else the directory of `KUSTO_CONFIG_PATH`, else `~/.kusto`). Set `KUSTO_NOTES_PATH` to use a different file. Deleting or clearing the schema cache never removes notes.

The notes file supports global, cluster, database, and table scopes, managed with `kusto notes` (see [Saved notes in the README](../README.md#saved-notes)); `table notes` manages table-scoped notes. Notes are numbered sequentially within each scope in list order, so IDs and refs can shift after a delete.

Several `kusto` processes can update notes at the same time: writes take a short-lived `notes.json.lock` file and replace `notes.json` atomically. On Windows the lock file is removed when the write finishes; on macOS and Linux it stays in place (it's empty), because deleting an advisory-lock file while other processes wait on it could let two writers hold "the" lock at once. If `notes.json` can't be read, kusto doesn't overwrite it; the next notes change moves it to `notes.json.corrupt-<timestamp>` and reports where it went.

### Upgrading from earlier versions

Earlier versions stored table notes inside schema-cache entries. The first time a command reads or writes notes, kusto moves those notes into `notes.json` automatically:

1. A backup of the legacy notes is written to `notes-migration-backup-<timestamp>.json` next to `notes.json` (in the offline-data export format, so `kusto table --import-offline-data <backup>` can restore it).
2. Notes are merged into `notes.json` without duplicating notes that are already there, and the migration is recorded in the file.
3. The notes are removed from the schema-cache entries, and kusto prints `kusto: Moved N table notes to <path>. A backup was saved to <backup path>.` once.

Limitations:

- Only the currently configured schema-cache directory (`KUSTO_SCHEMA_CACHE_PATH` / `schemaCache.path` / the default) is migrated. If you changed the cache path earlier, import an older export with `kusto notes import <file>` or `kusto table --import-offline-data <file>`.
- After migrating, older kusto versions no longer see your notes. Restore them from the backup file if you downgrade.

## Example: PowerShell

```powershell
# Override the default TTL for this shell
$env:KUSTO_SCHEMA_CACHE_TTL_SECONDS = "3600"

# First call populates the offline data
kusto table show StormEvents --cluster help --database Samples

# Add a note that will be echoed back in later `table show` output
kusto notes add --cluster help --database Samples --table StormEvents "Use this for weather samples."

# Force a live refresh of the schema/docstrings and overwrite the cached copy
kusto table show StormEvents --cluster help --database Samples --refresh-offline-data

# Export/import offline data and notes as JSON
kusto table --export-offline-data .\offline-table-data.json
kusto table --import-offline-data .\offline-table-data.json

# Purge or clear cached schema data (notes are kept)
kusto table --purge-offline-data --force
kusto table StormEvents --cluster help --database Samples --clear-offline-data --force
```

## Example: config.json

```json
{
  "clusters": [
    {
      "name": "help",
      "url": "https://help.kusto.windows.net"
    }
  ],
  "defaultClusterUrl": "https://help.kusto.windows.net",
  "defaultDatabases": {
    "https://help.kusto.windows.net": "Samples"
  },
  "schemaCache": {
    "ttlSeconds": 86400,
    "overrides": [
      {
        "clusterUrl": "https://help.kusto.windows.net",
        "database": "Samples",
        "ttlSeconds": 3600
      }
    ]
  }
}
```

## Notes on destructive operations

- `notes clear` and `table notes --clear` prompt before clearing notes unless `--force` is supplied. `notes purge` prompts with the list of database and table notes it will remove.
- `table <table> --clear-offline-data` prompts before removing cached schema data for that table unless `--force` is supplied. Notes for the table are kept.
- `table --clear-offline-data` prompts before removing all cached schema data unless `--force` is supplied. Notes are kept.
- `table --purge-offline-data` prompts before verifying cached tables against live clusters/databases unless `--force` is supplied. It removes cached schema for tables that no longer exist but doesn't remove notes.

## Export format

`table --export-offline-data` writes format version 2: `{ "formatVersion": 2, "entries": [ ...schema-only cache entries... ], "notes": { ...notes document... } }`. `table --import-offline-data` accepts version 2 and version 1 files (earlier exports and migration backups, where notes are embedded in each entry's `tableNotes`). Imported notes are merged into `notes.json`, skipping notes that already exist in the same scope. `kusto notes export` writes just the notes document, and `kusto notes import` accepts notes exports as well as both offline-data export versions.
