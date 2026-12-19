using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Alcoler.Adapters.Media;

public static partial class MediaDecoder
{
    private const int MiB = 1024 * 1024;
    private const int MaxSourcePixels = 33_554_432;
    private const string Formats = "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,mpegts,ogg,wav,mp3,aac,flac,aiff";
    private const string Unavailable = "Local media decoding requires FFmpeg and ffprobe.";
    private const string DecodeFailed = "The decoder could not read this media. Check the format or try another interval.";
    private const string TooLarge = "This read exceeds the media limit. Try a shorter interval, lower frame rate or smaller frames.";

    public static bool IsAvailable => Resolve("ffmpeg") is not null && Resolve("ffprobe") is not null;

    internal static string? Resolve(string tool)
    {
        var configured = Environment.GetEnvironmentVariable("ALCOLER_" + tool.ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(configured))
            return Executable(configured) ? configured : null;

        var name = OperatingSystem.IsWindows() ? tool + ".exe" : tool;
        foreach (var directory in ToolDirectories())
        {
            if (!Path.IsPathFullyQualified(directory))
                continue;
            var path = Path.Combine(directory, name);
            if (Executable(path))
                return path;
        }
        return null;
    }

    private static IEnumerable<string> ToolDirectories()
    {
        var app = AppContext.BaseDirectory;
        yield return Path.Combine(app, "tools", "ffmpeg");
        yield return Path.Combine(app, "tools", "ffmpeg", "bin");
        yield return Path.Combine(app, "tools");
        yield return app;
        var userTools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".alcoler", "tools", "ffmpeg");
        yield return userTools;
        yield return Path.Combine(userTools, "bin");
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            yield return directory.Trim('"');
        if (OperatingSystem.IsMacOS())
        {
            yield return "/opt/homebrew/bin";
            yield return "/usr/local/bin";
            yield return "/opt/local/bin";
        }
    }

    private static bool Executable(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            return false;
        try
        {
            return OperatingSystem.IsWindows() || (File.GetUnixFileMode(path) &
                (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<T> DecodeAsync<T>(string path, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<T>> decode)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            if (!IsAvailable)
                throw new InvalidDataException(Unavailable);
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal))
                throw new InvalidDataException("Choose an existing local media file.");
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0)
                throw new InvalidDataException("Choose a nonempty local media file.");
            var result = await decode(file.FullName, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException("Media decoding timed out. Try a shorter interval.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or ArgumentException or InvalidOperationException or NotSupportedException or JsonException or OverflowException)
        {
            // OS, JSON and decoder errors can expose file names and untrusted file contents.
            throw new InvalidDataException(DecodeFailed);
        }
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static async Task<string> RunAsync(string tool, string path, string[] arguments,
        Stream output, int maxBytes, CancellationToken token, double seek = 0, bool video = false)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Resolve(tool) ?? throw new InvalidDataException(Unavailable))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows())
            start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        void Add(params string[] values)
        {
            foreach (var value in values)
                start.ArgumentList.Add(value);
        }
        Add("-hide_banner", "-v", "quiet", "-max_alloc", "268435456", "-threads", "1",
            "-max_pixels", Number(MaxSourcePixels), "-max_samples", "1048576", "-max_streams", "32",
            "-protocol_whitelist", "file", "-format_whitelist", Formats);
        if (tool == "ffmpeg")
            Add("-nostdin", "-xerror", "-filter_threads", "1");
        if (video)
            Add("-copyts", "-start_at_zero");
        if (seek >= 0.000001)
            Add("-ss", seek.ToString("0.######", CultureInfo.InvariantCulture));
        Add("-i", path);
        Add(arguments);

        using var process = Process.Start(start) ?? throw new InvalidDataException(Unavailable);
        void Kill()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Exception error) when (error is Win32Exception or NotSupportedException or AggregateException)
            {
                try { process.Kill(); }
                catch (Exception failure) when (failure is InvalidOperationException or Win32Exception) { }
            }
        }
        using var registration = token.Register(Kill);
        process.StandardInput.Close();
        using var side = new MemoryStream();
        await Task.WhenAll(CopyAsync(process.StandardOutput.BaseStream, output, maxBytes),
            CopyAsync(process.StandardError.BaseStream, side, 4 * MiB), process.WaitForExitAsync(token)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidDataException(DecodeFailed);
        return Encoding.UTF8.GetString(side.GetBuffer(), 0, (int)side.Length);

        async Task CopyAsync(Stream from, Stream to, int remaining)
        {
            try
            {
                var buffer = new byte[32 * 1024];
                while (true)
                {
                    var count = await from.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (count == 0)
                        return;
                    remaining -= count;
                    if (remaining < 0)
                        throw new InvalidDataException(TooLarge);
                    to.Write(buffer, 0, count);
                }
            }
            catch
            {
                // A pipe at its limit must not leave the other reader waiting on a blocked child.
                Kill();
                throw;
            }
        }
    }
}
