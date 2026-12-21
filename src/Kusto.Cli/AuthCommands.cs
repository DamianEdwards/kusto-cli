using System.CommandLine;

namespace Kusto.Cli;

/// <summary>
/// Builds the <c>kusto auth</c> group: named sign-ins that the CLI manages itself (public client, CLI-owned protected
/// token cache), so clusters in different accounts and tenants can be used side by side. Logins are opt-in per
/// cluster; clusters without one keep using <c>DefaultAzureCredential</c> (for example <c>az login</c>).
/// </summary>
internal static class AuthCommands
{
    public static Command Create(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var command = new Command(
            "auth",
            "Manage named sign-ins (logins) for clusters in any Entra tenant. Bind a cluster to a login with 'kusto cluster add --login' or 'kusto cluster set-login'; other clusters keep using your Azure credentials (for example 'az login').");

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
        var clientIdOption = new Option<string?>("--client-id")
        {
            Description = $"Public client (application) ID to sign in with, saved with the login. Use 'default' to go back to {LoginConstants.ClientIdEnvironmentVariable}, else Azure CLI's client ID."
        };
        var deviceCodeOption = new Option<bool>("--device-code")
        {
            Description = "Sign in with a device code instead of opening a browser (for SSH or headless sessions)."
        };
        var loginCommand = new Command(
            "login",
            "Create or refresh a named login by signing in interactively. Queries on clusters bound to it then sign in silently.")
        {
            nameArgument,
            tenantOption,
            accountOption,
            cloudOption,
            clientIdOption,
            deviceCodeOption
        };
        loginCommand.SetAction((parseResult, cancellationToken) =>
        {
            var name = parseResult.GetRequiredValue(nameArgument);
            var request = new LoginRequest
            {
                Tenant = parseResult.GetValue(tenantOption),
                Account = parseResult.GetValue(accountOption),
                Cloud = parseResult.GetValue(cloudOption),
                ClientId = parseResult.GetValue(clientIdOption),
                UseDeviceCode = parseResult.GetValue(deviceCodeOption)
            };
            return CliRunner.RunAsync(parseResult.GetRequiredValue(formatOption), parseResult.GetValue(logLevelOption),
                (runtime, ct) => LoginAsync(runtime, name, request, ct), cancellationToken);
        });

        var logoutCommand = new Command("logout", "Sign out of a login and remove its cached tokens (unless another login uses the same account). The login and its cluster bindings are kept.")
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

        command.Add(listCommand);
        command.Add(loginCommand);
        command.Add(logoutCommand);
        command.Add(removeCommand);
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
            var clientId = LoginProfiles.GetClientId(login);
            rows.Add(
            [
                login.Name,
                login.Account,
                login.TenantId,
                login.Cloud,
                string.Equals(clientId, LoginConstants.ClientId, StringComparison.OrdinalIgnoreCase) ? "azure-cli" : clientId,
                signedIn ? "yes" : "no",
                string.Join(", ", GetBoundClusters(config, login.Name))
            ]);
        }

        return new CliOutput
        {
            Table = new TabularData(["Name", "Account", "Tenant", "Cloud", "ClientId", "SignedIn", "Clusters"], rows)
        };
    }

    internal static async Task<CliOutput> LoginAsync(
        CliRuntime runtime,
        string name,
        LoginRequest request,
        CancellationToken cancellationToken)
    {
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        var login = await runtime.RequireLoginAuthenticator().LoginAsync(config, name, request, cancellationToken);

        // Reload so a long interactive sign-in doesn't overwrite config changes made meanwhile.
        config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        config.Logins ??= [];
        config.Logins.RemoveAll(existing => string.Equals(existing.Name, login.Name, StringComparison.OrdinalIgnoreCase));
        config.Logins.Add(login);
        await runtime.ConfigStore.SaveAsync(config, cancellationToken);

        var next = GetBoundClusters(config, login.Name).Count > 0
            ? string.Empty
            : $" Use it with 'kusto cluster add <name> <url> --login {login.Name}' or 'kusto cluster set-login <cluster> {login.Name}'.";
        return new CliOutput
        {
            Message = $"Signed in to login '{login.Name}' as '{login.Account}' (tenant {login.TenantId}).{next}"
        };
    }

    internal static async Task<CliOutput> LogoutAsync(CliRuntime runtime, string name, CancellationToken cancellationToken)
    {
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        var login = LoginProfiles.Require(config, name);
        var removed = await runtime.RequireLoginAuthenticator().LogoutAsync(config, login, cancellationToken);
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

        await runtime.RequireLoginAuthenticator().LogoutAsync(config, login, cancellationToken);
        config.Logins!.Remove(login);
        await runtime.ConfigStore.SaveAsync(config, cancellationToken);
        return new CliOutput { Message = $"Removed login '{login.Name}'." };
    }

    internal static List<string> GetBoundClusters(KustoConfig config, string loginName) =>
        config.Clusters
            .Where(cluster => ClusterAuthenticationModes.IsLogin(cluster.Authentication) &&
                string.Equals(cluster.Authentication!.Login, loginName, StringComparison.OrdinalIgnoreCase))
            .Select(cluster => cluster.Name)
            .OrderBy(clusterName => clusterName, StringComparer.OrdinalIgnoreCase)
            .ToList();
}
