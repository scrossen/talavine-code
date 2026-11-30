using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Talavine.TestSupport;
using Xunit.Abstractions;

namespace SwarmCode.Tests;

/// <summary>Runs the real console entry point; the capture hook blocks before a lane can run.</summary>
public sealed class OneShotPromptProcessTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, "\n")]
    [InlineData(false, "\r\n")]
    [InlineData(true, "\n")]
    [InlineData(true, "\r\n")]
    public async Task One_shot_preserves_decoded_prompt_text_at_the_actual_hook_boundary(bool argument, string newline)
    {
        var expected = " \tif (left < right && right > 0) return;" + newline
            + "  C:\\temp\\file says \"hello\"; literal \\n; e\u0301 / \u00e9 / \U0001f9ea\t " + newline + newline;
        var result = await RunAsync(argument ? expected : null, argument ? "different stdin must not replace the argument" : expected);

        Assert.Equal(1, result.ExitCode); // The deliberate hook block is a failed turn, never a model answer.
        Assert.Contains("A UserPromptSubmit hook blocked this message", result.Stderr);
        Assert.NotNull(result.Payload);
        using var payload = JsonDocument.Parse(result.Payload);
        Assert.Equal("UserPromptSubmit", payload.RootElement.GetProperty("event").GetString());
        Assert.Equal(expected, payload.RootElement.GetProperty("prompt").GetString());
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, " \t\r\n\n")]
    [InlineData(true, "")]
    [InlineData(true, " \t\r\n\n")]
    public async Task Blank_input_is_rejected_before_the_hook_and_explicit_blank_does_not_fall_back_to_stdin(bool argument, string blank)
    {
        var result = await RunAsync(argument ? blank : null, argument ? "must not become a prompt" : blank);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("-p requires prompt text", result.Stderr);
        Assert.Null(result.Payload);
    }

    private async Task<ProbeResult> RunAsync(string? argument, string stdin)
    {
        using var scratch = TestTempDirectory.Create("cli-prompt-entrypoint");
        var home = scratch.Combine("profile");
        var repo = scratch.Combine("repo");
        var capture = scratch.Combine("prompt.json");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(repo);
        // All text is synthetic. One explicit lane skips DefaultLaneSeeder's CLI/key discovery;
        // no key is configured, and UserPromptSubmit returns before orchestration.
        var captureCommand = OperatingSystem.IsWindows()
            ? $"\"{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "findstr.exe")}\" \"^\" > \"{capture}\" & exit /b 2"
            : $"/bin/cat > '{capture.Replace("'", "'\\''")}' ; exit 2";
        await File.WriteAllTextAsync(Path.Combine(home, "settings.json"), JsonSerializer.Serialize(new
        {
            CodingLanes = new { DefaultLane = "capture-only", Lanes = new[] { new { Name = "capture-only", Provider = "OpenAI", Model = "never-dispatched" } } },
            Coding = new { Hooks = new { UserPromptSubmit = new[] { new { Command = captureCommand, TimeoutSeconds = 5 } } } },
            // Even an unexpected hook failure has no configured key or external provider endpoint.
            LlmProviders = new
            {
                OpenAI = new { Endpoint = "http://127.0.0.1:1/v1" },
                Ollama = new { Endpoint = "http://127.0.0.1:1" },
            },
        }));

        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrWhiteSpace(host) || !File.Exists(host))
            host = Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        Assert.True(Path.IsPathFullyQualified(host) && File.Exists(host), "An explicit dotnet test host is required for the console subprocess.");
        var testAssembly = typeof(OneShotPromptProcessTests).Assembly.Location;
        var start = new ProcessStartInfo(host)
        {
            WorkingDirectory = repo, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        // Use the test graph's resolved runtime/dependencies, but execute the unmodified production
        // console assembly's entry point. No test helper reproduces Program's prompt handling.
        foreach (var item in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
                     "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), typeof(CliOptions).Assembly.Location,
                     "--repo", repo, "--temporary", "--no-handoff", "--lane", "capture-only", "-p" })
            start.ArgumentList.Add(item);
        if (argument is not null) start.ArgumentList.Add(argument);

        // Inherit only runtime/OS plumbing, never user API keys, app configuration or CLI sign-ins.
        var inherited = new[] { "DOTNET_ROOT", "SystemRoot", "WINDIR", "COMSPEC", "TMP", "TEMP", "TMPDIR" }
            .Select(name => (name, value: Environment.GetEnvironmentVariable(name))).Where(x => x.value is not null).ToArray();
        start.Environment.Clear();
        foreach (var (name, value) in inherited) start.Environment[name] = value;
        start.Environment["SWARMCODE_HOME"] = home;
        start.Environment["PATH"] = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.System) : "/usr/bin:/bin";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        using var process = new Process { StartInfo = start };
        var started = false;
        Task<string>? stdout = null;
        Task<string>? stderr = null;
        try
        {
            Assert.True(started = process.Start());
            TestTempRoot.RetainDirectoryForProcess(scratch.Path, process.Id);
            stdout = process.StandardOutput.ReadToEndAsync();
            stderr = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteAsync(stdin);
            process.StandardInput.Close(); // Write, not WriteLine: the fixture supplies its exact newlines.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            var result = new ProbeResult(process.ExitCode, await stdout, await stderr,
                File.Exists(capture) ? await File.ReadAllTextAsync(capture) : null);
            output.WriteLine($"console exit: {result.ExitCode}; captured: {result.Payload ?? "<none>"}");
            output.WriteLine(result.Stderr);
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

    private sealed record ProbeResult(int ExitCode, string Stdout, string Stderr, string? Payload);
}
