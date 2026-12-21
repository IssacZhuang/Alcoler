namespace Alcoler.Cli;

internal sealed class ConsoleInput(TextReader source) : TextReader
{
    private Task<string?>? _pendingLine;

    public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Console.In can block synchronously. The next prompt must reuse a read left by Ctrl+C.
        var pending = _pendingLine ??= Task.Run(source.ReadLine);
        try
        {
            var line = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            _pendingLine = null;
            return line;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _pendingLine = null;
            throw;
        }
    }

    public override Task<string> ReadToEndAsync(CancellationToken cancellationToken) =>
        Task.Run(source.ReadToEnd, cancellationToken).WaitAsync(cancellationToken);
}
