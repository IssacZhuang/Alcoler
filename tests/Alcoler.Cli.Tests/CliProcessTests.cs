using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Alcoler.Cli.Tests;

public sealed class CliProcessTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("alcoler-process-");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(45));
    private readonly List<Process> _processes = [];
    private CancellationToken Token => _timeout.Token;
    private string Data => Path.Combine(_root.FullName, "data");

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit();
            }
            process.Dispose();
        }
        _timeout.Dispose();
        _root.Delete(recursive: true);
    }

    private Process Start(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root.FullName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { typeof(CliApp).Assembly.Location },
        };
        start.Environment["NO_PROXY"] = "127.0.0.1";
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(Data);
        var process = Process.Start(start)!;
        _processes.Add(process);
        process.StandardInput.Close();
        return process;
    }

    private async Task<string> FinishAsync(Process process, int expectedCode)
    {
        var stdout = process.StandardOutput.ReadToEndAsync(Token);
        var stderr = process.StandardError.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token);
        Assert.True(expectedCode == process.ExitCode, $"Exit code {process.ExitCode}. {await stderr}");
        return await stdout;
    }

    [Theory]
    [InlineData("json")]
    [InlineData("jsonl")]
    public async Task MissingModel_ExitsWithStructuredFailureAndNoNewSession(string format)
    {
        var output = await FinishAsync(Start("-p", "hello", "--output-format", format), CliExitCodes.InvalidArguments);
        using var document = JsonDocument.Parse(output);
        Assert.Equal("failed", document.RootElement.GetProperty("outcome").GetString());
        Assert.Contains("model", document.RootElement.GetProperty("error").GetString());
        Assert.Equal("[]", (await FinishAsync(Start("sessions", "--json"), 0)).Trim());
    }

    [Fact]
    public async Task LiveSession_AllowsListingButBlocksOtherWritersUntilProcessExit()
    {
        using var listener = ConfigureProvider();
        var owner = Start("-p", "wait", "--output-format", "jsonl", "--no-browser", "--no-mcp");
        using var connection = await listener.AcceptTcpClientAsync(Token);
        using var first = JsonDocument.Parse((await owner.StandardOutput.ReadLineAsync(Token))!);
        var id = first.RootElement.GetProperty("sessionId").GetString()!;
        Assert.Contains(id, await FinishAsync(Start("sessions", "--json"), 0));
        await FinishAsync(Start("sessions", "rename", id, "busy"), CliExitCodes.Error);
        var conflict = await FinishAsync(Start("-r", id, "-p", "second", "--output-format", "json"), CliExitCodes.Error);
        using var failure = JsonDocument.Parse(conflict);
        Assert.Contains("in use", failure.RootElement.GetProperty("error").GetString());
        owner.Kill();
        await owner.WaitForExitAsync(Token);
        File.Delete(Path.Combine(Data, "config.json"));
        await FinishAsync(Start("sessions", "rename", id, "unlocked"), 0);
        Assert.Contains("unlocked", await FinishAsync(Start("sessions", "--json"), 0));
    }

    [Fact]
    public async Task SlowPipe_ReceivesEveryDeltaAndSingleFinalResultWithIsolatedUserFiles()
    {
        using var listener = ConfigureProvider();
        File.WriteAllText(Path.Combine(Data, "AGENTS.md"), "isolated-user-instructions");
        var skill = Directory.CreateDirectory(Path.Combine(Data, "skills", "sample"));
        File.WriteAllText(Path.Combine(skill.FullName, "SKILL.md"), "---\nname: isolated-sample\ndescription: example\n---\n");
        var process = Start("-p", "stream", "--output-format", "jsonl", "--no-browser", "--no-mcp");
        using var connection = await listener.AcceptTcpClientAsync(Token);
        var stream = connection.GetStream();
        var request = await ReadRequestAsync(stream);
        Assert.Contains("isolated-user-instructions", request);
        Assert.Contains("isolated-sample", request);

        const int chunks = 3000;
        const string delta = "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]}\n\n";
        var response = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n"
            + string.Concat(Enumerable.Repeat(delta, chunks))
            + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(response), Token);
        connection.Client.Shutdown(SocketShutdown.Send);
        // Let a small stdout pipe fill before the consumer begins to read.
        await Task.Delay(250, Token);
        var stdout = await FinishAsync(process, 0);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal(chunks, lines.Count(l => l.GetProperty("type").GetString() == "text_delta"));
        var final = Assert.Single(lines, l => l.GetProperty("type").GetString() == "turn_complete");
        Assert.Equal("completed", final.GetProperty("outcome").GetString());
        Assert.Equal(new string('x', chunks), final.GetProperty("text").GetString());
    }

    private TcpListener ConfigureProvider()
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        new WorkbenchConfig([new WorkbenchProviderConfig("openai-compatible", $"http://{server.LocalEndpoint}/v1",
            "test", [new WorkbenchModelConfig("test-model")])]).Save(Path.Combine(Data, "config.json"));
        return server;
    }

    private async Task<string> ReadRequestAsync(NetworkStream stream)
    {
        // The adapter sends a fixed byte count. Latin1 keeps one char per byte after the headers.
        using var reader = new StreamReader(stream, Encoding.Latin1, false, 4096, leaveOpen: true);
        int length = 0;
        while (await reader.ReadLineAsync(Token) is { Length: > 0 } header)
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(header["Content-Length:".Length..]);
        }
        Assert.True(length > 0);
        var body = new char[length];
        Assert.Equal(length, await reader.ReadBlockAsync(body.AsMemory(), Token));
        return new string(body);
    }
}
