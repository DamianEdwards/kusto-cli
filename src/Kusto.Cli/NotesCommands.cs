using System.CommandLine;

namespace Kusto.Cli;

/// <summary>
/// Builds the top-level <c>kusto notes</c> command group.
/// </summary>
internal static class NotesCommands
{
    public static Command Create(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var notesCommand = new Command(
            "notes",
            "Read and save notes that persist across sessions: global, cluster, database, or table scoped. Notes can also be named KQL snippets that 'kusto query --use' prepends. With no subcommand, runs 'notes list'. Listings are bounded and support --format json. AI agents: read notes before querying; ask the user before saving new ones.");
        notesCommand.Aliases.Add("note");

        // Bare 'kusto notes' (optionally with list filters) runs 'notes list'.
        ConfigureListCommand(notesCommand, formatOption, logLevelOption);
        notesCommand.Add(BuildListCommand(formatOption, logLevelOption));
        notesCommand.Add(BuildShowCommand(formatOption, logLevelOption));
        notesCommand.Add(BuildAddCommand(formatOption, logLevelOption));
        notesCommand.Add(BuildUpdateCommand(formatOption, logLevelOption));
        notesCommand.Add(BuildDeleteCommand(formatOption, logLevelOption));
        notesCommand.Add(BuildClearCommand(formatOption, logLevelOption));
        notesCommand.Add(BuildPurgeCommand(formatOption, logLevelOption));
        notesCommand.Add(BuildExportCommand(formatOption, logLevelOption));
        notesCommand.Add(BuildImportCommand(formatOption, logLevelOption));
        return notesCommand;
    }

    private static Task<int> RunNotesAsync(
        ParseResult parseResult,
        Option<string> formatOption,
        Option<string?> logLevelOption,
        Func<CliRuntime, CancellationToken, Task<CliOutput>> action,
        CancellationToken cancellationToken)
    {
        return CliRunner.RunAsync(
            parseResult.GetRequiredValue(formatOption),
            parseResult.GetValue(logLevelOption),
            (runtime, ct) =>
            {
                runtime.Hints.SuppressContextHint();
                return action(runtime, ct);
            },
            cancellationToken);
    }

    private static Command BuildListCommand(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var command = new Command("list", "List saved notes and KQL snippets as a bounded index (ref, scope, summary). Never uses your default cluster or database; with no options lists every note.");
        command.Aliases.Add("ls");
        ConfigureListCommand(command, formatOption, logLevelOption);
        return command;
    }

    private static void ConfigureListCommand(Command command, Option<string> formatOption, Option<string?> logLevelOption)
    {
        var scopeOptions = new ScopeOptions(
            "Only notes for this cluster (saved name, URL, or host) and, unless --exact-scope, its databases and tables.",
            "Only notes for this database name and, unless --exact-scope, its tables.",
            "Only notes for this table name.",
            "Only global notes.");
        var searchOption = new Option<string?>("--search")
        {
            Description = "Case-insensitive search over note text and scope names. Space-separated terms must all match."
        };
        var takeOption = new Option<int>("--take")
        {
            Description = $"Maximum number of notes to return (default {NotesManager.DefaultListTake}). Alias: --limit.",
            DefaultValueFactory = _ => NotesManager.DefaultListTake
        };
        takeOption.Aliases.Add("--limit");
        var exactScopeOption = new Option<bool>("--exact-scope")
        {
            Description = "Only include notes saved on the narrowest scope given, not its databases or tables."
        };
        var fullOption = new Option<bool>("--full")
        {
            Description = "Include the full note text instead of a one-line summary."
        };
        var kqlOption = new Option<bool>("--kql")
        {
            Description = "Only list saved KQL snippets (used with 'kusto query --use <name>')."
        };

        scopeOptions.AddTo(command);
        command.Add(searchOption);
        command.Add(takeOption);
        command.Add(exactScopeOption);
        command.Add(fullOption);
        command.Add(kqlOption);
        command.SetAction((parseResult, cancellationToken) =>
        {
            var scope = scopeOptions.Read(parseResult);
            var search = parseResult.GetValue(searchOption);
            var take = parseResult.GetValue(takeOption);
            var exactScope = parseResult.GetValue(exactScopeOption);
            var full = parseResult.GetValue(fullOption);
            var kqlOnly = parseResult.GetValue(kqlOption);
            return RunNotesAsync(parseResult, formatOption, logLevelOption, async (runtime, ct) =>
            {
                var config = await runtime.ConfigStore.LoadAsync(ct);
                var clusterUrl = string.IsNullOrWhiteSpace(scope.Cluster) ? null : NoteReferences.ResolveClusterReference(config, scope.Cluster);
                return await runtime.NotesManager.ListAsync(
                    config,
                    new NotesListOptions(
                        clusterUrl,
                        NullIfBlank(scope.Database),
                        NullIfBlank(scope.Table),
                        scope.Global,
                        search,
                        take,
                        exactScope,
                        full,
                        kqlOnly),
                    ct);
            }, cancellationToken);
        });
    }

    private static Command BuildShowCommand(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var refArgument = new Argument<string?>("ref")
        {
            Description = "Note ref from 'kusto notes list', such as global#1 or help/Samples/StormEvents#2.",
            Arity = ArgumentArity.ZeroOrOne
        };
        var scopeOptions = new ScopeOptions(
            "Cluster (saved name, URL, or host). Defaults are never applied.",
            "Database name. Requires --cluster.",
            "Table name. Requires --cluster and --database.",
            "Show only global notes.");
        var idOption = new Option<int?>("--id")
        {
            Description = "Show one note from the exact scope by its number."
        };
        var noInheritedOption = new Option<bool>("--no-inherited")
        {
            Description = "Only show notes saved on the exact scope, not notes inherited from global, cluster, or database scopes."
        };

        var command = new Command("show", "Show full note text for a ref, or for a scope including notes inherited from its parent scopes (global, cluster, database). With no options shows global notes.");
        command.Aliases.Add("get");
        command.Add(refArgument);
        scopeOptions.AddTo(command);
        command.Add(idOption);
        command.Add(noInheritedOption);
        command.SetAction((parseResult, cancellationToken) =>
        {
            var reference = parseResult.GetValue(refArgument);
            var scope = scopeOptions.Read(parseResult);
            var id = parseResult.GetValue(idOption);
            var noInherited = parseResult.GetValue(noInheritedOption);
            return RunNotesAsync(parseResult, formatOption, logLevelOption, async (runtime, ct) =>
            {
                var config = await runtime.ConfigStore.LoadAsync(ct);
                if (!string.IsNullOrWhiteSpace(reference))
                {
                    if (scope.Any || id is not null)
                    {
                        throw new UserFacingException("A note ref can't be combined with --cluster, --database, --table, --global, or --id.");
                    }

                    var parsed = NoteReferences.Parse(config, reference);
                    return await runtime.NotesManager.ShowAsync(config, parsed.Scope, parsed.Id, includeInherited: false, ct);
                }

                var resolvedScope = ResolveReadScope(config, scope);
                return await runtime.NotesManager.ShowAsync(config, resolvedScope, id, includeInherited: !noInherited, ct);
            }, cancellationToken);
        });
        return command;
    }

    private static Command BuildAddCommand(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var textArgument = new Argument<string?>("text")
        {
            Description = "Note text, or '-' to read it from stdin. Keep the first line a short summary. Omit when using --file.",
            Arity = ArgumentArity.ZeroOrOne
        };
        var fileOption = new Option<string?>("--file")
        {
            Description = "Read the note text from this file instead. Alias: -f."
        };
        fileOption.Aliases.Add("-f");
        var kqlOption = new Option<bool>("--kql")
        {
            Description = "Save a named KQL snippet (reusable 'let' statements, each ending with ';') that 'kusto query --use <name>' prepends to queries. Requires --name."
        };
        var nameOption = new Option<string?>("--name")
        {
            Description = "Snippet name for --kql: a KQL identifier, unique within the scope, such as the name the snippet's 'let' defines."
        };
        var descriptionOption = new Option<string?>("--description")
        {
            Description = "For --kql: one line saying what the snippet produces and when to use it. Without it, a leading // comment in the snippet is used."
        };
        var scopeOptions = CreateWriteScopeOptions("Save");

        var command = new Command(
            "add",
            "Save a note, or with --kql --name a reusable KQL snippet. Choose the scope with --global, --cluster, --database, or --table (missing cluster/database fall back to your defaults). " +
            "Write notes as instructions for the next session (for example 'Prefer X over Y because ...'), and save facts that apply to the whole database at --database scope rather than on one table. " +
            NoteGuidance.Hygiene + " AI agents: ask the user before saving.");
        command.Add(textArgument);
        command.Add(fileOption);
        command.Add(kqlOption);
        command.Add(nameOption);
        command.Add(descriptionOption);
        scopeOptions.AddTo(command);
        command.SetAction((parseResult, cancellationToken) =>
        {
            var text = parseResult.GetValue(textArgument);
            var file = parseResult.GetValue(fileOption);
            var kql = parseResult.GetValue(kqlOption);
            var name = parseResult.GetValue(nameOption);
            var description = parseResult.GetValue(descriptionOption);
            var scope = scopeOptions.Read(parseResult);
            return RunNotesAsync(parseResult, formatOption, logLevelOption, async (runtime, ct) =>
            {
                if (!kql && name is not null)
                {
                    throw new UserFacingException("--name is only used with --kql. Pass --kql to save a named KQL snippet.");
                }

                if (!kql && description is not null)
                {
                    throw new UserFacingException("--description is only used with --kql. Put the description in the note text instead.");
                }

                if (kql)
                {
                    KqlSnippets.ValidateName(name);
                    KqlSnippets.ValidateDescription(description);
                }

                var config = await runtime.ConfigStore.LoadAsync(ct);
                var resolvedScope = ResolveWriteScope(
                    config,
                    runtime.ConnectionResolver,
                    scope,
                    "Specify --global, --cluster, --database, or --table to choose where the note is saved.");
                var noteText = await ResolveNoteTextAsync(text, file, Console.IsInputRedirected, Console.In, ct);
                return kql
                    ? await runtime.NotesManager.AddSnippetAsync(config, resolvedScope, name!, noteText, description, ct)
                    : await runtime.NotesManager.AddAsync(config, resolvedScope, noteText, ct);
            }, cancellationToken);
        });
        return command;
    }

    private static Command BuildUpdateCommand(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var refArgument = CreateRefArgument();
        var textArgument = new Argument<string?>("text")
        {
            Description = "Replacement note text, or '-' to read it from stdin. Optional when --description is given.",
            Arity = ArgumentArity.ZeroOrOne
        };
        var descriptionOption = new Option<string?>("--description")
        {
            Description = "For KQL snippets: replace the one-line description of what the snippet produces."
        };

        var command = new Command("update", "Replace the text of a note identified by its ref, or a KQL snippet's --description.")
        {
            refArgument,
            textArgument,
            descriptionOption
        };
        command.Aliases.Add("edit");
        command.SetAction((parseResult, cancellationToken) =>
        {
            var reference = parseResult.GetRequiredValue(refArgument);
            var text = parseResult.GetValue(textArgument);
            var description = parseResult.GetValue(descriptionOption);
            return RunNotesAsync(parseResult, formatOption, logLevelOption, async (runtime, ct) =>
            {
                var config = await runtime.ConfigStore.LoadAsync(ct);
                var parsed = NoteReferences.Parse(config, reference);
                var noteText = text is null ? null : await ResolveNoteTextAsync(text, Console.IsInputRedirected, Console.In, ct);
                return await runtime.NotesManager.UpdateAsync(config, parsed, noteText, description, ct);
            }, cancellationToken);
        });
        return command;
    }

    private static Command BuildDeleteCommand(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var refArgument = CreateRefArgument();
        var command = new Command("delete", "Delete one note by its ref. Later notes in the same scope are renumbered.")
        {
            refArgument
        };
        command.Aliases.Add("rm");
        command.Aliases.Add("remove");
        command.SetAction((parseResult, cancellationToken) =>
        {
            var reference = parseResult.GetRequiredValue(refArgument);
            return RunNotesAsync(parseResult, formatOption, logLevelOption, async (runtime, ct) =>
            {
                var config = await runtime.ConfigStore.LoadAsync(ct);
                return await runtime.NotesManager.DeleteAsync(config, NoteReferences.Parse(config, reference), ct);
            }, cancellationToken);
        });
        return command;
    }

    private static Command BuildClearCommand(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var scopeOptions = CreateWriteScopeOptions("Clear");
        var allOption = new Option<bool>("--all")
        {
            Description = "Clear every note in every scope."
        };
        var forceOption = CreateForceOption("Skip the confirmation prompt.");

        var command = new Command("clear", "Clear notes for a scope and everything under it (for example a database and its tables), or every note with --all. Prompts unless --force.");
        scopeOptions.AddTo(command);
        command.Add(allOption);
        command.Add(forceOption);
        command.SetAction((parseResult, cancellationToken) =>
        {
            var scope = scopeOptions.Read(parseResult);
            var all = parseResult.GetValue(allOption);
            var force = parseResult.GetValue(forceOption);
            return RunNotesAsync(parseResult, formatOption, logLevelOption, async (runtime, ct) =>
            {
                var config = await runtime.ConfigStore.LoadAsync(ct);
                if (all)
                {
                    if (scope.Any)
                    {
                        throw new UserFacingException("--all can't be combined with --global, --cluster, --database, or --table.");
                    }

                    return await runtime.NotesManager.ClearAsync(config, null, force, ct);
                }

                var resolvedScope = ResolveWriteScope(
                    config,
                    runtime.ConnectionResolver,
                    scope,
                    "Specify --all, --global, --cluster, --database, or --table to choose which notes to clear.");
                return await runtime.NotesManager.ClearAsync(config, resolvedScope, force, ct);
            }, cancellationToken);
        });
        return command;
    }

    private static Command BuildPurgeCommand(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var clusterOption = new Option<string?>("--cluster")
        {
            Description = "Only check notes for this cluster (saved name, URL, or host). Defaults are never applied."
        };
        var databaseOption = new Option<string?>("--database")
        {
            Description = "Only check notes for this database name."
        };
        databaseOption.Aliases.Add("--db");
        var forceOption = CreateForceOption("Skip the confirmation prompt.");

        var command = new Command("purge", "Remove database and table notes whose database or table no longer exists, checked against the live clusters. Cluster and global notes are never purged; clusters that can't be reached are skipped. Prompts unless --force.")
        {
            clusterOption,
            databaseOption,
            forceOption
        };
        command.SetAction((parseResult, cancellationToken) =>
        {
            var cluster = parseResult.GetValue(clusterOption);
            var database = parseResult.GetValue(databaseOption);
            var force = parseResult.GetValue(forceOption);
            return RunNotesAsync(parseResult, formatOption, logLevelOption, async (runtime, ct) =>
            {
                var config = await runtime.ConfigStore.LoadAsync(ct);
                var clusterUrl = string.IsNullOrWhiteSpace(cluster) ? null : NoteReferences.ResolveClusterReference(config, cluster);
                return await runtime.NotesManager.PurgeAsync(config, clusterUrl, NullIfBlank(database), force, ct);
            }, cancellationToken);
        });
        return command;
    }

    private static Command BuildExportCommand(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var fileArgument = new Argument<FileInfo>("file") { Description = "Path of the JSON file to write." };
        var command = new Command("export", "Export every saved note to a JSON file.") { fileArgument };
        command.SetAction((parseResult, cancellationToken) =>
        {
            var file = parseResult.GetRequiredValue(fileArgument);
            return RunNotesAsync(parseResult, formatOption, logLevelOption, async (runtime, ct) =>
                await runtime.NotesManager.ExportAsync(await runtime.ConfigStore.LoadAsync(ct), file.FullName, ct), cancellationToken);
        });
        return command;
    }

    private static Command BuildImportCommand(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var fileArgument = new Argument<FileInfo>("file")
        {
            Description = "A file from 'kusto notes export', 'kusto table --export-offline-data', or a notes migration backup."
        };
        var command = new Command("import", "Merge notes from a JSON file into your saved notes, skipping notes that already exist in the same scope.") { fileArgument };
        command.SetAction((parseResult, cancellationToken) =>
        {
            var file = parseResult.GetRequiredValue(fileArgument);
            return RunNotesAsync(parseResult, formatOption, logLevelOption, async (runtime, ct) =>
                await runtime.NotesManager.ImportAsync(await runtime.ConfigStore.LoadAsync(ct), file.FullName, ct), cancellationToken);
        });
        return command;
    }

    /// <summary>
    /// Resolves the scope for <c>notes show</c>. Reads never apply configured defaults, so every
    /// ancestor of the requested scope must be supplied.
    /// </summary>
    internal static NoteScope ResolveReadScope(KustoConfig config, ScopeValues scope)
    {
        EnsureGlobalIsExclusive(scope);
        if (scope.Global || !scope.Any)
        {
            return NoteScope.Global;
        }

        var database = NullIfBlank(scope.Database);
        var table = NullIfBlank(scope.Table);
        if (string.IsNullOrWhiteSpace(scope.Cluster) || (table is not null && database is null))
        {
            throw new UserFacingException(
                "'kusto notes show' doesn't use your default cluster or database. Pass --cluster (plus --database for database or table notes), or use a ref from 'kusto notes list'.");
        }

        return NoteScope.Create(NoteReferences.ResolveClusterReference(config, scope.Cluster), database, table);
    }

    /// <summary>
    /// Resolves the scope for write commands. The narrowest option chooses the scope kind; a missing
    /// cluster or database is filled from configured defaults.
    /// </summary>
    internal static NoteScope ResolveWriteScope(
        KustoConfig config,
        IKustoConnectionResolver connectionResolver,
        ScopeValues scope,
        string missingScopeMessage)
    {
        EnsureGlobalIsExclusive(scope);
        if (scope.Global)
        {
            return NoteScope.Global;
        }

        if (!scope.Any)
        {
            throw new UserFacingException(missingScopeMessage);
        }

        var clusterUrl = string.IsNullOrWhiteSpace(scope.Cluster)
            ? connectionResolver.ResolveCluster(config, null).Url
            : NoteReferences.ResolveClusterReference(config, scope.Cluster);

        var table = NullIfBlank(scope.Table);
        var database = NullIfBlank(scope.Database);
        if (table is not null || database is not null)
        {
            database = connectionResolver.ResolveDatabase(config, clusterUrl, database);
        }

        return NoteScope.Create(clusterUrl, database, table);
    }

    internal static async Task<string> ResolveNoteTextAsync(string? text, string? filePath, bool isInputRedirected, TextReader stdin, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            if (!string.IsNullOrEmpty(text))
            {
                throw new UserFacingException("Provide the note text as an argument, '-' for stdin, or --file, but not more than one.");
            }

            var fullPath = Path.GetFullPath(filePath.Trim());
            if (!File.Exists(fullPath))
            {
                throw new UserFacingException($"File '{fullPath}' was not found.");
            }

            return await File.ReadAllTextAsync(fullPath, cancellationToken);
        }

        if (string.IsNullOrEmpty(text))
        {
            throw new UserFacingException("No note text was provided. Supply it as an argument, '-' to read stdin, or --file <path>.");
        }

        return await ResolveNoteTextAsync(text, isInputRedirected, stdin, cancellationToken);
    }

    internal static async Task<string> ResolveNoteTextAsync(string text, bool isInputRedirected, TextReader stdin, CancellationToken cancellationToken)
    {
        if (!string.Equals(text, "-", StringComparison.Ordinal))
        {
            return text;
        }

        if (!isInputRedirected)
        {
            throw new UserFacingException("'-' reads the note text from stdin, but no input was piped in.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await stdin.ReadToEndAsync(cancellationToken);
    }

    private static void EnsureGlobalIsExclusive(ScopeValues scope)
    {
        if (scope.Global &&
            (!string.IsNullOrWhiteSpace(scope.Cluster) || !string.IsNullOrWhiteSpace(scope.Database) || !string.IsNullOrWhiteSpace(scope.Table)))
        {
            throw new UserFacingException("--global can't be combined with --cluster, --database, or --table.");
        }
    }

    private static ScopeOptions CreateWriteScopeOptions(string verb)
        => new(
            $"{verb} notes for this cluster (saved name, URL, or host). Defaults to the active cluster when --database or --table is given.",
            $"{verb} notes for this database. Defaults to the cluster's default database when --table is given. Alias: --db.",
            $"{verb} notes for this table.",
            $"{verb} global notes that apply everywhere.");

    private static Argument<string> CreateRefArgument()
        => new("ref")
        {
            Description = "Note ref from 'kusto notes list', such as global#1 or help/Samples/StormEvents#2."
        };

    private static Option<bool> CreateForceOption(string description)
    {
        var option = new Option<bool>("--force") { Description = $"{description} Alias: -f." };
        option.Aliases.Add("-f");
        return option;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal readonly record struct ScopeValues(string? Cluster, string? Database, string? Table, bool Global)
    {
        public bool Any => Global ||
            !string.IsNullOrWhiteSpace(Cluster) ||
            !string.IsNullOrWhiteSpace(Database) ||
            !string.IsNullOrWhiteSpace(Table);
    }

    private sealed class ScopeOptions
    {
        private readonly Option<string?> _cluster;
        private readonly Option<string?> _database;
        private readonly Option<string?> _table;
        private readonly Option<bool> _global;

        public ScopeOptions(string clusterDescription, string databaseDescription, string tableDescription, string globalDescription)
        {
            _cluster = new Option<string?>("--cluster") { Description = clusterDescription };
            _database = new Option<string?>("--database") { Description = databaseDescription };
            _database.Aliases.Add("--db");
            _table = new Option<string?>("--table") { Description = tableDescription };
            _global = new Option<bool>("--global") { Description = globalDescription };
        }

        public void AddTo(Command command)
        {
            command.Add(_cluster);
            command.Add(_database);
            command.Add(_table);
            command.Add(_global);
        }

        public ScopeValues Read(ParseResult parseResult)
            => new(
                parseResult.GetValue(_cluster),
                parseResult.GetValue(_database),
                parseResult.GetValue(_table),
                parseResult.GetValue(_global));
    }
}
