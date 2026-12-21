using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

internal static class DashboardCommands
{
    public static Command Create(Option<string> format, Option<string?> logLevel, Func<ILoggerFactory, IAdxDashboardService>? serviceFactory = null)
    {
        serviceFactory ??= AdxDashboardService.Create;
        var group = new Command("dashboard", "Experimental: manage Azure Public Cloud Data Explorer dashboards using an unsupported API.");

        var savedOnly = new Option<bool>("--saved") { Description = "List saved dashboards from local config only, without contacting ADX." };
        var list = new Command("list", "List dashboards in your Azure Data Explorer catalog, with saved names. Use --saved for saved dashboards only.") { savedOnly };
        group.Add(list);
        BindWithRuntime(list, async (parse, runtime, ct) =>
        {
            var config = await runtime.ConfigStore.LoadAsync(ct);
            return parse.GetValue(savedOnly)
                ? ListSaved(config)
                : ListCatalog(config, await serviceFactory(runtime.LoggerFactory).ListAsync(ct));
        }, parse => parse.GetValue(savedOnly), parse => parse.GetValue(savedOnly));

        var addName = new Argument<string>("name") { Description = "Name to save the dashboard as." };
        var addId = new Argument<string>("id") { Description = "Dashboard UUID or Azure Data Explorer dashboard URL." };
        var addDescription = DescriptionOption();
        var add = new Command("add", "Save a dashboard under a name for use with other dashboard commands and 'kusto context'. Verifies it with ADX.")
        {
            addName,
            addId,
            addDescription
        };
        group.Add(add);
        BindWithRuntime(add, async (parse, runtime, ct) =>
        {
            var name = parse.GetRequiredValue(addName).Trim();
            var id = DashboardDefinition.ParseId(parse.GetRequiredValue(addId).Trim());
            var config = await runtime.ConfigStore.LoadAsync(ct);
            DashboardReferences.EnsureCanSave(config, name, id);
            var document = await serviceFactory(runtime.LoggerFactory).GetAsync(id, ct);
            var saved = await SaveAsync(runtime, name, id, DashboardDefinition.GetString(document, "title"), parse.GetValue(addDescription), ct);
            return DescribeSaved(saved, $"Saved dashboard '{saved.Name}'.");
        });

        var removeReference = new Argument<string>("dashboard") { Description = "Saved dashboard name, UUID, or URL." };
        var remove = new Command("remove", "Forget a saved dashboard. The dashboard itself is not changed.") { removeReference };
        remove.Aliases.Add("rm");
        group.Add(remove);
        BindWithRuntime(remove, async (parse, runtime, ct) =>
        {
            var reference = parse.GetRequiredValue(removeReference);
            var config = await runtime.ConfigStore.LoadAsync(ct);
            var saved = DashboardReferences.Find(config, reference)
                ?? throw new UserFacingException($"Dashboard '{reference}' is not saved. See 'kusto dashboard list --saved'.");
            config.Dashboards!.Remove(saved);
            await runtime.ConfigStore.SaveAsync(config, ct);
            return new CliOutput { Message = $"Removed saved dashboard '{saved.Name}'. The dashboard itself was not changed." };
        }, _ => true);

        var show = WithId("show", "Show dashboard metadata. Use --format json for the full service document.");
        BindWithRuntime(show.Command, async (parse, runtime, ct) =>
        {
            var (config, id) = await ResolveAsync(runtime, parse.GetRequiredValue(show.Id), ct);
            var document = await serviceFactory(runtime.LoggerFactory).GetAsync(id, ct);
            AddSaveHint(runtime, config, id, DashboardDefinition.GetString(document, "title"));
            return Describe(config, id, document);
        });

        var export = WithId("export", "Export dashboard JSON to stdout or a file.");
        var output = new Option<string?>("--output") { Description = "Write to this file instead of stdout. The file must not exist." };
        export.Command.Add(output);
        BindWithRuntime(export.Command, async (parse, runtime, ct) =>
        {
            var (config, id) = await ResolveAsync(runtime, parse.GetRequiredValue(export.Id), ct);
            var document = DashboardDefinition.ToPortable(await serviceFactory(runtime.LoggerFactory).GetAsync(id, ct));
            if (DashboardHints.BuildTestQueriesHint(config, id, document, runtime.Hints.IsAgent) is { } testHint)
            {
                runtime.Hints.Add(testHint);
            }

            AddSaveHint(runtime, config, id, DashboardDefinition.GetString(document, "title"));
            var json = JsonSerializer.Serialize(document, KustoJsonSerializerContext.Default.JsonObject);
            if (parse.GetValue(output) is { } path)
            {
                try
                {
                    await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    await using var writer = new StreamWriter(stream);
                    await writer.WriteLineAsync(json.AsMemory(), ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new UserFacingException($"Could not write '{path}'. Choose a writable path that does not already exist.", ex);
                }

                return Describe(config, id, message: $"Dashboard exported to {path}.");
            }

            return new CliOutput { RawText = json };
        });

        var createFile = FileArgument();
        var saveAs = new Option<string?>("--save") { Description = "Save the new dashboard under this name." };
        var createDescription = DescriptionOption();
        var create = new Command("create", "Create a new dashboard from a JSON definition.") { createFile, saveAs, createDescription };
        group.Add(create);
        BindWithRuntime(create, async (parse, runtime, ct) =>
        {
            var name = parse.GetValue(saveAs)?.Trim();
            var description = parse.GetValue(createDescription);
            if (name is null && description is not null)
            {
                throw new UserFacingException("--description requires --save <name>.");
            }

            var config = await runtime.ConfigStore.LoadAsync(ct);
            if (name is not null)
            {
                DashboardReferences.EnsureCanSave(config, name, Guid.Empty);
            }

            var input = await DashboardDefinition.ReadAsync(parse.GetRequiredValue(createFile), Console.In, ct);
            var definition = DashboardDefinition.PrepareCreate(input);
            WarnIfInvalid(definition, parse.GetRequiredValue(createFile));
            var document = await serviceFactory(runtime.LoggerFactory).CreateAsync(definition, ct);
            var id = ReadServiceId(document);
            if (name is null)
            {
                AddSaveHint(runtime, config, id, DashboardDefinition.GetString(document, "title"));
                return Describe(config, id, message: "Dashboard created.", summary: document);
            }

            try
            {
                await SaveAsync(runtime, name, id, DashboardDefinition.GetString(document, "title"), description, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new UserFacingException(
                    $"Dashboard '{id:D}' was created but could not be saved as '{name}'. Run 'kusto dashboard add {name} {id:D}' to save it.", ex);
            }

            return Describe(await runtime.ConfigStore.LoadAsync(ct), id, message: $"Dashboard created and saved as '{name}'.", summary: document);
        });

        var update = WithId("update", "Replace a dashboard definition, using the original eTag.");
        var updateFile = FileArgument();
        var eTag = new Option<string?>("--etag") { Description = "Original dashboard eTag if the file does not include it." };
        update.Command.Add(updateFile);
        update.Command.Add(eTag);
        BindWithRuntime(update.Command, async (parse, runtime, ct) =>
        {
            var (config, id) = await ResolveAsync(runtime, parse.GetRequiredValue(update.Id), ct);
            var input = await DashboardDefinition.ReadAsync(parse.GetRequiredValue(updateFile), Console.In, ct);
            var definition = DashboardDefinition.PrepareUpdate(input, id, parse.GetValue(eTag));
            WarnIfInvalid(definition, parse.GetRequiredValue(updateFile));
            var document = await serviceFactory(runtime.LoggerFactory).UpdateAsync(id, definition, ct);
            var title = DashboardDefinition.GetString(document, "title");
            if (DashboardReferences.FindById(config, id) is { } saved && title is not null && saved.Title != title)
            {
                saved.Title = title;
                await runtime.ConfigStore.SaveAsync(config, ct);
            }

            AddSaveHint(runtime, config, id, title);

            return Describe(config, id, message: "Dashboard updated.", summary: document);
        });

        var delete = WithId("delete", "Delete a dashboard, and forget it if it was saved.");
        var force = new Option<bool>("--force", "-f") { Description = "Skip the confirmation prompt." };
        delete.Command.Add(force);
        BindWithRuntime(delete.Command, async (parse, runtime, ct) =>
        {
            var (config, id) = await ResolveAsync(runtime, parse.GetRequiredValue(delete.Id), ct);
            var saved = DashboardReferences.FindById(config, id);
            var label = saved is null ? $"'{id:D}'" : $"'{saved.Name}' ({id:D})";
            if (!parse.GetValue(force) &&
                !await runtime.ConfirmationPrompt.ConfirmAsync($"Delete ADX dashboard {label}?", ct))
            {
                return new CliOutput { Message = "Dashboard not deleted." };
            }

            await serviceFactory(runtime.LoggerFactory).DeleteAsync(id, ct);
            if (saved is not null)
            {
                config.Dashboards!.Remove(saved);
                await runtime.ConfigStore.SaveAsync(config, ct);
            }

            return new CliOutput
            {
                Message = saved is null ? "Dashboard deleted." : $"Dashboard deleted and removed from saved dashboards.",
                Properties = new() { ["id"] = id.ToString("D") }
            };
        });

        var validateFile = FileArgument();
        var validate = new Command("validate", "Validate a dashboard JSON definition against a bundled schema, offline.") { validateFile };
        group.Add(validate);
        BindWithRuntime(validate, async (parse, _, ct) =>
        {
            var input = await DashboardDefinition.ReadAsync(parse.GetRequiredValue(validateFile), Console.In, ct);
            var version = DashboardSchemaValidator.Validate(input);
            return new CliOutput
            {
                Message = "Dashboard definition is valid.",
                Properties = new() { ["schemaVersion"] = version }
            };
        }, _ => true);

        var open = WithId("open", "Open a dashboard in Azure Data Explorer.");
        BindWithRuntime(open.Command, async (parse, runtime, ct) =>
        {
            var (config, id) = await ResolveAsync(runtime, parse.GetRequiredValue(open.Id), ct);
            var url = DashboardDefinition.GetUrl(id);
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new UserFacingException($"Could not open the browser. Open {url} manually.", ex);
            }

            AddSaveHint(runtime, config, id, title: null);
            return Describe(config, id);
        }, _ => true);

        return group;

        (Command Command, Argument<string> Id) WithId(string name, string description)
        {
            var id = new Argument<string>("dashboard") { Description = "Saved dashboard name, dashboard UUID, or Azure Data Explorer dashboard URL." };
            var command = new Command(name, description) { id };
            group.Add(command);
            return (command, id);
        }

        void BindWithRuntime(
            Command command,
            Func<ParseResult, CliRuntime, CancellationToken, Task<CliOutput>> run,
            Func<ParseResult, bool>? isOffline = null,
            Func<ParseResult, bool>? suppressContextHint = null) =>
            command.SetAction((parse, ct) =>
            {
                var formatToken = parse.GetRequiredValue(format);
                var logLevelToken = parse.GetValue(logLevel);

                return isOffline?.Invoke(parse) == true
                    ? CliRunner.RunOfflineAsync(formatToken, logLevelToken, ExecuteAsync, ct)
                    : CliRunner.RunAsync(formatToken, logLevelToken, ExecuteAsync, ct);

                Task<CliOutput> ExecuteAsync(CliRuntime runtime, CancellationToken token)
                {
                    // 'list --saved' already shows what 'kusto context' would point an agent at.
                    if (suppressContextHint?.Invoke(parse) == true)
                    {
                        runtime.Hints.SuppressContextHint();
                    }

                    return run(parse, runtime, token);
                }
            });
    }

    private static void AddSaveHint(CliRuntime runtime, KustoConfig config, Guid id, string? title)
    {
        if (DashboardReferences.FindById(config, id) is null)
        {
            runtime.Hints.Add(DashboardHints.BuildSaveHint(id, title, runtime.Hints.IsAgent));
        }
    }

    private static void WarnIfInvalid(JsonObject definition, string file)
    {
        if (DashboardSchemaValidator.TryFindProblem(definition) is { } problem)
        {
            var path = file == "-" ? "<file>" : NotesManager.QuoteArgument(file);
            Console.Error.WriteLine(
                $"kusto: warning: {problem} Sending it anyway; ADX may reject it or the dashboard may not render. Check with 'kusto dashboard validate {path}'.");
        }
    }

    private static async Task<(KustoConfig Config, Guid Id)> ResolveAsync(CliRuntime runtime, string reference, CancellationToken cancellationToken)
    {
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        return (config, DashboardReferences.Resolve(config, reference));
    }

    private static async Task<KnownDashboard> SaveAsync(
        CliRuntime runtime,
        string name,
        Guid id,
        string? title,
        string? description,
        CancellationToken cancellationToken)
    {
        // Reload so a concurrent config change made while ADX was being contacted isn't lost.
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        DashboardReferences.EnsureCanSave(config, name, id);
        var saved = new KnownDashboard
        {
            Name = name,
            Id = id.ToString("D"),
            Title = title,
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
        };
        (config.Dashboards ??= []).Add(saved);
        await runtime.ConfigStore.SaveAsync(config, cancellationToken);
        return saved;
    }

    private static CliOutput ListSaved(KustoConfig config)
    {
        var dashboards = config.Dashboards ?? [];
        var items = new JsonArray();
        var rows = new List<IReadOnlyList<string?>>(dashboards.Count);
        foreach (var dashboard in dashboards)
        {
            var url = DashboardDefinition.GetUrl(Guid.ParseExact(dashboard.Id, "D")).AbsoluteUri;
            rows.Add([dashboard.Name, dashboard.Title, dashboard.Description, dashboard.Id]);
            items.Add((JsonNode)ToJson(dashboard, url));
        }

        return new CliOutput
        {
            Message = dashboards.Count == 0 ? "No saved dashboards. Save one with 'kusto dashboard add <name> <id-or-url>'." : null,
            Table = dashboards.Count == 0 ? null : new TabularData(["Name", "Title", "Description", "ID"], rows),
            JsonPayload = CliJsonPayload.Create(items, KustoJsonSerializerContext.Default.JsonArray)
        };
    }

    private static CliOutput ListCatalog(KustoConfig config, JsonArray catalog)
    {
        var rows = new List<IReadOnlyList<string?>>(catalog.Count);
        var items = new JsonArray();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in catalog)
        {
            if (entry is not JsonObject item)
            {
                throw new UserFacingException("ADX returned an invalid dashboard catalog entry.");
            }

            var id = ReadServiceId(item);
            listed.Add(id.ToString("D"));
            var saved = DashboardReferences.FindById(config, id);
            var url = DashboardDefinition.GetUrl(id).AbsoluteUri;
            rows.Add([saved?.Name, DashboardDefinition.GetString(item, "title"), id.ToString("D")]);
            var copy = (JsonObject)item.DeepClone();
            copy["url"] = url;
            copy["savedName"] = saved?.Name;
            items.Add((JsonNode)copy);
        }

        // Dashboards opened by link (or shared with you) may be saved without being in your catalog.
        foreach (var dashboard in config.Dashboards ?? [])
        {
            if (listed.Contains(dashboard.Id))
            {
                continue;
            }

            rows.Add([dashboard.Name, dashboard.Title, $"{dashboard.Id} (saved, not in catalog)"]);
            var copy = ToJson(dashboard, DashboardDefinition.GetUrl(Guid.ParseExact(dashboard.Id, "D")).AbsoluteUri);
            copy["inCatalog"] = false;
            items.Add((JsonNode)copy);
        }

        return new CliOutput
        {
            Table = new TabularData(["Saved as", "Title", "ID"], rows),
            JsonPayload = CliJsonPayload.Create(items, KustoJsonSerializerContext.Default.JsonArray)
        };
    }

    private static JsonObject ToJson(KnownDashboard dashboard, string url)
    {
        var json = new JsonObject
        {
            ["id"] = dashboard.Id,
            ["savedName"] = dashboard.Name,
            ["title"] = dashboard.Title,
            ["url"] = url
        };
        if (dashboard.Description is not null)
        {
            json["description"] = dashboard.Description;
        }

        return json;
    }

    private static Option<string?> DescriptionOption() =>
        new("--description") { Description = "What the dashboard is for; shown in 'kusto context' and 'dashboard list --saved'." };

    private static Argument<string> FileArgument() =>
        new("file") { Description = "Dashboard JSON file, or '-' to read stdin." };

    private static Guid ReadServiceId(JsonObject document) =>
        Guid.TryParseExact(DashboardDefinition.GetString(document, "id"), "D", out var id) && id != Guid.Empty
            ? id
            : throw new UserFacingException("ADX returned a dashboard without a valid ID. Check the dashboard in Azure Data Explorer before retrying.");

    private static CliOutput DescribeSaved(KnownDashboard saved, string message)
    {
        var id = Guid.ParseExact(saved.Id, "D");
        return new CliOutput
        {
            Message = message,
            Properties = new()
            {
                ["name"] = saved.Name,
                ["id"] = saved.Id,
                ["title"] = saved.Title,
                ["description"] = saved.Description
            },
            WebExplorerUrl = DashboardDefinition.GetUrl(id).AbsoluteUri
        };
    }

    private static CliOutput Describe(KustoConfig config, Guid id, JsonObject? document = null, string? message = null, JsonObject? summary = null) => new()
    {
        Message = message,
        Properties = new()
        {
            ["id"] = id.ToString("D"),
            ["savedName"] = DashboardReferences.FindById(config, id)?.Name,
            ["title"] = (document ?? summary) is { } value ? DashboardDefinition.GetString(value, "title") : null,
            ["eTag"] = summary is null ? null : DashboardDefinition.GetString(summary, "eTag")
        },
        WebExplorerUrl = DashboardDefinition.GetUrl(id).AbsoluteUri,
        JsonPayload = document is null ? null : CliJsonPayload.Create(document, KustoJsonSerializerContext.Default.JsonObject)
    };
}
