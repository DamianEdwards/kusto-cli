using System.CommandLine;

namespace Kusto.Cli;

/// <summary>
/// Builds the <c>kusto auth</c> group: named sign-ins that the CLI manages itself (Azure CLI public client, CLI-owned
/// protected token cache), so several accounts and tenants can be used side by side without switching
/// <c>az login</c>.
/// </summary>
internal static class AuthCommands
{
    public static Command Create(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var command = new Command(
            "auth",
            "Manage named sign-ins (logins) for clusters in any Entra tenant. Bind clusters with 'kusto cluster add --login' or 'kusto cluster set-login'; set a login for all other clusters with 'kusto auth default'.");

        var nameArgument = new Argument<string>("name") { Description = "Login name, for example 'contoso' or 'fabrikam-guest'." };

        var listCommand = new Command("list", "List logins with their account, tenant, sign-in state, and bound clusters.");
        listCommand.Aliases.Add("ls");
        listCommand.SetAction((parseResult, cancellationToken) =>
            CliRunner.RunAsync(parseResult.GetRequiredValue(formatOption), parseResult.GetValue(logLevelOption),
                (runtime, ct) => ListAsync(runtime, ct), cancellationToken));

        var tenantOption = new Option<string?>("--tenant")
        {
            Description = "Tenant to sign in to: a tenant GUID, a domain (contoso.onmicrosoft.com), or 'organizations' for the account's home tenant. Use the resource tenant for guest access. Defaults to the login's saved tenant, else 'organizations'."
        };
        var accountOption = new Option<string?>("--account")
        {
            Description = "Account (user@domain) to sign in as. Used as the sign-in hint and enforced on later sign-ins. Defaults to the login's saved account."
        };
        var cloudOption = new Option<string?>("--cloud")
        {
            Description = "Azure cloud for this login: public (default), usgovernment, or china."
        };
        cloudOption.AcceptOnlyFromAmong(LoginClouds.All);
        var deviceCodeOption = new Option<bool>("--device-code")
        {
            Description = "Sign in with a device code instead of opening a browser (for SSH or headless sessions)."
        };
        var defaultOption = new Option<bool>("--default")
        {
            Description = "Also make this the default login, used by clusters without their own authentication."
        };
        var loginCommand = new Command(
            "login",
            "Create or refresh a named login by signing in interactively. Queries then use it silently.")
        {
            nameArgument,
            tenantOption,
            accountOption,
            cloudOption,
            deviceCodeOption,
            defaultOption
        };
        loginCommand.SetAction((parseResult, cancellationToken) =>
        {
            var name = parseResult.GetRequiredValue(nameArgument);
            var request = new LoginRequest
            {
                Tenant = parseResult.GetValue(tenantOption),
                Account = parseResult.GetValue(accountOption),
                Cloud = parseResult.GetValue(cloudOption),
                UseDeviceCode = parseResult.GetValue(deviceCodeOption)
            };
            var setDefault = parseResult.GetValue(defaultOption);
            return CliRunner.RunAsync(parseResult.GetRequiredValue(formatOption), parseResult.GetValue(logLevelOption),
                (runtime, ct) => LoginAsync(runtime, name, request, setDefault, ct), cancellationToken);
        });

        var logoutCommand = new Command("logout", "Sign out of a login. The login and its cluster bindings are kept.")
        {
            nameArgument
        };
        logoutCommand.SetAction((parseResult, cancellationToken) =>
        {
            var name = parseResult.GetRequiredValue(nameArgument);
            return CliRunner.RunAsync(parseResult.GetRequiredValue(formatOption), parseResult.GetValue(logLevelOption),
                (runtime, ct) => LogoutAsync(runtime, name, ct), cancellationToken);
        });

        var removeCommand = new Command("remove", "Sign out of a login and delete it. Fails while clusters are bound to it.")
        {
            nameArgument
        };
        removeCommand.Aliases.Add("rm");
        removeCommand.Aliases.Add("delete");
        removeCommand.SetAction((parseResult, cancellationToken) =>
        {
            var name = parseResult.GetRequiredValue(nameArgument);
            return CliRunner.RunAsync(parseResult.GetRequiredValue(formatOption), parseResult.GetValue(logLevelOption),
                (runtime, ct) => RemoveAsync(runtime, name, ct), cancellationToken);
        });

        var optionalNameArgument = new Argument<string?>("name")
        {
            Description = "Login to use by default. Omit to show the current default.",
            Arity = ArgumentArity.ZeroOrOne
        };
        var clearOption = new Option<bool>("--clear")
        {
            Description = "Stop using a default login; clusters without their own authentication use the Azure credential chain (for example 'az login') again."
        };
        var defaultCommand = new Command(
            "default",
            "Show or set the login used by clusters that have no authentication of their own, including clusters passed by URL.")
        {
            optionalNameArgument,
            clearOption
        };
        defaultCommand.SetAction((parseResult, cancellationToken) =>
        {
            var name = parseResult.GetValue(optionalNameArgument);
            var clear = parseResult.GetValue(clearOption);
            return CliRunner.RunAsync(parseResult.GetRequiredValue(formatOption), parseResult.GetValue(logLevelOption),
                (runtime, ct) => SetDefaultAsync(runtime, name, clear, ct), cancellationToken);
        });

        command.Add(listCommand);
        command.Add(loginCommand);
        command.Add(logoutCommand);
        command.Add(removeCommand);
        command.Add(defaultCommand);
        return command;
    }

    internal static async Task<CliOutput> ListAsync(CliRuntime runtime, CancellationToken cancellationToken)
    {
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        if (config.Logins is not { Count: > 0 })
        {
            return new CliOutput { Message = "No logins. Create one with: kusto auth login <name> --tenant <tenant>" };
        }

        var authenticator = runtime.RequireLoginAuthenticator();
        var rows = new List<IReadOnlyList<string?>>();
        foreach (var login in config.Logins.OrderBy(login => login.Name, StringComparer.OrdinalIgnoreCase))
        {
            var signedIn = await authenticator.IsSignedInAsync(login, cancellationToken);
            rows.Add(
            [
                login.Name,
                login.Account,
                login.TenantId,
                login.Cloud,
                string.Equals(config.DefaultLogin, login.Name, StringComparison.OrdinalIgnoreCase) ? "*" : string.Empty,
                signedIn ? "yes" : "no",
                string.Join(", ", GetBoundClusters(config, login.Name))
            ]);
        }

        return new CliOutput
        {
            Table = new TabularData(["Name", "Account", "Tenant", "Cloud", "Default", "SignedIn", "Clusters"], rows)
        };
    }

    internal static async Task<CliOutput> LoginAsync(
        CliRuntime runtime,
        string name,
        LoginRequest request,
        bool setDefault,
        CancellationToken cancellationToken)
    {
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        var login = await runtime.RequireLoginAuthenticator().LoginAsync(config, name, request, cancellationToken);

        // Reload so a long interactive sign-in doesn't overwrite config changes made meanwhile.
        config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        config.Logins ??= [];
        config.Logins.RemoveAll(existing => string.Equals(existing.Name, login.Name, StringComparison.OrdinalIgnoreCase));
        config.Logins.Add(login);
        if (setDefault)
        {
            config.DefaultLogin = login.Name;
        }

        await runtime.ConfigStore.SaveAsync(config, cancellationToken);

        var isDefault = string.Equals(config.DefaultLogin, login.Name, StringComparison.OrdinalIgnoreCase);
        var next = isDefault
            ? "It's the default login for clusters without their own authentication."
            : $"Use it with 'kusto cluster add <name> <url> --login {login.Name}', 'kusto cluster set-login <cluster> {login.Name}', or 'kusto auth default {login.Name}'.";
        return new CliOutput
        {
            Message = $"Signed in to login '{login.Name}' as '{login.Account}' (tenant {login.TenantId}). {next}"
        };
    }

    internal static async Task<CliOutput> LogoutAsync(CliRuntime runtime, string name, CancellationToken cancellationToken)
    {
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        var login = LoginProfiles.Require(config, name);
        var removed = await runtime.RequireLoginAuthenticator().LogoutAsync(login, cancellationToken);
        return new CliOutput
        {
            Message = removed
                ? $"Signed out of login '{login.Name}'. Run 'kusto auth login {login.Name}' to sign in again."
                : $"Login '{login.Name}' wasn't signed in."
        };
    }

    internal static async Task<CliOutput> RemoveAsync(CliRuntime runtime, string name, CancellationToken cancellationToken)
    {
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        var login = LoginProfiles.Require(config, name);
        var bound = GetBoundClusters(config, login.Name);
        if (bound.Count > 0)
        {
            throw new UserFacingException(
                $"Login '{login.Name}' is used by {string.Join(", ", bound)}. Bind them to another login with 'kusto cluster set-login <cluster> <login>' (or '--clear') first.");
        }

        await runtime.RequireLoginAuthenticator().LogoutAsync(login, cancellationToken);
        config.Logins!.Remove(login);
        var wasDefault = string.Equals(config.DefaultLogin, login.Name, StringComparison.OrdinalIgnoreCase);
        if (wasDefault)
        {
            config.DefaultLogin = null;
        }

        await runtime.ConfigStore.SaveAsync(config, cancellationToken);
        return new CliOutput
        {
            Message = wasDefault
                ? $"Removed login '{login.Name}'. It was the default login, so clusters without their own authentication now use the Azure credential chain."
                : $"Removed login '{login.Name}'."
        };
    }

    internal static async Task<CliOutput> SetDefaultAsync(CliRuntime runtime, string? name, bool clear, CancellationToken cancellationToken)
    {
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        if (clear)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                throw new UserFacingException("Pass a login name or '--clear', not both.");
            }

            config.DefaultLogin = null;
            await runtime.ConfigStore.SaveAsync(config, cancellationToken);
            return new CliOutput { Message = "Cleared the default login. Clusters without their own authentication use the Azure credential chain." };
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return new CliOutput
            {
                Message = config.DefaultLogin is null
                    ? "No default login is set. Clusters without their own authentication use the Azure credential chain (for example 'az login')."
                    : $"Default login: {config.DefaultLogin}"
            };
        }

        var login = LoginProfiles.Require(config, name);
        config.DefaultLogin = login.Name;
        await runtime.ConfigStore.SaveAsync(config, cancellationToken);
        return new CliOutput { Message = $"Default login set to '{login.Name}'. Clusters without their own authentication now use it." };
    }

    internal static List<string> GetBoundClusters(KustoConfig config, string loginName) =>
        config.Clusters
            .Where(cluster => ClusterAuthenticationModes.IsLogin(cluster.Authentication) &&
                string.Equals(cluster.Authentication!.Login, loginName, StringComparison.OrdinalIgnoreCase))
            .Select(cluster => cluster.Name)
            .OrderBy(clusterName => clusterName, StringComparer.OrdinalIgnoreCase)
            .ToList();
}
