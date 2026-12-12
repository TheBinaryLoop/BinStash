// Copyright (C) 2025  Lukas Eßmann
//
//     This program is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published
//     by the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with this program.  If not, see <https://www.gnu.org/licenses/>.

using CliFx;
using CliFx.Infrastructure;
using BinStash.Cli.Auth;
using CliFx.Binding;
using Spectre.Console;

namespace BinStash.Cli.Commands;

[Command("auth", Description = "Manage authentication to BinStash servers")]
public partial class AuthRootCommand : ICommand
{
    public ValueTask ExecuteAsync(IConsole console)
    {
        throw new CommandException("Please specify a subcommand for 'auth'. Available subcommands: login, logout, logout-all, list.", showHelp: true);
    }
}

/// <remarks>
/// <para>
/// Interactive by default: prompts for email and password. For scripts and CI, pass
/// <c>--username</c> and supply the password through <c>--password-stdin</c> or the
/// <c>BINSTASH_PASSWORD</c> environment variable.
/// </para>
/// <para>
/// There is deliberately no <c>--password &lt;value&gt;</c> option: a password given as an argument
/// shows up in the process list (visible to every user on the machine) and in shell history and CI
/// logs. That is also why the environment variable is read directly rather than bound to an option —
/// an option bound to it would accept the value on the command line as well.
/// </para>
/// </remarks>
[Command("auth login", Description = "Authenticate to a BinStash server")]
public partial class AuthLoginCommand : UrlCommandBase
{
    /// <summary>Environment variable a non-interactive login takes the password from.</summary>
    internal const string PasswordVariable = "BINSTASH_PASSWORD";

    [CommandOption("sso", Description = "Sign in through the server's single sign-on provider in a browser instead of with a password.")]
    public bool Sso { get; set; }

    [CommandOption("provider", Description = "With --sso: the provider key, when the server offers more than one.")]
    public string? Provider { get; set; }

    [CommandOption("no-browser", Description = "With --sso: only print the sign-in URL instead of opening a browser (headless/SSH use).")]
    public bool NoBrowser { get; set; }

    [CommandOption("username", Description = "The account's email. With --password-stdin or the BINSTASH_PASSWORD environment variable, signs in without prompting (scripts/CI). There is no password option: an argument would leak into the process list and shell history.")]
    public string? Username { get; set; }

    [CommandOption("password-stdin", Description = "With --username: read the password from standard input (e.g. `echo $PW | binstash auth login --username me@example.com --password-stdin`).")]
    public bool PasswordStdin { get; set; }

    protected override async ValueTask ExecuteCommandAsync(IConsole console)
    {
        if (Sso)
        {
            if (Username is not null || PasswordStdin)
                throw new CommandException("--username and --password-stdin sign in with a password; they cannot be combined with --sso.", CliExitCodes.Failure);

            await LoginWithSsoAsync(console);
            return;
        }

        string email;
        string password;

        if (Username is null && !PasswordStdin)
        {
            if (!CanPrompt(console))
                throw new CommandException(
                    "Cannot prompt for credentials: there is no interactive terminal. For scripts and CI, sign in with " +
                    $"--username <email> and the password on standard input (--password-stdin) or in the {PasswordVariable} " +
                    "environment variable, or use a service-account API key (--api-key) on each command.",
                    CliExitCodes.Failure);

            // Interactive: unchanged.
            email = AnsiConsole.Prompt(
                new TextPrompt<string>("Email:")
                    .PromptStyle("green")
                    .Validate(email => email.Contains('@') ? ValidationResult.Success() : ValidationResult.Error("[red]Invalid email address[/]"))
            );

            password = PromptPassword();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(Username))
                throw new CommandException("--password-stdin needs --username <email>.", CliExitCodes.Failure);

            email = Username.Trim();
            password = await ResolvePasswordAsync(console);
        }

        var http = new HttpClient { BaseAddress = new Uri(GetUrl()) };
        var auth = new AuthService(http);

        try
        {
            var token = await auth.LoginAsync(email, password);
            await console.Output.WriteLineAsync($"Login successful. Token expires at {token.ExpiresAt:u}");
        }
        catch (Exception ex) when (ex is not CommandException)
        {
            // Non-zero, so a script does not carry on as if it were signed in.
            throw new CommandException($"Login failed: {ex.Message}", CliExitCodes.Failure);
        }
    }

    private async Task<string> ResolvePasswordAsync(IConsole console)
    {
        if (PasswordStdin)
        {
            var input = await console.Input.ReadToEndAsync();
            // Only the line break `echo` or a here-string adds; anything else is part of the password.
            if (input.EndsWith("\r\n", StringComparison.Ordinal))
                input = input[..^2];
            else if (input.EndsWith('\n'))
                input = input[..^1];

            if (input.Length == 0)
                throw new CommandException("--password-stdin was given, but standard input was empty.", CliExitCodes.Failure);
            return input;
        }

        var fromEnvironment = Environment.GetEnvironmentVariable(PasswordVariable);
        if (!string.IsNullOrEmpty(fromEnvironment))
            return fromEnvironment;

        if (!CanPrompt(console))
            throw new CommandException(
                $"No password: pass it on standard input with --password-stdin or set {PasswordVariable}. " +
                "There is no interactive terminal to prompt on.",
                CliExitCodes.Failure);

        return PromptPassword();
    }

    private static string PromptPassword() =>
        AnsiConsole.Prompt(
            new TextPrompt<string>("Password:")
                .PromptStyle("green")
                .Secret()
        );

    /// <summary>
    /// Whether the user can be asked something. Spectre's prompts read the process's own console,
    /// so both that console and the command's input have to be interactive.
    /// </summary>
    private static bool CanPrompt(IConsole console)
        => !console.IsInputRedirected && AnsiConsole.Profile.Capabilities.Interactive;

    private async Task LoginWithSsoAsync(IConsole console)
    {
        var canPrompt = CanPrompt(console);

        // Fail before anything waits: without a browser to open and nobody at a terminal to open the
        // URL by hand, the loopback listener would only sit there until it times out.
        if (!canPrompt && (NoBrowser || !BrowserLauncher.IsAvailable()))
            throw new CommandException(SsoUnavailableMessage("no browser can be opened and there is no interactive terminal"), CliExitCodes.Failure);

        var http = new HttpClient { BaseAddress = new Uri(GetUrl()) };
        var auth = new AuthService(http);

        try
        {
            var providers = await auth.GetSsoProvidersAsync();
            if (providers.Count == 0)
                throw new CommandException("This server offers no single sign-on providers.", CliExitCodes.Failure);

            string provider;
            if (!string.IsNullOrWhiteSpace(Provider))
            {
                var match = providers.FirstOrDefault(p => string.Equals(p.Key, Provider, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                    throw new CommandException($"Unknown provider '{Provider}'. Available: {string.Join(", ", providers.Select(p => p.Key))}", CliExitCodes.Failure);
                provider = match.Key;
            }
            else if (providers.Count == 1)
            {
                provider = providers[0].Key;
            }
            else if (!canPrompt)
            {
                throw new CommandException($"This server offers several sign-on providers; choose one with --provider. Available: {string.Join(", ", providers.Select(p => p.Key))}", CliExitCodes.Failure);
            }
            else
            {
                var choice = AnsiConsole.Prompt(new SelectionPrompt<SsoProviderInfo>()
                    .Title("Sign in with:")
                    .UseConverter(p => Markup.Escape(p.DisplayName))
                    .AddChoices(providers));
                provider = choice.Key;
            }

            var token = await auth.LoginWithSsoAsync(provider, url =>
            {
                // Always printed: a headless session or a browser that fails to launch still has a way in.
                console.Output.WriteLine("Open this URL in a browser to sign in:");
                console.Output.WriteLine(url);
                if (!NoBrowser && !BrowserLauncher.TryOpen(url) && !canPrompt)
                    throw new CommandException(SsoUnavailableMessage("the browser could not be opened and there is no interactive terminal"), CliExitCodes.Failure);
            }, TimeSpan.FromMinutes(5));

            await console.Output.WriteLineAsync($"Login successful. Token expires at {token.ExpiresAt:u}");
        }
        catch (Exception ex) when (ex is not CommandException)
        {
            throw new CommandException($"Login failed: {ex.Message}", CliExitCodes.Failure);
        }
    }

    private static string SsoUnavailableMessage(string reason) =>
        $"Single sign-on needs a browser: {reason}. For scripts and CI, sign in with --username <email> and " +
        $"--password-stdin (or {PasswordVariable}), or use a service-account API key (--api-key) on each command. " +
        "On a remote shell, run with an interactive terminal and --no-browser, then open the printed URL elsewhere.";
}

[Command("auth logout", Description = "Logout from a BinStash server")]
public partial class AuthLogoutCommand : ICommand
{
    [CommandParameter(0, Description = "Server URL (e.g. https://api.example.com)")]
    public string Host { get; set; } = null!;

    public async ValueTask ExecuteAsync(IConsole console)
    {
        await CredentialStore.RemoveAsync(new Uri(Host));
        await console.Output.WriteLineAsync($"Logged out from {Host}");
    }
}

[Command("auth logout-all", Description = "Logout from all servers")]
public partial class AuthLogoutAllCommand : ICommand
{
    public async ValueTask ExecuteAsync(IConsole console)
    {
        CredentialStore.ClearAll();
        await console.Output.WriteLineAsync("Logged out from all servers.");
    }
}

[Command("auth list", Description = "List authenticated servers")]
public partial class AuthListCommand : ICommand
{
    /// <summary>How many leading characters of a token are shown when it is masked.</summary>
    internal const int VisiblePrefixLength = 8;

    [CommandOption("show-secrets", Description = "Print the full access and refresh tokens instead of a short prefix. Anyone who sees them can act as you until they expire.")]
    public bool ShowSecrets { get; set; }

    public async ValueTask ExecuteAsync(IConsole console)
    {
        var hosts = await CredentialStore.ListHostsAsync();
        if (hosts.Count == 0)
        {
            await console.Output.WriteLineAsync("No authenticated servers.");
            return;
        }
        await console.Output.WriteLineAsync("Authenticated servers:");
        foreach (var (host, token) in hosts)
        {
            await console.Output.WriteLineAsync($"- {host} (expires {token.ExpiresAt:u})");
            await console.Output.WriteLineAsync($"\t- AccessToken: {Show(token.AccessToken)}");
            await console.Output.WriteLineAsync($"\t- RefreshToken: {Show(token.RefreshToken)}");
        }

        if (!ShowSecrets)
            await console.Output.WriteLineAsync("Tokens are masked; pass --show-secrets to print them in full.");
    }

    private string Show(string? token) => ShowSecrets ? token ?? string.Empty : Mask(token);

    /// <summary>A short prefix, enough to tell tokens apart, never enough to use one.</summary>
    internal static string Mask(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return "(none)";
        // A token not much longer than the prefix would be shown almost whole; show nothing of it.
        return token.Length <= VisiblePrefixLength * 2
            ? $"*** ({token.Length} chars)"
            : $"{token[..VisiblePrefixLength]}… ({token.Length} chars)";
    }
}
