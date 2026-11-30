using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Coding.Computer;
using Xunit.Abstractions;

namespace SwarmCore.Coding.Tests;

public sealed class ChromeReadTimeoutTests(ITestOutputHelper output)
{
    private sealed class InstalledChromeTheoryAttribute : TheoryAttribute
    {
        public InstalledChromeTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable("SWARMCODE_CHROME_SESSION_PROOF") != "1")
                Skip = "Set SWARMCODE_CHROME_SESSION_PROOF=1 to run against installed Chrome.";
        }
    }

    private sealed class DiagnosticLog : ILogger<ChromeComputerSession>
    {
        public bool Throw { get; init; }
        public readonly ConcurrentQueue<string> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue(formatter(state, exception));
            if (Throw) throw new InvalidOperationException("synthetic private log sink detail");
        }
    }

    private sealed class FinalDiagnostics(DiagnosticLog log, ConcurrentQueue<ChromeProtocolTrace> trace, ITestOutputHelper output) : IDisposable
    {
        public void Dispose()
        {
            output.WriteLine(System.Text.Json.JsonSerializer.Serialize(log.Entries));
            output.WriteLine(System.Text.Json.JsonSerializer.Serialize(trace));
        }
    }

    private sealed class SessionCleanup(ChromeComputerSession session, Func<ChromeSessionReuseTests.ThrowingDisposeClient?> client,
        bool expectedFailure) : IAsyncDisposable
    {
        private bool disposed;
        public bool Failed { get; private set; }
        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            try { await session.DisposeAsync(); }
            catch (IOException) when (expectedFailure) { Failed = true; }
            finally
            {
                // Only this fixture has the exact underlying owner. Production cannot infer
                // release after a throwing wrapper and must keep that scope quarantined.
                if (client() is { FailBeforeRelease: true } wrapper) wrapper.Inner.Dispose();
            }
        }
    }

    [InstalledChromeTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "InstalledChrome")]
    public async Task Capture_change_categories_reach_host_logs_without_page_values_or_input(bool throwingLog)
    {
        using var owned = Talavine.TestSupport.TestTempDirectory.Create("chrome-layout-diagnostic");
        await using var fixture = new FreezeFixture();
        using var launcher = await Playwright.CreateAsync();
        await using var browser = await launcher.Chromium.LaunchPersistentContextAsync(owned.Path, new()
        {
            Channel = "chrome", Headless = true,
            Args = ["--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1"],
        });
        var page = Assert.Single(browser.Pages);
        var url = fixture.MainUrl + "?credential=private-query-value";
        await page.GotoAsync(url);
        var log = new DiagnosticLog { Throw = throwingLog };
        var commands = new ConcurrentQueue<string>();
        await using var session = new ChromeComputerSession(
            Options.Create(new CodingComputerOptions { PersonalChromeUserDataDirectory = owned.Path }), Playwright.CreateAsync, logger: log,
            protocolCommand: commands.Enqueue);
        var tab = (await session.ListAsync()).Single(t => t.Url == fixture.MainUrl);
        var previous = (await session.ObserveAsync(tab.Id)).Screenshot;
        await page.EvaluateAsync("""
            () => { let n = 0; const button = document.querySelector('button');
                Object.defineProperty(window, 'devicePixelRatio', { configurable: true,
                    get() { button.title = 'private-changing-title-' + (++n); return 1; } }); }
            """);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.ObserveAsync(tab.Id));
        Assert.Equal("layout-changed-during-capture", error.Message);
        Assert.Equal(3, log.Entries.Count(e => e.Contains("layout changes: Labels")));
        Assert.DoesNotContain(log.Entries, e => e.Contains("private") || e.Contains(url)
            || e.Contains("__swarmComputerDocumentIdentity"));
        commands.Clear();
        var rejected = await session.ActAsync(new(previous.SessionId, previous.SurfaceId,
            previous.ObservationId, [new("click") { X = 25, Y = 25 }]));
        Assert.False(rejected.Succeeded);
        Assert.Equal(0, rejected.CompletedActions);
        Assert.False(rejected.OutcomeUncertain);
        Assert.DoesNotContain(commands, command => command.StartsWith("Input.", StringComparison.Ordinal));
        Assert.Equal(0, fixture.Mutations);
    }

    [InstalledChromeTheory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, true, false, true, false)]
    [InlineData(false, true, false, false, true)]
    [Trait("Category", "InstalledChrome")]
    public async Task Abandoning_a_selected_renderer_preserves_both_tabs_and_requires_fresh_evidence(
        bool cancel, bool throwingCleanup, bool cancelAttachment, bool actRead, bool beforeRelease)
    {
        // New synthetic profile and loopback fixture only. Neither the user's Chrome nor a
        // previously failed observation is used. Launcher's client owns final browser shutdown.
        using var owned = Talavine.TestSupport.TestTempDirectory.Create("chrome-read-timeout");
        await using var fixture = new FreezeFixture();
        using var launcher = await Playwright.CreateAsync();
        await using var browser = await launcher.Chromium.LaunchPersistentContextAsync(owned.Path, new()
        {
            Channel = "chrome", Headless = true,
            Args = ["--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1"],
        });
        var main = Assert.Single(browser.Pages);
        var stalled = await browser.NewPageAsync();
        await main.GotoAsync(fixture.MainUrl);
        await stalled.GotoAsync(fixture.StalledUrl);
        var creations = 0;
        ChromeSessionReuseTests.ThrowingDisposeClient? throwing = null;
        async Task<IPlaywright> NewAutomation()
        {
            creations++;
            var inner = await Playwright.CreateAsync();
            if (!throwingCleanup || creations != 1) return inner;
            var wrapper = System.Reflection.DispatchProxy.Create<IPlaywright, ChromeSessionReuseTests.ThrowingDisposeClient>();
            throwing = (ChromeSessionReuseTests.ThrowingDisposeClient)(object)wrapper;
            throwing.Inner = inner;
            throwing.FailBeforeRelease = beforeRelease;
            return wrapper;
        }
        var commands = new ConcurrentQueue<string>();
        var trace = new ConcurrentQueue<ChromeProtocolTrace>();
        var log = new DiagnosticLog { Throw = throwingCleanup };
        using var finalDiagnostics = new FinalDiagnostics(log, trace, output);
        var options = Options.Create(new CodingComputerOptions { PersonalChromeUserDataDirectory = owned.Path });
        var session = new ChromeComputerSession(options, NewAutomation, log,
            cleanupTimeout: TimeSpan.FromSeconds(2),
            protocolCommand: commands.Enqueue, protocolTrace: trace.Enqueue);
        await using var cleanup = new SessionCleanup(session, () => throwing, throwingCleanup);
        var before = await session.ListAsync();
        var mainId = before.Single(t => t.Url == fixture.MainUrl).Id;
        var stalledId = before.Single(t => t.Url == fixture.StalledUrl).Id;
        var firstMain = (await session.ObserveAsync(mainId)).Screenshot;
        var firstStalled = cancelAttachment ? null : (await session.ObserveAsync(stalledId)).Screenshot;
        var staleClick = new ComputerActionBatch(firstMain.SessionId, firstMain.SurfaceId,
            firstMain.ObservationId, [new("click") { X = 25, Y = 25 }]);
        commands.Clear();
        await fixture.ArmAsync();
        await fixture.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(fixture.Ended.Task.IsCompleted);
        using var cancellation = new CancellationTokenSource();
        if (cancel) cancellation.CancelAfter(TimeSpan.FromMilliseconds(150));
        var elapsed = Stopwatch.StartNew();
        var readStartedAt = DateTimeOffset.UtcNow;
        if (actRead)
        {
            var action = await session.ActAsync(new(firstStalled!.SessionId, firstStalled.SurfaceId,
                firstStalled.ObservationId, [new("click") { X = 25, Y = 25 }]));
            Assert.False(action.Succeeded);
            Assert.Equal(0, action.CompletedActions);
            Assert.False(action.OutcomeUncertain);
            Assert.True(action.NoPhysicalAction);
            Assert.Equal("browser-action-timeout", action.Error);
        }
        else if (cancel)
        {
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.ObserveAsync(stalledId, cancellation.Token));
            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }
        else await Assert.ThrowsAsync<TimeoutException>(() => session.ObserveAsync(stalledId));
        var failedAt = DateTimeOffset.UtcNow;
        var failureElapsed = elapsed.Elapsed;
        Assert.True(failureElapsed < TimeSpan.FromSeconds(19), "Production read and separate cleanup bounds must both apply.");
        Assert.False(fixture.Ended.Task.IsCompleted); // Trusted acknowledgement proves real overlap.
        Assert.Equal(1, creations); // Failed request never creates a replacement or replays its read.
        Assert.False(main.IsClosed);
        Assert.False(stalled.IsClosed);
        Assert.Equal(before.Select(t => t.Id).Order(), (await session.ListAsync()).Select(t => t.Id).Order());
        Assert.Equal(0, fixture.Mutations);
        Assert.DoesNotContain("Target.closeTarget", commands);
        Assert.DoesNotContain("Browser.close", commands);
        var rejected = await session.ActAsync(staleClick);
        Assert.False(rejected.Succeeded);
        Assert.Equal(0, rejected.CompletedActions);
        Assert.False(rejected.OutcomeUncertain);
        Assert.Equal(1, creations);
        Assert.Equal(0, fixture.Mutations);

        // This is a separately requested read of the responsive second renderer. It can
        // attach only after the old generation's exact reads, forwards and cleanup drained.
        if (throwingCleanup)
        {
            await Assert.ThrowsAsync<IOException>(() => session.ObserveAsync(mainId));
            Assert.Equal(1, creations);
        }
        else
        {
            Assert.Contains("Responsive fixture", (await session.ObserveAsync(mainId)).VisibleText);
            Assert.Equal(2, creations);
        }
        Assert.False(fixture.Ended.Task.IsCompleted);
        await fixture.Ended.Task.WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(fixture.EndedAt > fixture.StartedAt);
        if (!throwingCleanup)
        {
            var recovered = (await session.ObserveAsync(stalledId)).Screenshot;
            Assert.NotEqual(firstMain.SessionId, recovered.SessionId);
        }
        Assert.Equal(0, fixture.Mutations);
        Assert.False(main.IsClosed);
        Assert.False(stalled.IsClosed);
        Assert.DoesNotContain("Target.closeTarget", commands);
        Assert.DoesNotContain("Browser.close", commands);
        Assert.Contains(log.Entries, e => e.Contains(cancelAttachment ? "Attachment" : actRead ? "Validation" : "Layout") && e.Contains(cancel ? "CanceledException" : "TimeoutException") && e.Contains("ms"));
        Assert.DoesNotContain(log.Entries, e => e.Contains("private") || e.Contains(fixture.MainUrl));
        if (throwingCleanup)
        {
            Assert.Equal(1, throwing!.DisposeCalls);
            Assert.Contains(log.Entries, e => e.Contains("cleanup") && e.Contains(nameof(InvalidOperationException)));
        }
        await cleanup.DisposeAsync();
        Assert.Equal(throwingCleanup, cleanup.Failed);
        output.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            cancel, throwingCleanup, cancelAttachment, actRead, beforeRelease, fixture.StartedAt, readStartedAt, failedAt,
            fixture.EndedAt, failureElapsedMilliseconds = failureElapsed.TotalMilliseconds,
            ownedProfile = owned.Path,
            tabIds = new[] { mainId, stalledId }, mutations = fixture.Mutations, automationCreations = creations,
            phases = log.Entries.ToArray(), commands = commands.Distinct().Order().ToArray(),
        }));
    }

    [InstalledChromeTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "InstalledChrome")]
    public async Task Blocked_cleanup_has_bounded_shared_disposal_and_blocks_replacement_until_release(bool sync)
    {
        using var owned = Talavine.TestSupport.TestTempDirectory.Create("chrome-blocked-cleanup");
        await using var fixture = new FreezeFixture();
        using var launcher = await Playwright.CreateAsync();
        await using var browser = await launcher.Chromium.LaunchPersistentContextAsync(owned.Path, new()
        {
            Channel = "chrome", Headless = true,
            Args = ["--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1"],
        });
        var original = Assert.Single(browser.Pages);
        await original.GotoAsync(fixture.MainUrl);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ChromeSessionReuseTests.ThrowingDisposeClient? wrapper = null;
        async Task<IPlaywright> NewAutomation()
        {
            var client = System.Reflection.DispatchProxy.Create<IPlaywright, ChromeSessionReuseTests.ThrowingDisposeClient>();
            wrapper = (ChromeSessionReuseTests.ThrowingDisposeClient)(object)client;
            wrapper.Inner = await Playwright.CreateAsync();
            wrapper.DisposeRelease = release;
            wrapper.DisposeEntered = entered;
            wrapper.ThrowAfterRelease = false;
            return client;
        }
        var options = Options.Create(new CodingComputerOptions { PersonalChromeUserDataDirectory = owned.Path });
        var first = new ChromeComputerSession(options, NewAutomation, cleanupTimeout: TimeSpan.FromMilliseconds(250));
        var id = (await first.ListAsync()).Single(t => t.Url == fixture.MainUrl).Id;
        await first.ObserveAsync(id);
        var replacementCreations = 0;
        await using var replacement = new ChromeComputerSession(options, async () =>
        { replacementCreations++; return await Playwright.CreateAsync(); });
        try
        {
            var elapsed = Stopwatch.StartNew();
            var firstDisposal = sync ? Task.Run(first.Dispose) : first.DisposeAsync().AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var secondDisposal = first.DisposeAsync().AsTask();
            var failure = await Assert.ThrowsAsync<IOException>(() => firstDisposal);
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => secondDisposal));
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3));
            Assert.False(first.CleanupCompletion.IsCompleted);
            Assert.Equal(1, wrapper!.DisposeCalls);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => first.ObserveAsync(id));
            await Assert.ThrowsAsync<IOException>(() => replacement.ObserveAsync(id));
            Assert.Equal(0, replacementCreations);
            Assert.False(original.IsClosed);
            Assert.Equal(0, fixture.Mutations);
            release.Set();
            await first.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("Responsive fixture", (await replacement.ObserveAsync(id)).VisibleText);
            Assert.Equal(1, replacementCreations);
            Assert.False(original.IsClosed);
        }
        finally
        {
            release.Set();
            await first.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class InstalledWindowsPreviewFactAttribute : FactAttribute
    {
        public InstalledWindowsPreviewFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("SWARMCODE_CHROME_SESSION_PROOF") != "1")
                Skip = "Requires Windows and the installed Chrome proof lane.";
        }
    }

    [InstalledWindowsPreviewFact]
    public async Task Cancelled_preview_wait_keeps_target_usable_and_generic_clients_cannot_attach_to_its_endpoint()
    {
        using var owned = Talavine.TestSupport.TestTempDirectory.Create("preview-input-ownership");
        await using var fixture = new FreezeFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var session = ChromeComputerSession.CreateTaskPreview(owned.Path, Playwright.CreateAsync);
        var target = await ((SwarmCore.Coding.Projects.ITaskPreviewBrowser)session).OpenAsync(new Uri(fixture.MainUrl), ct);
        var run = new SwarmCore.Coding.Projects.TaskPreviewRun(new("p", "task", "binding", owned.Path, "physical"), Guid.NewGuid(),
            1, DateTime.UnixEpoch, new Uri(fixture.MainUrl).GetLeftPart(UriPartial.Authority), target);
        var input = (SwarmCore.Coding.Projects.ITaskPreviewInputBrowser)session;
        var frame = await input.ObserveInputAsync(run, SwarmCore.Coding.Projects.TaskPreviewViewport.Desktop, _ => Task.CompletedTask, ct);
        var profile = Assert.Single(Directory.GetDirectories(owned.Path));
        using var marker = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(profile, "swarmcode-connection.json")));
        var endpoint = new Uri(marker.RootElement.GetProperty("Endpoint").GetString()!);
        foreach (var address in new[] { endpoint, new UriBuilder(endpoint) { Scheme = "ws", Port = endpoint.Port, Host = "localhost", Path = "/devtools/page/" + target }.Uri })
        {
            await using var generic = new ChromeComputerSession(Options.Create(new CodingComputerOptions { ChromeCdpEndpoint = address.AbsoluteUri }));
            await Assert.ThrowsAsync<ComputerOperationException>(() => generic.ObserveAsync(target, ct));
        }
        await Assert.ThrowsAsync<ComputerOperationException>(() => session.ObserveAsync(target, ct));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = input.ActInputAsync(run, new(frame.SessionId, frame.SurfaceId, frame.ObservationId, [new("wait") { WaitMilliseconds = 15000 }]),
            _ => Task.CompletedTask, _ => entered.TrySetResult(), stop.Token);
        await entered.Task.WaitAsync(ct);
        stop.Cancel();
        var cancelled = await waiting;
        Assert.False(cancelled.Succeeded);
        Assert.False(cancelled.OutcomeUncertain);
        Assert.True(cancelled.NoPhysicalAction);
        Assert.Equal(0, cancelled.CompletedActions);
        var fresh = await input.ObserveInputAsync(run, SwarmCore.Coding.Projects.TaskPreviewViewport.Desktop, _ => Task.CompletedTask, ct);
        var acted = await input.ActInputAsync(run, new(fresh.SessionId, fresh.SurfaceId, fresh.ObservationId, [new("click") { X = 15, Y = 15 }]),
            _ => Task.CompletedTask, _ => { }, ct);
        Assert.True(acted.Succeeded);
        Assert.Equal(1, fixture.Mutations);
    }

    [InstalledWindowsPreviewFact]
    public async Task Owned_preview_browser_exits_while_driver_cleanup_remains_quarantined()
    {
        using var owned = Talavine.TestSupport.TestTempDirectory.Create("preview-driver-quarantine");
        await using var fixture = new FreezeFixture();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IPlaywright> BlockedDriver()
        {
            var client = System.Reflection.DispatchProxy.Create<IPlaywright, ChromeSessionReuseTests.ThrowingDisposeClient>();
            var wrapper = (ChromeSessionReuseTests.ThrowingDisposeClient)(object)client;
            wrapper.Inner = await Playwright.CreateAsync();
            wrapper.DisposeRelease = release;
            wrapper.DisposeEntered = entered;
            wrapper.ThrowAfterRelease = false;
            return client;
        }
        var session = ChromeComputerSession.CreateTaskPreview(owned.Path, BlockedDriver, TimeSpan.FromMilliseconds(500));
        try
        {
            await ((SwarmCore.Coding.Projects.ITaskPreviewBrowser)session).OpenAsync(new Uri(fixture.MainUrl), default);
            var profile = Assert.Single(Directory.GetDirectories(owned.Path));
            using var marker = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(profile, "swarmcode-connection.json")));
            using var chrome = Process.GetProcessById(marker.RootElement.GetProperty("Pid").GetInt32());
            Assert.Equal(marker.RootElement.GetProperty("StartedUtcTicks").GetInt64(), chrome.StartTime.ToUniversalTime().Ticks);
            var disposal = session.DisposeAsync().AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<IOException>(() => disposal);
            Assert.False(session.CleanupCompletion.IsCompleted);
            await chrome.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(Directory.Exists(profile));
        }
        finally
        {
            release.Set();
            try { await session.DisposeAsync(); } catch (IOException) { }
            await session.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [InstalledWindowsPreviewFact]
    public async Task Dropping_only_the_preview_guard_closes_the_renderer_before_a_waiting_navigation_can_resume()
    {
        using var owned = Talavine.TestSupport.TestTempDirectory.Create("preview-guard-disconnect");
        await using var fixture = new FreezeFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var session = ChromeComputerSession.CreateTaskPreview(owned.Path, Playwright.CreateAsync);
        try
        {
            var browser = (SwarmCore.Coding.Projects.ITaskPreviewBrowser)session;
            var target = await browser.OpenAsync(new Uri(new Uri(fixture.MainUrl), "/guard-page"), deadline.Token);
            await fixture.GuardWaiting.Task.WaitAsync(deadline.Token);
            var field = typeof(ChromeComputerSession).GetField("_previewGuard",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var guard = Assert.IsType<ChromeDevToolsConnection>(field.GetValue(session));
            await guard.DisposeAsync();
            while ((await session.ListAsync(deadline.Token)).Any(tab => tab.Id == target))
                await Task.Delay(25, deadline.Token);
            fixture.ReleaseGuard.TrySetResult();
            Assert.Equal(0, fixture.ForeignDocuments);
        }
        finally { fixture.ReleaseGuard.TrySetResult(); }
    }

    private sealed class FreezeFixture : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private readonly Task server;
        private readonly HttpClient http = new();
        private int armed, mutations;
        public readonly TaskCompletionSource GuardWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseGuard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ForeignDocuments;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset StartedAt { get; private set; }
        public DateTimeOffset EndedAt { get; private set; }
        public int Mutations => Volatile.Read(ref mutations);
        public string MainUrl { get; }
        public string StalledUrl { get; }
        public FreezeFixture()
        {
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            MainUrl = $"http://127.0.0.1:{port}/main";
            StalledUrl = $"http://localhost:{port}/stalled"; // Separate site / renderer.
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            server = ServeAsync();
        }

        public async Task ArmAsync()
        {
            using var response = await http.PostAsync(new Uri(new Uri(MainUrl), "/arm"), null);
            response.EnsureSuccessStatusCode();
        }

        private async Task ServeAsync()
        {
            while (listener.IsListening)
            {
                HttpListenerContext request;
                try { request = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { break; }
                var path = request.Request.Url!.AbsolutePath;
                string body;
                switch (path)
                {
                    case "/guard-page":
                        body = $"<script>fetch('/guard-wait').then(r=>r.text()).then(()=>location.replace('{new Uri(new Uri(StalledUrl), "/foreign")}'))</script>";
                        break;
                    case "/guard-wait":
                        GuardWaiting.TrySetResult(); await ReleaseGuard.Task; body = "go"; break;
                    case "/foreign": Interlocked.Increment(ref ForeignDocuments); body = "foreign"; break;
                    case "/arm": Interlocked.Exchange(ref armed, 1); body = "armed"; break;
                    case "/poll": body = Interlocked.Exchange(ref armed, 0) == 1 ? "freeze" : "idle"; break;
                    case "/freeze-start": StartedAt = DateTimeOffset.UtcNow; Started.TrySetResult(); body = "started"; break;
                    case "/freeze-end": EndedAt = DateTimeOffset.UtcNow; Ended.TrySetResult(); body = "ended"; break;
                    case "/mutate": Interlocked.Increment(ref mutations); body = "mutated"; break;
                    case "/stalled": body = """
                        <html><head><title>Stalled fixture</title></head><body>Selected fixture
                        <script>
                        async function poll() {
                          const reply = await fetch('/poll').then(r => r.text());
                          if (reply === 'freeze') {
                            navigator.sendBeacon('/freeze-start', 'starting');
                            const until = performance.now() + 35000;
                            while (performance.now() < until) {}
                            await fetch('/freeze-end', {method:'POST'});
                          }
                          setTimeout(poll, 30);
                        }
                        poll();
                        </script></body></html>
                        """; break;
                    default: body = """
                        <html><head><title>Responsive fixture</title></head><body>
                        <button style="position:fixed;left:0;top:0;width:100px;height:100px"
                        onclick="fetch('/mutate',{method:'POST'})">Responsive fixture</button></body></html>
                        """; break;
                }
                var bytes = Encoding.UTF8.GetBytes(body);
                request.Response.Headers.Add("Cache-Control", "no-store");
                request.Response.Headers.Add("Origin-Agent-Cluster", "?1");
                request.Response.ContentType = path is "/main" or "/stalled" or "/guard-page" ? "text/html" : "text/plain";
                request.Response.ContentLength64 = bytes.Length;
                try { await request.Response.OutputStream.WriteAsync(bytes); }
                catch (HttpListenerException) { }
                finally { request.Response.Close(); }
            }
        }

        public async ValueTask DisposeAsync()
        {
            listener.Stop();
            listener.Close();
            http.Dispose();
            await server;
        }
    }
}
