using System.Text;
using Alcoler.Logging;

namespace Alcoler.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        using var hardCancel = new CancellationTokenSource();
        CancellationTokenSource? activeTurnInterrupt = null;
        var cancelLock = new object();

        Console.CancelKeyPress += (_, e) =>
        {
            lock (cancelLock)
            {
                if (activeTurnInterrupt is { IsCancellationRequested: false } turnCts)
                {
                    // First Ctrl+C requests a graceful turn stop; a second press cancels the process.
                    e.Cancel = true;
                    turnCts.Cancel();
                    return;
                }
                if (!hardCancel.IsCancellationRequested)
                {
                    e.Cancel = true;
                    hardCancel.Cancel();
                }
            }
        };

        try
        {
            var env = new CliEnvironment
            {
                Input = new ConsoleInput(Console.In),
                InitializeLogging = AppLog.Initialize,
                Stdout = Console.Out,
                Stderr = Console.Error,
                IsInputRedirected = Console.IsInputRedirected,
                IsOutputRedirected = Console.IsOutputRedirected,
                CurrentDirectory = Directory.GetCurrentDirectory(),
                SetActiveTurnInterrupt = cts =>
                {
                    lock (cancelLock)
                    {
                        activeTurnInterrupt = cts;
                    }
                },
            };

            return await CliApp.RunAsync(args, env, hardCancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (hardCancel.IsCancellationRequested)
        {
            return CliExitCodes.Cancelled;
        }
        catch (Exception ex)
        {
            AppLog.LogUnhandled("Cli.Main", ex);
            Console.Error.WriteLine($"Error: {ex.Message}");
            return CliExitCodes.Error;
        }
        finally
        {
            AppLog.Flush(TimeSpan.FromSeconds(2));
            AppLog.Shutdown();
        }
    }
}
