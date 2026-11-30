using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SwarmCode.Hosting.Projects;
using SwarmCore.Coding.Computer;
using SwarmCore.Coding.Projects;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed partial class MyAppsTests
{
    private sealed class InstalledPreviewChromeFactAttribute : FactAttribute
    {
        public InstalledPreviewChromeFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || !new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.LocalApplicationData }.Any(folder => File.Exists(Path.Combine(
                    Environment.GetFolderPath(folder), "Google", "Chrome", "Application", "chrome.exe"))))
                Skip = "Requires Windows listener ownership and an installed Chrome executable.";
        }
    }

    [InstalledPreviewChromeFact]
    public async Task Task_preview_captures_distinct_checkouts_and_rejects_stale_frames_and_restart_handles()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = deadline.Token;
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "repo")).FullName;
        var worktree = Path.Combine(Tmp, "other");
        TestGit.RunChecked(root, "init");
        File.WriteAllText(Path.Combine(root, "page.html"), "<h1>base</h1>");
        TestGit.RunChecked(root, "add", "page.html");
        TestGit.RunChecked(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-m", "base");
        TestGit.RunChecked(root, "worktree", "add", "-b", "other", worktree);
        await using var runtime = Runtime();
        var sessions = new WorkspaceSessionCatalog(Paths);
        var browsers = new List<ITaskPreviewBrowser>();
        await using var service = new TaskPreviewService(sessions, Paths, () => true, runtime.OpenPreviewAsync, () =>
        {
            var browser = ChromeComputerSession.CreateTaskPreview(Path.Combine(Paths.RootDirectory, "preview-profiles"));
            browsers.Add(browser);
            return browser;
        });
        async Task<(TaskPreviewPlan Plan, TaskPreviewRun Run)> Open(string folder, string label)
        {
            var session = await sessions.CreateAsync(folder);
            var app = new CodingAppProject(Guid.NewGuid().ToString("N"), label, "", folder, DateTime.UtcNow);
            var port = Port();
            Manifest(app, Worker("http", port.ToString(), "0", "page.html") with { Url = $"http://127.0.0.1:{port}/?transient=yes" });
            File.WriteAllText(Path.Combine(folder, "page.html"),
                $"<style>body{{margin:0}}button{{width:180px;height:48px}}</style><button aria-label='{label}'>{label}</button>");
            var plan = await service.ReviewAsync(session.Id, folder, ct);
            var run = await service.OpenAsync(plan, _ => Task.CompletedTask, ct);
            return (plan, run);
        }
        var a = await Open(root, "checkout A");
        var b = await Open(worktree, "checkout B");
        Assert.NotEqual(a.Run.TargetId, b.Run.TargetId);
        Assert.NotEqual(a.Run.RunId, b.Run.RunId);
        Assert.Equal(a.Run.ProcessId, a.Run.ListenerId);
        Assert.True(a.Run.ProcessStartedUtc > DateTime.UnixEpoch);
        var desktop = await service.CaptureAsync(a.Run, TaskPreviewViewport.Desktop, null, ct);
        var mobile = await service.CaptureAsync(b.Run, TaskPreviewViewport.Mobile, null, ct);
        Assert.Equal((1280, 800), (desktop.Width, desktop.Height));
        Assert.Equal((390, 844), (mobile.Width, mobile.Height));
        Assert.DoesNotContain("transient", desktop.Location);
        var picked = await service.CaptureAsync(b.Run, TaskPreviewViewport.Mobile, new(mobile.ObservationId, 30, 20), ct);
        Assert.Equal("checkout B", picked.Element?.Label);
        await service.ValidateAsync(picked, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CaptureAsync(a.Run, TaskPreviewViewport.Desktop,
            new(mobile.ObservationId, 30, 20), ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateAsync(mobile, ct));
        var selectedA = await service.CaptureAsync(a.Run, TaskPreviewViewport.Desktop, new(desktop.ObservationId, 30, 20), ct);
        Assert.Equal("checkout A", selectedA.Element?.Label);
        selectedA.Png[0] ^= 1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateAsync(selectedA, ct));
        await browsers[0].DisposeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => service.CaptureAsync(a.Run, TaskPreviewViewport.Desktop, null, ct));
        await service.StopAsync(a.Run, ct);
        var fresh = await service.OpenAsync(a.Plan, _ => Task.CompletedTask, ct);
        Assert.NotEqual(a.Run.RunId, fresh.RunId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopAsync(a.Run, ct));
        Assert.Equal(fresh, await service.CurrentAsync(a.Plan.Binding, ct));
        await sessions.DeleteAsync(b.Plan.Binding.TaskId, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateAsync(picked, ct));
        Assert.Contains("checkout B", File.ReadAllText(Path.Combine(worktree, "page.html")));
    }

    [Fact]
    public async Task Task_preview_rejects_replaced_checkout_and_changed_plan_before_dispatch()
    {
        var app = App();
        var port = Port();
        var plan = Worker("http", port.ToString(), "0") with { Url = $"http://127.0.0.1:{port}/" };
        Manifest(app, plan);
        var sessions = new WorkspaceSessionCatalog(Paths);
        var task = await sessions.CreateAsync(app.Root);
        int dispatched = 0;
        await using var service = new TaskPreviewService(sessions, Paths, () => true,
            (_, _, _, _) => { dispatched++; throw new InvalidOperationException("Unexpected dispatch."); },
            () => throw new InvalidOperationException("Unexpected browser."));
        var reviewed = await service.ReviewAsync(task.Id, app.Root, default);
        Manifest(app, plan with { TimeoutSeconds = 3 });
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.OpenAsync(reviewed, _ => Task.CompletedTask, default));
        Directory.Move(app.Root, app.Root + ".original");
        Directory.CreateDirectory(app.Root);
        Manifest(app, plan);
        var replacement = await service.ReviewAsync(task.Id, app.Root, default);
        Assert.NotEqual(reviewed.Binding.CheckoutIdentity, replacement.Binding.CheckoutIdentity);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.OpenAsync(reviewed, _ => Task.CompletedTask, default));
        Assert.Equal(0, dispatched);
    }

    [InstalledPreviewChromeFact]
    public async Task Task_preview_loads_a_secondary_origin_script_and_refuses_top_level_navigation_to_that_origin()
    {
        var app = App();
        var port = Port();
        using var secondary = new HttpListener();
        var origin = $"http://127.0.0.1:{Port()}/";
        secondary.Prefixes.Add(origin);
        secondary.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        using var serving = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var visits = new System.Collections.Concurrent.ConcurrentQueue<string>();
        async Task Serve()
        {
            try
            {
                while (!serving.IsCancellationRequested)
                {
                    var request = await secondary.GetContextAsync().WaitAsync(serving.Token);
                    visits.Enqueue(request.Request.Url!.AbsolutePath);
                    var script = Encoding.UTF8.GetBytes("document.querySelector('button').setAttribute('aria-label','secondary asset loaded')");
                    request.Response.ContentType = "application/javascript";
                    request.Response.ContentLength64 = script.Length;
                    await request.Response.OutputStream.WriteAsync(script, serving.Token);
                    request.Response.Close();
                }
            }
            catch (OperationCanceledException) when (serving.IsCancellationRequested) { }
        }
        var server = Serve();
        try
        {
            var file = Path.Combine(app.Root, "page.html");
            File.WriteAllText(file, $"<style>body{{margin:0}}</style><button>fixture</button><script src='{origin}asset.js'></script>");
            Manifest(app, Worker("http", port.ToString(), "0", "page.html", origin + "foreign") with { Url = $"http://127.0.0.1:{port}/" });
            await using var runtime = Runtime();
            var sessions = new WorkspaceSessionCatalog(Paths);
            var session = await sessions.CreateAsync(app.Root);
            await using var service = new TaskPreviewService(runtime, sessions, Paths, () => true);
            var plan = await service.ReviewAsync(session.Id, app.Root, deadline.Token);
            var run = await service.OpenAsync(plan, _ => Task.CompletedTask, deadline.Token);
            var first = await service.CaptureAsync(run, TaskPreviewViewport.Desktop, null, deadline.Token);
            var point = await service.CaptureAsync(run, first.Viewport, new(first.ObservationId, 10, 10), deadline.Token);
            Assert.Equal("secondary asset loaded", point.Element?.Label);
            Assert.Contains("/asset.js", visits);
            await service.StopAsync(run, deadline.Token);

            async Task CheckNoForeignDocument(string html, string? workerSignal = null)
            {
                File.WriteAllText(file, html);
                TaskPreviewRun? next = null;
                try
                {
                    next = await service.OpenAsync(plan, _ => Task.CompletedTask, deadline.Token);
                    if (workerSignal is not null)
                        while (!visits.Contains(workerSignal)) await Task.Delay(25, deadline.Token);
                    while (true)
                    {
                        var frame = await service.CaptureAsync(next, TaskPreviewViewport.Mobile, null, deadline.Token);
                        Assert.StartsWith(next.Origin + "/", frame.Location);
                        await Task.Delay(50, deadline.Token);
                    }
                }
                catch (InvalidOperationException) { /* The navigation guard can reject during open. */ }
                catch (Microsoft.Playwright.PlaywrightException) { /* Chrome interrupted the initial navigation. */ }
                finally { if (next is not null) await service.StopAsync(next, deadline.Token); }
                if (workerSignal is not null) Assert.Contains(workerSignal, visits);
                Assert.DoesNotContain("/foreign", visits);
                Assert.False(deadline.IsCancellationRequested);
            }
            await CheckNoForeignDocument($"<script>location.replace('{origin}foreign')</script>");
            await CheckNoForeignDocument("<script>location.replace('/jump')</script>");
            File.WriteAllText(Path.Combine(app.Root, "sw.js"), $$"""
                self.addEventListener('install', e=>e.waitUntil(self.skipWaiting()));
                self.addEventListener('activate', e=>e.waitUntil(self.clients.claim()));
                self.addEventListener('fetch', e=>{if(new URL(e.request.url).pathname==='/sw-jump')
                    e.respondWith(fetch('{{origin}}worker-signal',{mode:'no-cors'}).then(()=>Response.redirect('{{origin}}foreign')))});
                """);
            await CheckNoForeignDocument("""
                <script>navigator.serviceWorker.addEventListener('controllerchange',()=>location.replace('/sw-jump'));
                navigator.serviceWorker.register('/sw.js');</script>
                """, "/worker-signal");
        }
        finally { serving.Cancel(); await server; }
    }

    [InstalledPreviewChromeFact]
    public async Task Task_preview_preserves_a_historical_capture_after_a_repaint_in_the_same_document()
    {
        var app = App();
        var port = Port();
        var file = Path.Combine(app.Root, "page.html");
        using var painted = new HttpListener();
        var paintOrigin = $"http://127.0.0.1:{Port()}/";
        var paintPath = "/painted-" + Guid.NewGuid().ToString("N");
        painted.Prefixes.Add(paintOrigin);
        painted.Start();
        var signal = new Uri(new Uri(paintOrigin), paintPath).AbsoluteUri;
        File.WriteAllText(file, $$$"""
            <!doctype html><body style="background:white"><div style="width:100px;height:48px">fixed</div>
            <script>const timer=setInterval(async()=>{if((await (await fetch('/paint',{cache:'no-store'})).text())==='pink'){
                clearInterval(timer);document.body.style.background='pink';requestAnimationFrame(()=>requestAnimationFrame(()=>{
                new Image().src='{{{signal}}}'}));}},100)</script></body>
            """);
        Manifest(app, Worker("http", port.ToString(), "0", "page.html") with { Url = $"http://127.0.0.1:{port}/" });
        await using var runtime = Runtime();
        var sessions = new WorkspaceSessionCatalog(Paths);
        var session = await sessions.CreateAsync(app.Root);
        await using var service = new TaskPreviewService(runtime, sessions, Paths, () => true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var plan = await service.ReviewAsync(session.Id, app.Root, ct);
        var run = await service.OpenAsync(plan, _ => Task.CompletedTask, ct);
        var first = await service.CaptureAsync(run, TaskPreviewViewport.Mobile, null, ct);
        await service.ValidateAsync(first, ct);
        File.WriteAllText(file, "pink");
        while (true)
        {
            var signalRequest = await painted.GetContextAsync().WaitAsync(ct);
            var matched = signalRequest.Request.HttpMethod == "GET" && signalRequest.Request.Url?.AbsolutePath == paintPath;
            signalRequest.Response.StatusCode = matched ? 204 : 404;
            signalRequest.Response.Close();
            if (matched) break;
        }
        await service.ValidateAsync(first, ct);
        var latest = await service.CaptureAsync(run, TaskPreviewViewport.Mobile, null, ct);
        Assert.NotEqual(first.Png, latest.Png);
        Assert.Equal(first.Location, latest.Location);
        Assert.Equal((first.Width, first.Height), (latest.Width, latest.Height));
        await service.ValidateAsync(latest, ct);
    }

    [InstalledPreviewChromeFact]
    public async Task Task_preview_holds_an_app_that_navigates_to_an_unrelated_origin()
    {
        var app = App();
        var port = Port();
        Manifest(app, Worker("http", port.ToString(), "0", "page.html") with { Url = $"http://127.0.0.1:{port}/" });
        await using var runtime = Runtime();
        var sessions = new WorkspaceSessionCatalog(Paths);
        var session = await sessions.CreateAsync(app.Root);
        await using var service = new TaskPreviewService(runtime, sessions, Paths, () => true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        // A page can leave the checked origin without making another network request.
        File.WriteAllText(Path.Combine(app.Root, "page.html"),
            "<!doctype html><script>location.replace('about:blank')</script>");
        var plan = await service.ReviewAsync(session.Id, app.Root, deadline.Token);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var run = await service.OpenAsync(plan, _ => Task.CompletedTask, deadline.Token);
            await service.CaptureAsync(run, TaskPreviewViewport.Desktop, null, deadline.Token);
        });
        Assert.False(deadline.IsCancellationRequested);
    }

    [WindowsFact]
    public async Task Task_preview_accepts_a_contained_listener_then_rejects_a_new_owner_on_the_same_port()
    {
        var app = App();
        var port = Port();
        var server = Worker("http", port.ToString(), "0");
        var supervisor = Worker("supervise", [server.Program, .. server.Arguments]) with
        { ReadyWhen = "http", Url = $"http://127.0.0.1:{port}/" };
        Manifest(app, supervisor);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var runtime = Runtime();
        var run = await runtime.OpenPreviewAsync(app, JsonSerializer.Serialize(supervisor, CodingAppLaunchFile.Json),
            _ => Task.CompletedTask, deadline.Token);
        run.Check();
        Assert.NotEqual(run.ProcessId, run.ListenerId);
        using var owned = System.Diagnostics.Process.GetProcessById(run.ListenerId);
        Assert.Equal(run.ListenerStartedUtc, owned.StartTime.ToUniversalTime());
        owned.Kill();
        await owned.WaitForExitAsync(deadline.Token);
        using var replacement = new TcpListener(IPAddress.Loopback, port);
        replacement.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        replacement.Start();
        Assert.Throws<InvalidOperationException>(run.Check);
        await run.StopAsync();
        Assert.Equal(port, ((IPEndPoint)replacement.LocalEndpoint).Port);
    }

    [WindowsFact]
    public async Task Task_preview_rejects_unrelated_successful_listener_after_port_preflight()
    {
        var app = App();
        var port = Port();
        var plan = Worker("sleep") with { ReadyWhen = "http", Url = $"http://127.0.0.1:{port}/" };
        Manifest(app, plan);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var foreign = new TcpListener(IPAddress.Loopback, port);
        Task serve = Task.CompletedTask;
        await using var runtime = Runtime();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.OpenPreviewAsync(app,
            JsonSerializer.Serialize(plan, CodingAppLaunchFile.Json), _ =>
            {
                foreign.Start();
                serve = Task.Run(async () =>
                {
                    using var client = await foreign.AcceptTcpClientAsync(deadline.Token);
                    var firstByte = new byte[1];
                    await client.GetStream().ReadExactlyAsync(firstByte, deadline.Token);
                    await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), deadline.Token);
                });
                return Task.CompletedTask;
            }, deadline.Token));
        Assert.Contains("Another process", failure.Message);
        await serve;
        Assert.False(runtime.IsBusy(app.Id));
        Assert.Equal(port, ((IPEndPoint)foreign.LocalEndpoint).Port);
    }
}
