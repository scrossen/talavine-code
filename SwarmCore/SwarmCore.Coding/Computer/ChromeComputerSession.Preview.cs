using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using SwarmCore.Abstractions.IO;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Projects;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Computer;

public sealed partial class ChromeComputerSession
{
    private string? _previewTarget;
    private long _previewDocument, _capturedDocument;
    private int _previewDeparted;
    private string? _capturedObservation;
    private string? _capturedLayout;
    private ScratchLease? _previewProfile;
    private string? _previewWorkload;
    private Process? _previewChrome;
    private ChildProcessLifetimeContainment? _previewContainment;
    private IDisposable? _previewReservation;

    public static ITaskPreviewBrowser CreateTaskPreview(string profileRoot)
        => CreateTaskPreview(profileRoot, Playwright.CreateAsync);

    internal static ChromeComputerSession CreateTaskPreview(string profileRoot, Func<Task<IPlaywright>> createPlaywright,
        TimeSpan? cleanupTimeout = null)
    {
        ManagedScratch.Sweep(profileRoot);
        var lease = ManagedScratch.Create(profileRoot, "preview");
        var workload = "swarmcode-preview-chrome-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileRoot)));
        return new ChromeComputerSession(Options.Create(new CodingComputerOptions
        {
            Enabled = true, UsePersonalChrome = false, Headless = true, BrowserProfileDirectory = lease.Path
        }), createPlaywright, cleanupTimeout: cleanupTimeout) { _previewProfile = lease, _previewWorkload = workload };
    }

    private async Task<string> StartPreviewChromeAsync(CancellationToken ct)
    {
        var sweep = await ChildProcessLifetimeContainment.ReapOrphansAsync(_previewWorkload!, ct: ct).ConfigureAwait(false);
        if (!sweep.Succeeded || sweep.UnverifiableMarkers > 0) throw new IOException("An earlier preview browser could not be reconciled.");
        return await Task.Run(() => SharedChromeProcess.GetEndpoint(options.Value, ct, SharedChromeProcess.FindChrome, start =>
        {
            var launched = Process.Start(start) ?? throw new IOException("The preview browser could not start.");
            _previewChrome = Process.GetProcessById(launched.Id);
            try { _previewContainment = ChildProcessLifetimeContainment.Attach(_previewChrome, _previewWorkload!); }
            catch { launched.Dispose(); throw; }
            return launched;
        }), ct).ConfigureAwait(false);
    }

    private void DisposePreviewChrome()
    {
        Interlocked.Exchange(ref _stopPreviewDiagnostics, null)?.Invoke();
        _previewDiagnostics.Clear(close: true);
        _previewGuard?.Dispose();
        try { _previewContainment?.Dispose(); }
        finally { _ = ReleasePreviewProfileAfterExitAsync(); }
    }

    private async Task ReleasePreviewProfileAfterExitAsync()
    {
        // Containment can retain an unconfirmed shutdown. Keep the endpoint reserved until this
        // exact process exits, so its surviving renderer cannot become an ordinary browser target.
        try { if (_previewChrome is not null) await _previewChrome.WaitForExitAsync().ConfigureAwait(false); }
        finally
        {
            _previewChrome?.Dispose();
            try { _previewProfile?.Dispose(); }
            finally { _previewReservation?.Dispose(); }
        }
    }

    async Task<string> ITaskPreviewBrowser.OpenAsync(Uri url, CancellationToken ct)
    {
        if (!url.IsLoopback || url.Scheme is not ("http" or "https") || options.Value.UsePersonalChrome
            || !options.Value.Headless || options.Value.ChromeCdpEndpoint is not null)
            throw new InvalidOperationException("Task preview requires an isolated local browser.");
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_previewTarget is not null) throw new InvalidOperationException("This browser already has a preview.");
            await EnsureAsync(ct).ConfigureAwait(false);
            _previewReservation = PreviewBrowserReservation.Hold(connection!.EndpointIdentity);
            // Chrome ties this context to the navigation guard's connection. Losing the guard
            // closes its pages in Chrome independently of the host watchdog and rendering driver.
            var guard = _previewGuard = new ChromeDevToolsConnection();
            await guard.ConnectAsync(connection!.EndpointIdentity, ct).ConfigureAwait(false);
            var context = await guard.SendAsync("Target.createBrowserContext", new { disposeOnDetach = true }, null, ct).ConfigureAwait(false);
            var target = await guard.SendAsync("Target.createTarget", new
            {
                url = "about:blank", browserContextId = context.GetProperty("browserContextId").GetString()
            }, null, ct).ConfigureAwait(false);
            _previewTarget = target.GetProperty("targetId").GetString()!;
            var tab = await AttachAsync(_previewTarget, ct).ConfigureAwait(false);
            var origin = url.GetLeftPart(UriPartial.Authority);
            tab.Page.FrameNavigated += (_, frame) =>
            {
                if (frame != tab.Page.MainFrame) return;
                Interlocked.Increment(ref _previewDocument);
                if (!SameOrigin(frame.Url, origin)) Interlocked.Exchange(ref _previewDeparted, 1);
            };
            await GuardPreviewNavigationAsync(guard, _previewTarget, origin, ct).ConfigureAwait(false);
            WatchPreviewDiagnostics(tab.Page);
            await PlaywrightComputerSurface.RunBoundedAsync(tab.Page, tab.Page.GotoAsync(url.AbsoluteUri,
                new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 15000 }), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            _ = PreviewTab(_previewTarget, origin);
            return _previewTarget;
        }
        finally { gate.Release(); }
    }

    private static bool SameOrigin(string address, string origin) => Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.UserInfo.Length == 0 && uri.GetLeftPart(UriPartial.Authority) == origin;

    private (IPage Page, PlaywrightComputerSurface Surface) PreviewTab(string target, string origin)
    {
        if (Volatile.Read(ref _previewDeparted) != 0 || _previewTarget != target || connection?.Connected != true
            || _previewGuard?.Connected != true || !tabs.TryGetValue(target, out var tab)
            || tab.Page.IsClosed || !SameOrigin(tab.Page.Url, origin))
            throw new InvalidOperationException("The preview target closed or left the app's origin. Open the preview again.");
        return tab;
    }

    async Task ITaskPreviewBrowser.CheckAsync(TaskPreviewRun run, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tab = PreviewTab(run.TargetId, run.Origin);
            var url = await readLifetime!.RunAsync(BrowserReadPhase.Validation,
                () => tab.Page.EvaluateAsync<string>("() => location.href"), readTimeout, ct).ConfigureAwait(false);
            if (!SameOrigin(url, run.Origin)) throw new InvalidOperationException("The preview left the app's origin.");
        }
        finally { gate.Release(); }
    }

    async Task ITaskPreviewBrowser.CheckObservationAsync(TaskPreviewFrame frame, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tab = PreviewTab(frame.Run.TargetId, frame.Run.Origin);
            // The accepted bytes record capture time. A repaint does not invalidate historical evidence.
            var location = await readLifetime!.RunAsync(BrowserReadPhase.Validation,
                () => tab.Page.EvaluateAsync<string>("() => location.href"), readTimeout, ct).ConfigureAwait(false);
            if (_capturedObservation != frame.ObservationId || _capturedDocument != Volatile.Read(ref _previewDocument)
                || !SameOrigin(location, frame.Run.Origin) || PlaywrightComputerSurface.SafeUrl(location) != frame.Location)
                throw StalePoint();
        }
        finally { gate.Release(); }
    }

    async Task<TaskPreviewFrame> ITaskPreviewBrowser.CaptureAsync(TaskPreviewRun run, TaskPreviewViewport viewport,
        TaskPreviewPoint? point, TaskPreviewFrame? previous, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tab = PreviewTab(run.TargetId, run.Origin);
            var (width, height) = viewport switch
            {
                TaskPreviewViewport.Desktop => (1280, 800), TaskPreviewViewport.Mobile => (390, 844),
                _ => throw new ArgumentOutOfRangeException(nameof(viewport))
            };
            if (point is null)
                await tab.Page.SetViewportSizeAsync(width, height).WaitAsync(readTimeout, ct).ConfigureAwait(false);
            else if (previous?.Viewport != viewport || previous.ObservationId != point.ObservationId
                || _capturedObservation != point.ObservationId || _capturedDocument != Volatile.Read(ref _previewDocument)
                || !double.IsFinite(point.X) || !double.IsFinite(point.Y) || point.X < 0 || point.X >= width || point.Y < 0 || point.Y >= height)
                throw StalePoint();

            var document = Volatile.Read(ref _previewDocument);
            var layout = await PlaywrightComputerSurface.CaptureLayoutFingerprintAsync(tab.Page, ct, readTimeout).ConfigureAwait(false);
            if (point is not null && layout != _capturedLayout) throw StalePoint();
            var screenshot = await tab.Surface.ObserveAsync(ct).ConfigureAwait(false);
            if (screenshot.PngBase64 is not { Length: > 0 and <= 16_777_216 } encoded || !SameOrigin(screenshot.Url, run.Origin))
                throw new InvalidOperationException("A bounded preview capture could not be obtained.");
            var png = Convert.FromBase64String(encoded);
            TaskPreviewElement? element = null;
            if (point is not null)
            {
                if (!png.AsSpan().SequenceEqual(previous!.Png)) throw StalePoint();
                var result = await readLifetime!.RunAsync(BrowserReadPhase.Layout,
                    () => tab.Page.EvaluateAsync<JsonElement?>(HitTest, new { x = point.X, y = point.Y }), readTimeout, ct).ConfigureAwait(false);
                element = result?.Deserialize<TaskPreviewElement>();
                var after = await tab.Surface.ObserveAsync(ct).ConfigureAwait(false);
                if (after.PngBase64 != encoded || after.Url != screenshot.Url) throw StalePoint();
            }
            if (document != Volatile.Read(ref _previewDocument)) throw StalePoint();
            _ = PreviewTab(run.TargetId, run.Origin);
            if (layout != await PlaywrightComputerSurface.CaptureLayoutFingerprintAsync(tab.Page, ct, readTimeout).ConfigureAwait(false))
                throw StalePoint();
            _capturedDocument = document;
            _capturedObservation = screenshot.ObservationId;
            _capturedLayout = layout;
            return new(run, viewport, screenshot.ObservationId, screenshot.CapturedAt, screenshot.Url, width, height, png, element);
        }
        finally { gate.Release(); }
    }

    private static InvalidOperationException StalePoint() => new("The preview changed. Refresh and select the element again.");

    // Do not read control values, page-wide text, URLs, or descendants of explicitly private content.
    private const string HitTest = """
        ({x,y}) => {
          const e = document.elementFromPoint(x,y);
          if (!e || e.closest('input,textarea,select,[contenteditable],[data-private],iframe')) return null;
          const b = e.getBoundingClientRect();
          const short = (v, n) => (v || '').replace(/[\u0000-\u001f\u007f]/g,' ').trim().slice(0,n);
          return { Tag:short(e.localName,32), Role:short(e.getAttribute('role'),48), Label:short(e.getAttribute('aria-label'),120),
                   X:b.x, Y:b.y, Width:b.width, Height:b.height };
        }
        """;
}
