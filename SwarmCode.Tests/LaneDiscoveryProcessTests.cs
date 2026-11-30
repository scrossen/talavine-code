using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.LocalRuntime;
using Talavine.TestSupport;
using Xunit.Abstractions;

namespace SwarmCode.Tests;

/// <summary>Exercises the production console against metadata-only, synthetic loopback inventory.</summary>
public sealed class LaneDiscoveryProcessTests(ITestOutputHelper output)
{
    private const string ToolModel = "fixture/tool:latest";
    private const string NonToolModel = "fixture/embedding:latest";
    private const string CloudAlias = "fixture/remote-alias:latest";

    [Fact]
    public async Task List_lanes_refreshes_installed_models_and_keeps_configured_order_and_default()
    {
        var result = await RunAsync(["--list-lanes"]);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Ollama/" + ToolModel, result.Stdout);
        Assert.DoesNotContain(NonToolModel, result.Stdout);
        Assert.DoesNotContain(CloudAlias, result.Stdout);
        var lines = result.Stdout.Split('\n');
        Assert.True(Array.FindIndex(lines, l => l.Contains("OpenAI/first-model"))
                    < Array.FindIndex(lines, l => l.Contains("OpenAI/default-model")));
        Assert.Contains("* configured", result.Stdout);
        Assert.Contains("(* = default lane)", result.Stdout);
        AssertMetadataOnly(result, expectedRequests: 5);
        Assert.Null(result.CapturedPrompt);
    }

    [Fact]
    public async Task Explicit_discovered_lane_reaches_the_ordinary_blocking_prompt_hook()
    {
        var result = await RunAsync(["--lane", LaneName(ToolModel), "-p", "synthetic reading task"]);
        Assert.Equal(1, result.ExitCode); // The intentional hook block, never an inference result.
        Assert.Contains("A UserPromptSubmit hook blocked this message", result.Stderr);
        Assert.NotNull(result.CapturedPrompt);
        using var captured = JsonDocument.Parse(result.CapturedPrompt);
        Assert.Equal("UserPromptSubmit", captured.RootElement.GetProperty("event").GetString());
        Assert.Equal("synthetic reading task", captured.RootElement.GetProperty("prompt").GetString());
        AssertMetadataOnly(result, expectedRequests: 5);
    }

    [Theory]
    [InlineData(NonToolModel)]
    [InlineData(CloudAlias)]
    public async Task Explicit_ineligible_discovered_lane_is_rejected_without_a_prompt_hook(string model)
    {
        var result = await RunAsync(["--lane", LaneName(model), "-p", "must not run"]);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown lane", result.Stderr);
        Assert.Null(result.CapturedPrompt);
        AssertMetadataOnly(result, expectedRequests: 5);
    }

    [Fact]
    public async Task Disabled_source_keeps_configured_lanes_and_makes_no_inventory_request()
    {
        var result = await RunAsync(["--list-lanes"], disabled: true);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("OpenAI/default-model", result.Stdout);
        Assert.DoesNotContain("Ollama/", result.Stdout);
        AssertMetadataOnly(result, expectedRequests: 0);
    }

    [Fact]
    public async Task Unavailable_inventory_keeps_configured_lanes_without_automatic_local_routes()
    {
        var result = await RunAsync(["--list-lanes"], unavailable: true);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("OpenAI/default-model", result.Stdout);
        Assert.DoesNotContain("Ollama/", result.Stdout);
        AssertMetadataOnly(result, expectedRequests: 1);
        Assert.All(result.Requests, r => Assert.Equal("GET /api/version", r));
    }

    [Fact]
    public async Task Empty_inventory_preserves_configured_only_functionality()
    {
        var result = await RunAsync(["--list-lanes"], empty: true);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("* configured", result.Stdout);
        Assert.Contains("OpenAI/first-model", result.Stdout);
        Assert.DoesNotContain("Ollama/", result.Stdout);
        AssertMetadataOnly(result, expectedRequests: 2);
        Assert.Null(result.CapturedPrompt);
    }

    [Fact]
    public async Task Configured_lane_keeps_its_fast_path_to_the_prompt_hook()
    {
        var result = await RunAsync(["--lane", "configured", "-p", "synthetic configured task"]);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("A UserPromptSubmit hook blocked this message", result.Stderr);
        Assert.NotNull(result.CapturedPrompt);
        AssertMetadataOnly(result, expectedRequests: 0);
    }

    [Fact]
    public async Task Malformed_sources_fail_closed_without_leaking_the_document()
    {
        var result = await RunAsync(["--list-lanes"], malformed: true);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Lane inventory could not be read", result.Stderr);
        Assert.DoesNotContain("private-fixture-sentinel", result.Stderr + result.Stdout);
        Assert.DoesNotContain("JsonException", result.Stderr);
        AssertMetadataOnly(result, expectedRequests: 0);
        Assert.Null(result.CapturedPrompt);
    }

    [Fact]
    public async Task Unresponsive_inventory_is_bounded_and_does_not_offer_automatic_routes()
    {
        var elapsed = Stopwatch.StartNew();
        var result = await RunAsync(["--list-lanes"], stall: true);
        Assert.Equal(0, result.ExitCode);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(12), "Metadata discovery must remain bounded.");
        Assert.DoesNotContain("Ollama/", result.Stdout);
        Assert.Contains("OpenAI/default-model", result.Stdout);
        AssertMetadataOnly(result, expectedRequests: 1);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("--version")]
    public async Task Help_and_version_remain_inert(string flag)
    {
        var result = await RunAsync([flag]);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Talavine Code", result.Stdout);
        AssertMetadataOnly(result, expectedRequests: 0);
        Assert.Null(result.CapturedPrompt);
    }

    private static string LaneName(string model) => OllamaCodingLanes.Merge([], "http://127.0.0.1:1",
        [new OllamaInstalledModel(model, "fixture-digest", 100, ["tools"], true)], [], false).Single().Name;

    private static void AssertMetadataOnly(ProbeResult result, int expectedRequests)
    {
        Assert.Empty(result.UnexpectedRequests);
        Assert.Equal(expectedRequests, result.Requests.Length);
        Assert.All(result.Requests, request => Assert.Contains(request,
            new[] { "GET /api/version", "GET /api/tags", "POST /api/show" }));
    }

    private async Task<ProbeResult> RunAsync(string[] arguments, bool disabled = false,
        bool unavailable = false, bool empty = false, bool malformed = false, bool stall = false)
    {
        using var scratch = TestTempDirectory.Create("cli-lane-discovery");
        await using var inventory = new InventoryServer(unavailable, empty, stall);
        var home = scratch.Combine("profile");
        var repo = scratch.Combine("repo");
        var capture = scratch.Combine("prompt.json");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(repo);
        var captureCommand = OperatingSystem.IsWindows()
            ? $"\"{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "findstr.exe")}\" \"^\" > \"{capture}\" & exit /b 2"
            : $"/bin/cat > '{capture.Replace("'", "'\\''")}' ; exit 2";
        // Explicit synthetic lanes suppress CLI/key seeding. There is no credential, live profile or remote endpoint.
        await File.WriteAllTextAsync(Path.Combine(home, "settings.json"), JsonSerializer.Serialize(new
        {
            CodingLanes = new { DefaultLane = "configured", Lanes = new[]
            {
                new { Name = "configured", Provider = "OpenAI", Model = "default-model", Priority = 10 },
                new { Name = "first", Provider = "OpenAI", Model = "first-model", Priority = 1 },
            } },
            Coding = new { Hooks = new { UserPromptSubmit = new[] { new { Command = captureCommand, TimeoutSeconds = 5 } } } },
            LlmProviders = new
            {
                OpenAI = new { Endpoint = inventory.Endpoint },
                Ollama = new { Endpoint = inventory.Endpoint, AutoPullMissingModels = false },
            },
        }));
        if (disabled)
            await File.WriteAllTextAsync(Path.Combine(home, "model-sources.json"), JsonSerializer.Serialize(new
            {
                revision = 0, sources = new[] { new { id = "fixture-ollama", name = "ollama", kind = "Ollama",
                    endpoint = inventory.Endpoint, model = ToolModel, requiresApiKey = false, enabled = false } },
            }));
        if (malformed)
            await File.WriteAllTextAsync(Path.Combine(home, "model-sources.json"), "private-fixture-sentinel{");

        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrWhiteSpace(host) || !File.Exists(host))
            host = Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        Assert.True(Path.IsPathFullyQualified(host) && File.Exists(host), "An explicit dotnet test host is required.");
        var assembly = typeof(LaneDiscoveryProcessTests).Assembly.Location;
        var start = new ProcessStartInfo(host)
        {
            WorkingDirectory = repo, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(assembly, ".runtimeconfig.json"),
                     "--depsfile", Path.ChangeExtension(assembly, ".deps.json"), typeof(CliOptions).Assembly.Location,
                     "--repo", repo, "--temporary", "--no-handoff" }.Concat(arguments))
            start.ArgumentList.Add(arg);
        var inherited = new[] { "DOTNET_ROOT", "SystemRoot", "WINDIR", "COMSPEC", "TMP", "TEMP", "TMPDIR" }
            .Select(name => (name, value: Environment.GetEnvironmentVariable(name))).Where(x => x.value is not null).ToArray();
        start.Environment.Clear();
        foreach (var (name, value) in inherited) start.Environment[name] = value;
        start.Environment["SWARMCODE_HOME"] = home;
        start.Environment["PATH"] = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.System) : "/usr/bin:/bin";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var process = new Process { StartInfo = start };
        var started = false;
        Task<string>? stdout = null, stderr = null;
        try
        {
            Assert.True(started = process.Start());
            TestTempRoot.RetainDirectoryForProcess(scratch.Path, process.Id);
            stdout = process.StandardOutput.ReadToEndAsync();
            stderr = process.StandardError.ReadToEndAsync();
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await process.WaitForExitAsync(timeout.Token);
            var result = new ProbeResult(process.ExitCode, await stdout, await stderr,
                File.Exists(capture) ? await File.ReadAllTextAsync(capture) : null,
                inventory.Requests.ToArray(), inventory.Unexpected.ToArray());
            output.WriteLine(JsonSerializer.Serialize(result));
            return result;
        }
        finally
        {
            if (started)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                if (stdout is not null) await stdout;
                if (stderr is not null) await stderr;
            }
        }
    }

    private sealed record ProbeResult(int ExitCode, string Stdout, string Stderr, string? CapturedPrompt,
        string[] Requests, string[] UnexpectedRequests);

    private sealed class InventoryServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task worker;
        private readonly bool unavailable, empty, stall;
        public ConcurrentQueue<string> Requests { get; } = new();
        public ConcurrentQueue<string> Unexpected { get; } = new();
        public string Endpoint { get; }

        public InventoryServer(bool unavailable, bool empty, bool stall)
        {
            this.unavailable = unavailable; this.empty = empty; this.stall = stall;
            listener.Start();
            Endpoint = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
            worker = ServeAsync();
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    using var stream = client.GetStream();
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    using var reader = new StreamReader(stream, Encoding.UTF8, false, leaveOpen: true);
                    var first = (await reader.ReadLineAsync(readTimeout.Token))?.Split(' ');
                    if (first is not { Length: >= 2 }) continue;
                    var request = first[0] + " " + first[1];
                    Requests.Enqueue(request);
                    var length = 0;
                    var chunked = false;
                    string? host = null;
                    while (await reader.ReadLineAsync(readTimeout.Token) is { Length: > 0 } header)
                    {
                        if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            length = int.Parse(header[15..].Trim());
                        if (header.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = header[5..].Trim();
                        if (header.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase))
                            chunked = header.Contains("chunked", StringComparison.OrdinalIgnoreCase);
                    }
                    var body = new StringBuilder(); // Fixture JSON is ASCII; support HttpClient's chunked JSON content.
                    if (chunked)
                    {
                        while (true)
                        {
                            var chunkSize = Convert.ToInt32(await reader.ReadLineAsync(readTimeout.Token), 16);
                            if (chunkSize == 0) { await reader.ReadLineAsync(readTimeout.Token); break; }
                            if (chunkSize < 0 || body.Length + chunkSize > 16384) throw new InvalidDataException("Oversized fixture request.");
                            var chunk = new char[chunkSize];
                            if (await reader.ReadBlockAsync(chunk.AsMemory(), readTimeout.Token) != chunkSize)
                                throw new EndOfStreamException("The fixture chunk ended early.");
                            body.Append(chunk);
                            await reader.ReadLineAsync(readTimeout.Token);
                        }
                    }
                    else if (length > 0)
                    {
                        if (length > 16384) throw new InvalidDataException("Oversized fixture request.");
                        var content = new char[length];
                        if (await reader.ReadBlockAsync(content.AsMemory(), readTimeout.Token) != length)
                            throw new EndOfStreamException("The fixture request body ended early.");
                        body.Append(content);
                    }
                    var validHost = host == new Uri(Endpoint).Authority;
                    string response;
                    var status = 200;
                    if (!validHost) { Unexpected.Enqueue("host: " + host); status = 500; response = "{}"; }
                    else if (request is not ("GET /api/version" or "GET /api/tags" or "POST /api/show"))
                    { Unexpected.Enqueue(request); status = 500; response = "{}"; }
                    else if (stall) { await Task.Delay(Timeout.Infinite, stop.Token); return; }
                    else if (unavailable) { status = 503; response = "{}"; }
                    else if (request == "GET /api/version") response = "{\"version\":\"fixture\"}";
                    else if (request == "GET /api/tags") response = JsonSerializer.Serialize(new
                    {
                        models = (empty ? Array.Empty<string>() : [ToolModel, NonToolModel, CloudAlias])
                            .Select(name => new { name, digest = "fixture-digest", size = 100, capabilities = new[] { "tools" } }),
                    });
                    else if (request == "POST /api/show")
                    {
                        using var parsed = JsonDocument.Parse(body.ToString());
                        var model = parsed.RootElement.GetProperty("model").GetString();
                        response = model switch
                        {
                            ToolModel => "{\"capabilities\":[\"tools\"]}",
                            NonToolModel => "{\"capabilities\":[\"embedding\"]}",
                            CloudAlias => "{\"capabilities\":[\"tools\"],\"remote_host\":\"https://remote.invalid\"}",
                            _ => "{}",
                        };
                        if (model is not (ToolModel or NonToolModel or CloudAlias)) Unexpected.Enqueue("show model: " + model);
                    }
                    else { Unexpected.Enqueue(request); status = 500; response = "{}"; }
                    var bytes = Encoding.UTF8.GetBytes(response);
                    var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} fixture\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headers, readTimeout.Token);
                    await stream.WriteAsync(bytes, readTimeout.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel(); listener.Stop();
            try { await worker.WaitAsync(TimeSpan.FromSeconds(6)); }
            finally { stop.Dispose(); }
        }
    }
}
