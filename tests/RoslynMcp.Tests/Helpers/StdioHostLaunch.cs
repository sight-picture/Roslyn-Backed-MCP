using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using RoslynMcp.Host.Stdio;
using RoslynMcp.Host.Stdio.Diagnostics;

namespace RoslynMcp.Tests.Helpers;

/// <summary>
/// One launched production host (<c>dotnet RoslynMcp.Host.Stdio.dll</c>, so it runs with the host's own
/// runtimeconfig) with captured stdout/stderr. Always isolated: the state root must live under
/// <see cref="TestTempRoot.Current"/> and the sink variable is set or removed explicitly, so an inherited
/// developer value can never change a result or send logs to the real per-user directory.
/// </summary>
internal sealed class StdioHostLaunch : IAsyncDisposable
{
    private readonly Task _pumps;

    private StdioHostLaunch(Process process)
    {
        Process = process;
        _pumps = Task.WhenAll(
            PumpLinesAsync(process.StandardOutput, Stdout),
            PumpLinesAsync(process.StandardError, Stderr));
    }

    public Process Process { get; }

    public CapturedLineStream Stdout { get; } = new();

    public CapturedLineStream Stderr { get; } = new();

    public static StdioHostLaunch Start(
        string stateRoot,
        string workingDirectory,
        string? sinkValue,
        IReadOnlyDictionary<string, string>? extraEnvironment = null) =>
        Launch(CreateStartInfo("dotnet", stateRoot, workingDirectory, sinkValue), extraEnvironment);

    /// <summary>
    /// Launches the host with the muxer of <paramref name="dotnetRoot"/>, so the runtime and every SDK the
    /// server can see come from that installation. The inherited locator and MSBuild variables are removed:
    /// this test process's own MSBuild registration exports some of them, and any of them would let the
    /// child find the machine's SDK.
    /// </summary>
    public static StdioHostLaunch StartOnDotnetRoot(
        string dotnetRoot,
        string stateRoot,
        string workingDirectory,
        string? sinkValue,
        IReadOnlyDictionary<string, string> extraEnvironment)
    {
        var muxer = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var startInfo = CreateStartInfo(muxer, stateRoot, workingDirectory, sinkValue);
        var environment = startInfo.Environment;
        foreach (var variable in new[]
        {
            "DOTNET_HOST_PATH",
            "DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR",
            "MSBUILD_EXE_PATH",
            "MSBuildExtensionsPath",
            "MSBuildSDKsPath",
            "DOTNET_ROLL_FORWARD",
        })
        {
            environment.Remove(variable);
        }

        environment["DOTNET_ROOT"] = dotnetRoot;
        environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        // Prepended, not filtered: MSBuildLocator takes the first PATH entry that holds dotnet.
        environment["PATH"] = dotnetRoot + Path.PathSeparator + environment["PATH"];
        return Launch(startInfo, extraEnvironment);
    }

    private static ProcessStartInfo CreateStartInfo(
        string dotnet,
        string stateRoot,
        string workingDirectory,
        string? sinkValue)
    {
        Assert.IsTrue(
            Path.GetFullPath(stateRoot).StartsWith(Path.GetFullPath(TestTempRoot.Current), StringComparison.OrdinalIgnoreCase),
            "A wire test must isolate XDG_STATE_HOME under the test temp root.");
        var hostDll = typeof(HostAssemblyMarker).Assembly.Location;
        Assert.IsTrue(File.Exists(hostDll), $"Build the host before the wire test: {hostDll}");
        var startInfo = new ProcessStartInfo(dotnet, $"\"{hostDll}\"")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var environment = startInfo.Environment;
        environment["XDG_STATE_HOME"] = stateRoot;
        if (sinkValue is null)
        {
            environment.Remove(ServerObservabilityOptions.EnvironmentVariableName);
        }
        else
        {
            environment[ServerObservabilityOptions.EnvironmentVariableName] = sinkValue;
        }

        foreach (var variable in new[]
        {
            JsonLinesRetentionOptions.MaxSegmentBytesVariable,
            JsonLinesRetentionOptions.MaxSegmentsVariable,
            JsonLinesRetentionOptions.RetentionDaysVariable,
            JsonLinesRetentionOptions.MaxTotalBytesVariable,
        })
        {
            environment.Remove(variable);
        }

        return startInfo;
    }

    private static StdioHostLaunch Launch(ProcessStartInfo startInfo, IReadOnlyDictionary<string, string>? extraEnvironment)
    {
        foreach (var (name, value) in extraEnvironment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        var process = new Process { StartInfo = startInfo };
        Assert.IsTrue(process.Start());
        return new StdioHostLaunch(process);
    }

    public async Task InitializeAsync()
    {
        await WriteMessageAsync(
            Process,
            """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2026-07-28","capabilities":{},"clientInfo":{"name":"wire-test","version":"1.0"}}}
            """);
        await WaitForResponseAsync(Stdout, id: 1);
        await WriteMessageAsync(
            Process,
            """
            {"jsonrpc":"2.0","method":"notifications/initialized","params":{}}
            """);
    }

    public async Task<JsonDocument> ReadServerInfoAsync(int id)
    {
        await WriteMessageAsync(
            Process,
            $$$$"""
            {"jsonrpc":"2.0","id":{{{{id}}}},"method":"tools/call","params":{"name":"server_info","arguments":{}}}
            """);
        return ParseToolPayload(await WaitForResponseAsync(Stdout, id));
    }

    /// <summary>
    /// Calls one tool and returns its <c>isError</c> flag and parsed text payload. Workspace tools start
    /// the BuildHost, so the caller names the response deadline.
    /// </summary>
    public async Task<(bool IsError, JsonDocument Payload)> CallToolAsync(
        int id,
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        TimeSpan timeout)
    {
        var request = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new Dictionary<string, object?> { ["name"] = toolName, ["arguments"] = arguments },
        };
        await WriteMessageAsync(Process, JsonSerializer.Serialize(request));
        var response = await Stdout.WaitForMatchAsync(
            line => HasResponseId(line, id),
            $"MCP response id {id} ({toolName})",
            timeout);
        using var document = JsonDocument.Parse(response);
        var result = document.RootElement.GetProperty("result");
        var isError = result.TryGetProperty("isError", out var flag) && flag.ValueKind == JsonValueKind.True;
        return (isError, ParseToolPayload(response));
    }

    /// <summary>Exit code once the process exits within <paramref name="timeout"/>; null when it is still running.</summary>
    public async Task<int?> WaitForExitAsync(TimeSpan timeout)
    {
        try
        {
            await Process.WaitForExitAsync().WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            return null;
        }

        await _pumps;
        return Process.ExitCode;
    }

    public async Task StopAsync()
    {
        await StopProcessAsync(Process);
        await _pumps;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Process.Dispose();
    }

    public static JsonDocument ParseToolPayload(string response)
    {
        using var document = JsonDocument.Parse(response);
        var text = document.RootElement
            .GetProperty("result")
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString();
        Assert.IsNotNull(text);
        return JsonDocument.Parse(text);
    }

    public static bool HasResponseId(string message, int id)
    {
        using var document = JsonDocument.Parse(message);
        return document.RootElement.TryGetProperty("id", out var responseId) &&
            responseId.ValueKind == JsonValueKind.Number &&
            responseId.GetInt32() == id;
    }

    public static async Task WriteMessageAsync(Process process, string json)
    {
        await process.StandardInput.WriteLineAsync(json);
        await process.StandardInput.FlushAsync();
    }

    public static async Task<string> WaitForResponseAsync(
        CapturedLineStream messages,
        int id) =>
        await messages.WaitForMatchAsync(
            message => HasResponseId(message, id),
            $"MCP response id {id}",
            TimeSpan.FromSeconds(20));

    public static async Task WaitForLineAsync(
        CapturedLineStream lines,
        string expectedText) =>
        _ = await lines.WaitForMatchAsync(
            line => line.Contains(expectedText, StringComparison.Ordinal),
            $"stderr marker '{expectedText}'",
            TimeSpan.FromSeconds(20));

    private static async Task StopProcessAsync(Process process)
    {
        if (process.HasExited)
        {
            return;
        }

        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    private static async Task PumpLinesAsync(StreamReader reader, CapturedLineStream destination)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                destination.Add(line);
            }
        }

        destination.Complete();
    }
}

/// <summary>Lines captured from one host stream, replayable and awaitable.</summary>
internal sealed class CapturedLineStream
{
    private readonly ConcurrentQueue<string> _history = new();
    private readonly Channel<string> _arrivals = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
        });

    public void Add(string line)
    {
        _history.Enqueue(line);
        Assert.IsTrue(_arrivals.Writer.TryWrite(line));
    }

    public void Complete() => _arrivals.Writer.TryComplete();

    public string[] Snapshot() => _history.ToArray();

    public async Task<string> WaitForMatchAsync(
        Func<string, bool> predicate,
        string description,
        TimeSpan timeout)
    {
        using var timeoutSource = new CancellationTokenSource(timeout);
        try
        {
            await foreach (var line in _arrivals.Reader.ReadAllAsync(timeoutSource.Token))
            {
                if (predicate(line))
                {
                    return line;
                }
            }
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
        }

        var snapshot = Snapshot();
        var boundaryMatch = snapshot.FirstOrDefault(predicate);
        if (boundaryMatch is not null)
        {
            return boundaryMatch;
        }

        Assert.Fail(
            $"Timed out waiting for {description}. " +
            $"Captured before the timeout boundary={string.Join(" | ", snapshot)}");
        return string.Empty;
    }
}
