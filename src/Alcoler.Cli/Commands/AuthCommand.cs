using System.Diagnostics;
using System.Text.Json;
using Alcoler.Auth;
using Alcoler.Cli.Rendering;

namespace Alcoler.Cli.Commands;

public static class AuthCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static async Task<int> ExecuteAsync(
        AlcolerDataPaths dataPaths,
        CliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        AnsiStyle style,
        CancellationToken ct)
    {
        using var service = new ChatGptAccountService(dataPaths.AuthPath);
        switch (options.AuthAction)
        {
            case AuthSubcommand.Status:
                return Status(service, options, stdout, style);
            case AuthSubcommand.Login:
                return await LoginAsync(service, stdout, stderr, style, ct);
            case AuthSubcommand.Logout:
                await service.SignOutAsync(ct);
                stdout.WriteLine("Signed out of ChatGPT account.");
                return CliExitCodes.Success;
            default:
                stderr.WriteLine($"Unsupported auth action '{options.AuthAction}'.");
                return CliExitCodes.InvalidArguments;
        }
    }

    private static int Status(ChatGptAccountService service, CliOptions options, TextWriter stdout, AnsiStyle style)
    {
        var status = service.GetStatus();
        if (options.JsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                signedIn = status.SignedIn,
                entitled = status.Entitled,
                email = status.Account?.Email,
                name = status.Account?.Name,
                planType = status.Account?.PlanType,
                modelIds = status.ModelIds,
            }, JsonOptions));
            return CliExitCodes.Success;
        }

        if (!status.SignedIn)
        {
            stdout.WriteLine(style.Dim("ChatGPT account: not signed in."));
            return CliExitCodes.Success;
        }

        var identity = status.Account?.Email ?? status.Account?.Name ?? "signed in";
        var plan = string.IsNullOrWhiteSpace(status.Account?.PlanType) ? string.Empty : $" ({status.Account.PlanType})";
        stdout.WriteLine($"ChatGPT account: {style.Green(identity)}{plan}");
        stdout.WriteLine($"Entitled: {(status.Entitled ? "yes" : "no")}");
        if (status.ModelIds.Count > 0)
            stdout.WriteLine($"Models: {string.Join(", ", status.ModelIds)}");
        return CliExitCodes.Success;
    }

    private static async Task<int> LoginAsync(
        ChatGptAccountService service,
        TextWriter stdout,
        TextWriter stderr,
        AnsiStyle style,
        CancellationToken ct)
    {
        using var transaction = await service.StartSignInAsync();
        using var cancelReg = ct.Register(transaction.Cancel);
        stdout.WriteLine("Open the following URL in your browser to sign in with ChatGPT:");
        stdout.WriteLine(style.Cyan(transaction.AuthorizeUrl));
        TryOpenBrowser(transaction.AuthorizeUrl);
        stdout.WriteLine(style.Dim("Waiting for browser callback..."));

        var outcome = await transaction.Completion;
        if (!outcome.Completed)
        {
            stderr.WriteLine($"Sign-in failed ({outcome.Failure}): {outcome.Message ?? "no details"}");
            return outcome.Failure == ChatGptSignInFailure.Cancelled ? CliExitCodes.Cancelled : CliExitCodes.Error;
        }

        var identity = outcome.Account?.Email ?? outcome.Account?.Name ?? "account";
        stdout.WriteLine(style.Green($"Signed in as {identity}."));
        if (!outcome.Entitled)
            stderr.WriteLine("Warning: this account does not have plan-based inference entitlement.");
        return CliExitCodes.Success;
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Printing the URL above lets headless/SSH users complete sign-in manually.
        }
    }
}
