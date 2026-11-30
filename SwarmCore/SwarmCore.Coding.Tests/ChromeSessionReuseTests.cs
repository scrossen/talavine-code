using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using SwarmCore.Coding.Computer;

namespace SwarmCore.Coding.Tests;

public sealed class ChromeSessionReuseTests
{
    public class ThrowingDisposeClient : DispatchProxy
    {
        public IPlaywright Inner { get; set; } = null!;
        public bool FailBeforeRelease { get; set; }
        public ManualResetEventSlim? DisposeRelease { get; set; }
        public TaskCompletionSource? DisposeEntered { get; set; }
        public bool ThrowAfterRelease { get; set; } = true;
        public int DisposeCalls { get; private set; }
        protected override object? Invoke(MethodInfo? target, object?[]? arguments)
        {
            if (target!.Name == nameof(IDisposable.Dispose))
            {
                DisposeCalls++;
                DisposeEntered?.TrySetResult();
                DisposeRelease?.Wait();
                if (FailBeforeRelease) throw new InvalidOperationException("synthetic private cleanup before release");
                Inner.Dispose();
                if (ThrowAfterRelease) throw new InvalidOperationException("synthetic private cleanup diagnostic");
                return null;
            }
            try { return target.Invoke(Inner, arguments); }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            { ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw; }
        }
    }

    private sealed class InstalledChromeFactAttribute : FactAttribute
    {
        public InstalledChromeFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("SWARMCODE_CHROME_SESSION_PROOF") != "1")
                Skip = "Set SWARMCODE_CHROME_SESSION_PROOF=1 to run against installed Chrome.";
        }
    }

    [InstalledChromeFact]
    [Trait("Category", "InstalledChrome")]
    public async Task AttachesToExistingChromeAndReusesItsSessionAcrossClients()
    {
        // Explicit native-browser proof: no real account, no cookie extraction, no private profile mutation.
        using var owned = Talavine.TestSupport.TestTempDirectory.Create("chrome-session-recovery");
        var root = owned.Path;
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var origin = $"http://127.0.0.1:{port}";
        using var listener = new HttpListener();
        listener.Prefixes.Add(origin + "/");
        listener.Start();
        var server = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext request;
                try { request = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { break; }
                var login = request.Request.Url!.AbsolutePath == "/login";
                if (login) request.Response.Headers.Add("Set-Cookie", "fixture-session=synthetic; HttpOnly; SameSite=Lax; Path=/");
                var signedIn = login || request.Request.Cookies["fixture-session"]?.Value == "synthetic";
                var bytes = Encoding.UTF8.GetBytes($"<html><head><title>{(signedIn ? "Fixture signed in" : "Fixture signed out")}</title></head><body>{(signedIn ? "Existing session active" : "Sign in required")}</body></html>");
                request.Response.ContentType = "text/html";
                request.Response.ContentLength64 = bytes.Length;
                await request.Response.OutputStream.WriteAsync(bytes);
                request.Response.Close();
            }
        });
        try
        {
            using var playwright = await Playwright.CreateAsync();
            await using var existing = await playwright.Chromium.LaunchPersistentContextAsync(root, new()
            {
                Channel = "chrome", Headless = true,
                Args = ["--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1"],
            });
            var originalTab = await existing.NewPageAsync();
            await originalTab.GotoAsync(origin + "/login");
            // A real, unrelated renderer that never answers Page/Runtime initialization.
            // Eager ConnectOverCDP used to block every tab on this renderer.
            var sleepingTab = await existing.NewPageAsync();
            await sleepingTab.GotoAsync("data:text/html,<title>Unresponsive unrelated fixture</title>");
            await sleepingTab.EvaluateAsync("setTimeout(() => { for (;;) {} }, 100)");
            await Task.Delay(200);
            var options = Options.Create(new CodingComputerOptions { PersonalChromeUserDataDirectory = root });
            string openedUrl;
            IPlaywright? automation = null;
            var creations = 0;
            async Task<IPlaywright> NewAutomation()
            {
                creations++;
                return automation = await Playwright.CreateAsync();
            }
            await using (var first = new ChromeComputerSession(options, NewAutomation))
            {
                Assert.Contains(await first.ListAsync(), t => t.Url == origin + "/login");
                var opened = await first.OpenAsync(origin + "/protected");
                Assert.Equal("Fixture signed in", opened.Title);
                var observation = await first.ObserveAsync(opened.Id);
                Assert.Contains("Existing session active", observation.VisibleText);
                var screenshot = observation.Screenshot;
                var batch = new SwarmCore.Abstractions.Computer.ComputerActionBatch(screenshot.SessionId,
                    screenshot.SurfaceId, screenshot.ObservationId, [new("screenshot")]);
                Assert.True((await first.ActAsync(batch)).Succeeded);
                Assert.False((await first.ActAsync(batch)).Succeeded);
                openedUrl = opened.Url;

                // Terminate only the automation client owned by this session. Chrome uses the
                // separate launcher client above and must remain alive, including its sleeping tab.
                var fresh = (await first.ObserveAsync(opened.Id)).Screenshot;
                var oldBatch = new SwarmCore.Abstractions.Computer.ComputerActionBatch(fresh.SessionId,
                    fresh.SurfaceId, fresh.ObservationId, [new("screenshot")]);
                var beforeFailure = await first.ListAsync();
                automation!.Dispose();
                Assert.Equal(beforeFailure, await first.ListAsync());
                Assert.Equal(1, creations); // Metadata never initializes or repairs Playwright.
                var failure = await Assert.ThrowsAsync<IOException>(() => first.ObserveAsync(opened.Id));
                Assert.Contains("observation", failure.Message);
                Assert.Contains("not retried", failure.Message);
                Assert.Equal(1, creations);
                Assert.Equal(beforeFailure, await first.ListAsync()); // No target/navigation replay.
                var stale = await first.ActAsync(oldBatch);
                Assert.False(stale.Succeeded);
                Assert.Equal(0, stale.CompletedActions);
                Assert.Equal(1, creations);
                Assert.Contains("Existing session active", (await first.ObserveAsync(opened.Id)).VisibleText);
                Assert.Equal(2, creations); // A separate request creates the replacement client.
                Assert.False(originalTab.IsClosed);

                // Actions preserve their original failure envelope while library failure evidence
                // invalidates the client. No action is reissued and no error-string parsing occurs.
                fresh = (await first.ObserveAsync(opened.Id)).Screenshot;
                oldBatch = new(fresh.SessionId, fresh.SurfaceId, fresh.ObservationId, [new("screenshot")]);
                automation!.Dispose();
                var actionFailure = await first.ActAsync(oldBatch);
                Assert.False(actionFailure.Succeeded);
                Assert.Equal(0, actionFailure.CompletedActions);
                Assert.False(actionFailure.OutcomeUncertain); // Failure preceded dispatch.
                Assert.Equal(2, creations);
                Assert.False((await first.ActAsync(oldBatch)).Succeeded);
                Assert.Contains("Existing session active", (await first.ObserveAsync(opened.Id)).VisibleText);
                Assert.Equal(3, creations);

                // Initial driver-start and initial attachment failures must also be reported once.
                foreach (var failureKind in new[] { "initialization", "attachment" })
                {
                    var attempts = 0;
                    async Task<IPlaywright> StartFailureThenHealthy()
                    {
                        if (++attempts == 1)
                        {
                            if (failureKind == "initialization") throw new PlaywrightException("synthetic private diagnostic");
                            var dead = await Playwright.CreateAsync();
                            dead.Dispose();
                            return dead;
                        }
                        return await Playwright.CreateAsync();
                    }
                    await using var recovering = new ChromeComputerSession(options, StartFailureThenHealthy);
                    failure = await Assert.ThrowsAsync<IOException>(() => recovering.ObserveAsync(opened.Id));
                    Assert.Contains(failureKind == "initialization" ? "driver initialization" : "tab attachment", failure.Message);
                    Assert.DoesNotContain("synthetic private diagnostic", failure.Message);
                    Assert.IsAssignableFrom<PlaywrightException>(failure.InnerException);
                    Assert.Equal(1, attempts);
                    Assert.Equal(beforeFailure, await recovering.ListAsync());
                    Assert.Contains("Existing session active", (await recovering.ObserveAsync(opened.Id)).VisibleText);
                    Assert.Equal(2, attempts);
                    Assert.False(originalTab.IsClosed);
                }
                await first.DisposeAsync();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => first.ListAsync());
                await Assert.ThrowsAsync<ObjectDisposedException>(() => first.ObserveAsync(opened.Id));
                await Assert.ThrowsAsync<ObjectDisposedException>(() => first.ActAsync(oldBatch));
                Assert.Equal(3, creations);
            }
            Assert.False(originalTab.IsClosed);

            // Teardown waits for a currently admitted observation. Queued/post-disposal work
            // cannot recreate an automation client after that teardown has finished.
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<IPlaywright>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (var closing = new ChromeComputerSession(options, async () =>
                { entered.SetResult(); return await release.Task; }))
            {
                var selectedId = (await closing.ListAsync()).Single(t => t.Url == openedUrl).Id;
                var observing = closing.ObserveAsync(selectedId);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var disposal = closing.DisposeAsync().AsTask();
                var concurrentDisposal = closing.DisposeAsync().AsTask();
                Assert.False(disposal.IsCompleted);
                Assert.False(concurrentDisposal.IsCompleted);
                release.SetResult(await Playwright.CreateAsync());
                Assert.Contains("Existing session active", (await observing).VisibleText);
                await disposal.WaitAsync(TimeSpan.FromSeconds(10));
                await concurrentDisposal.WaitAsync(TimeSpan.FromSeconds(10));
                await Assert.ThrowsAsync<ObjectDisposedException>(() => closing.ListAsync());
            }
            await using var second = new ChromeComputerSession(options);
            Assert.Contains(await second.ListAsync(), t => t.Url == openedUrl);
            Assert.Equal("Fixture signed in", (await second.OpenAsync(origin + "/protected-again")).Title);
        }
        finally
        {
            listener.Stop();
            await server;
            // The owned test directory fails cleanup visibly; no real Chrome profile is touched.
        }
    }
}
