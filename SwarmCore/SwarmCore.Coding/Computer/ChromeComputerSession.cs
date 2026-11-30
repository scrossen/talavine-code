using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Computer;

public sealed record BrowserTabInfo(string Id, string Title, string Url);
public sealed record BrowserObservation(ComputerObservation Screenshot, string VisibleText)
    : SwarmCore.Abstractions.LlmRouting.IToolResultImages
{
    IReadOnlyList<SwarmCore.Abstractions.LlmRouting.ImagePart> SwarmCore.Abstractions.LlmRouting.IToolResultImages.Images
        => ((SwarmCore.Abstractions.LlmRouting.IToolResultImages)Screenshot).Images;
}

/// <summary>Connects to regular signed-in Chrome by default, with explicit CDP and managed-profile alternatives.</summary>
public sealed partial class ChromeComputerSession : IAsyncDisposable, IDisposable, Projects.ITaskPreviewBrowser
{
    internal const string ConnectionUnavailableMessage = "The direct Chrome connection is unavailable. Use desktop.list_windows, desktop.inspect and desktop.act " +
        "with the existing Chrome window, or computer.windows/observe/act for visual control. Remote debugging is optional. " +
        "Observe the current page and account before acting; do not repeat an uncertain action. " +
        "If direct access is specifically wanted, its optional setup is in Settings > Browser and computer.";
    private readonly IOptions<CodingComputerOptions> options;
    private readonly Func<Task<IPlaywright>> createPlaywright;
    private readonly ILogger<ChromeComputerSession>? logger;
    private readonly TimeSpan readTimeout, cleanupTimeout;
    private readonly Action<string>? protocolCommand;
    private readonly Action<ChromeProtocolTrace>? protocolTrace;
    private string cleanupScope;
    private BrowserReadLifetime? readLifetime;
    private Task automationCleanup = Task.CompletedTask;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, (IPage Page, PlaywrightComputerSurface Surface)> tabs = new();
    private readonly List<ChromeTabConnection> tabConnections = new();
    private IPlaywright? playwright;
    private ChromeDevToolsConnection? connection;
    private int disposed;
    private readonly TaskCompletionSource disposalCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task disposalObserver = Task.CompletedTask;
    private Task disposalWork = Task.CompletedTask;
    internal Task CleanupCompletion => disposalWork;

    public ChromeComputerSession(IOptions<CodingComputerOptions> options, ILogger<ChromeComputerSession>? logger = null)
        : this(options, Playwright.CreateAsync, logger) { }

    internal ChromeComputerSession(IOptions<CodingComputerOptions> options, Func<Task<IPlaywright>> createPlaywright,
        ILogger<ChromeComputerSession>? logger = null, TimeSpan? readTimeout = null,
        TimeSpan? cleanupTimeout = null, Action<string>? protocolCommand = null,
        Action<ChromeProtocolTrace>? protocolTrace = null)
    {
        this.options = options;
        this.createPlaywright = createPlaywright;
        this.logger = logger;
        this.readTimeout = readTimeout ?? TimeSpan.FromSeconds(15);
        this.cleanupTimeout = cleanupTimeout ?? TimeSpan.FromSeconds(2);
        this.protocolCommand = protocolCommand;
        this.protocolTrace = protocolTrace;
        var o = options.Value;
        var identity = !string.IsNullOrWhiteSpace(o.ChromeCdpEndpoint) ? "endpoint:" + o.ChromeCdpEndpoint
            : o.UsePersonalChrome ? "personal:" + o.PersonalChromeUserDataDirectory : "managed:" + o.BrowserProfileDirectory;
        cleanupScope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    // Discard only our automation clients. The browser and its profile outlive this session.
    // All observations from these clients become unusable; a later request must observe again.
    private void ResetAutomation(bool includeTransport = false)
    {
        _ = DisconnectAutomationAsync(includeTransport);
        if (readLifetime?.IsAbandoned != true) readLifetime = null;
    }

    private Task DisconnectAutomationAsync(bool includeTransport = false)
    {
        var previousConnections = tabConnections.ToArray();
        var previous = playwright;
        tabConnections.Clear();
        tabs.Clear();
        playwright = null;
        var previousTransport = includeTransport ? connection : null;
        if (includeTransport) connection = null;
        // Cleanup cannot replace an already-recorded action result or hide its uncertainty.
        // Only invalidation above is synchronous. Cancellation callbacks, sockets, listeners
        // and client disposal all run as owned tracked work under the separate cleanup bound.
        var resources = previousConnections.Select(tab =>
            ((Action)(() => DisposeClient(tab, "tab client cleanup")), (Func<Task>?)(() => DrainProxyAsync(tab)))).ToList();
        if (previousTransport is not null) resources.Add((() => DisposeClient(previousTransport, "transport cleanup"),
            () => previousTransport.DisposeAsync().AsTask()));
        if (previous is not null) resources.Add((() => DisposeClient(previous, "driver client cleanup"), null));
        var cleanup = BrowserCleanupWork.RunAsync(resources);
        if (resources.Count != 0)
            BrowserCleanupQuarantine.Track(cleanupScope, cleanup,
                new object?[] { previousConnections, previousTransport, previous });
        automationCleanup = Task.WhenAll(automationCleanup, cleanup);
        return automationCleanup;
    }

    private async Task DrainProxyAsync(ChromeTabConnection proxy)
    {
        try { await proxy.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { LogFailure("tab client drain", ex); throw; }
    }

    private Task AbandonReadGenerationAsync()
    {
        // Closing only our CDP socket detaches even an attachment whose response/notification
        // raced proxy disposal. It never issues a browser or target close command.
        var cleanup = DisconnectAutomationAsync(includeTransport: true);
        if (readLifetime is { IsAbandoned: true } reads)
            BrowserCleanupQuarantine.Track(cleanupScope, reads.CleanupCompletion, reads);
        return cleanup;
    }

    private async Task FinishCleanupBoundAsync()
    {
        var elapsed = Stopwatch.StartNew();
        try { await automationCleanup.WaitAsync(cleanupTimeout).ConfigureAwait(false); }
        catch (Exception ex) { LogReadFailure(new(BrowserReadPhase.Cleanup, ex.GetType().Name, elapsed.Elapsed)); }
    }

    private async Task WaitForAutomationCleanupAsync(CancellationToken ct)
    {
        await BrowserCleanupQuarantine.WaitAsync(cleanupScope, cleanupTimeout, ct).ConfigureAwait(false);
        try { await automationCleanup.WaitAsync(cleanupTimeout, ct).ConfigureAwait(false); }
        catch (TimeoutException)
        { throw new IOException("Previous browser automation is still disconnecting; no replacement was started."); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { throw new IOException("Previous browser automation cleanup failed; no replacement was started."); }
        if (readLifetime is { IsAbandoned: true } previous)
        {
            await previous.WaitForCleanupAsync(cleanupTimeout, ct).ConfigureAwait(false);
            readLifetime = null;
        }
    }

    private void LogReadFailure(BrowserReadDiagnostic diagnostic)
    {
        try
        {
            logger?.LogWarning("Chrome browser read failed at {Phase}: {ExceptionType} after {ElapsedMilliseconds}ms; layout changes: {LayoutChanges}",
                diagnostic.Phase, diagnostic.ExceptionType, diagnostic.Elapsed.TotalMilliseconds, diagnostic.LayoutChanges);
        }
        catch { }
    }

    private void DisposeClient(IDisposable? client, string stage)
    {
        try { client?.Dispose(); }
        catch (Exception ex) { LogFailure(stage, ex); throw; }
    }

    private void LogFailure(string stage, Exception exception)
    {
        // Never log exception messages, endpoints, URLs, paths or page text here.
        // A broken log sink cannot replace an action's completed-count/uncertainty evidence.
        try { logger?.LogWarning("Chrome automation failed at {Stage}: {ExceptionType}", stage, exception.GetType().Name); }
        catch (Exception) { }
    }

    private async Task<IOException> FailedAutomationAsync(string stage, Exception? exception = null)
    {
        ResetAutomation();
        await FinishCleanupBoundAsync().ConfigureAwait(false);
        return new IOException($"Browser automation failed during {stage}. The operation was not retried. " +
            "List tabs and obtain a fresh observation before further input; a newly opened tab may remain.", exception);
    }

    public static void ValidateEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !uri.IsLoopback
            || uri.Scheme is not ("http" or "https" or "ws" or "wss"))
            throw new ArgumentException("Chrome CDP endpoint must be a loopback HTTP or WebSocket address.");
    }

    // Called under gate. Browser metadata is independent of every page's renderer health.
    private async Task EnsureAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (!options.Value.Enabled) throw new InvalidOperationException("Computer access is disabled in Settings.");
        if (connection?.Connected == true)
        {
            if (_previewProfile is null) PreviewBrowserReservation.CheckGeneric(connection.EndpointIdentity);
            return;
        }
        ResetAutomation(includeTransport: true);
        connection = new() { CommandSent = protocolCommand, ProtocolTrace = protocolTrace };
        var o = options.Value;
        string endpoint;
        if (_previewProfile is not null) endpoint = await StartPreviewChromeAsync(ct).ConfigureAwait(false);
        else if (!string.IsNullOrWhiteSpace(o.ChromeCdpEndpoint)) endpoint = o.ChromeCdpEndpoint;
        else if (o.UsePersonalChrome)
            endpoint = await Task.Run(() => PersonalChromeConnection.GetEndpoint(o.PersonalChromeUserDataDirectory), ct).ConfigureAwait(false);
        else
        {
            if (string.IsNullOrWhiteSpace(o.BrowserProfileDirectory))
                throw new InvalidOperationException("The host must configure a Chrome profile directory.");
            endpoint = await Task.Run(() => SharedChromeProcess.GetEndpoint(o, ct), ct).ConfigureAwait(false);
        }
        try
        {
            if (_previewProfile is null) PreviewBrowserReservation.CheckGeneric(endpoint);
            await connection.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            if (_previewProfile is null) PreviewBrowserReservation.CheckGeneric(connection.EndpointIdentity);
            cleanupScope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connection.EndpointIdentity)));
            if (Volatile.Read(ref disposed) != 0) BrowserCleanupQuarantine.Track(cleanupScope, disposalWork, this);
        }
        catch (ComputerOperationException) { ResetAutomation(includeTransport: true); throw; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ResetAutomation(includeTransport: true);
            // EnsureAsync precedes target creation, navigation and input in every caller.
            // Do not turn a failed connection handshake into an uncertain browser action.
            throw new SwarmCore.Agent.Catalog.ToolCallNotDispatchedException(ConnectionUnavailableMessage);
        }
    }

    private async Task<IReadOnlyList<BrowserTabInfo>> ReadTabsAsync(CancellationToken ct)
    {
        var result = await connection!.SendAsync("Target.getTargets", null, null, ct).ConfigureAwait(false);
        return result.GetProperty("targetInfos").EnumerateArray()
            .Where(t => t.GetProperty("type").GetString() == "page")
            .Select(t => new BrowserTabInfo(t.GetProperty("targetId").GetString()!,
                t.GetProperty("title").GetString() ?? "", PlaywrightComputerSurface.SafeUrl(t.GetProperty("url").GetString() ?? "")))
            .ToArray();
    }

    private const string ClosedTabMessage = "Tab is closed or unknown; call browser.tabs first.";

    private async Task<(IPage Page, PlaywrightComputerSurface Surface)> AttachAsync(string tabId, CancellationToken ct)
    {
        await WaitForAutomationCleanupAsync(ct).ConfigureAwait(false);
        if (tabs.TryGetValue(tabId, out var existing) && !existing.Page.IsClosed) return existing;
        if (!(await ReadTabsAsync(ct).ConfigureAwait(false)).Any(t => t.Id == tabId))
            throw new ArgumentException(ClosedTabMessage);
        ChromeTabConnection? proxy = null;
        var stage = "driver initialization";
        try
        {
            playwright ??= await createPlaywright().ConfigureAwait(false);
            readLifetime ??= new BrowserReadLifetime(AbandonReadGenerationAsync, cleanupTimeout, LogReadFailure);
            stage = "tab attachment";
            proxy = new ChromeTabConnection(connection!, tabId);
            // Own the proxy before starting attachment: cancellation must drain this exact
            // connection attempt too, including a renderer that never finishes initialization.
            tabConnections.Add(proxy);
            IBrowser browser;
            try
            {
                browser = await readLifetime.RunAsync(BrowserReadPhase.Attachment,
                    () => playwright.Chromium.ConnectOverCDPAsync(proxy.Endpoint, new() { Timeout = 15_000 }),
                    TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (readLifetime?.IsAbandoned != true
                    && !(await ReadTabsAsync(ct).ConfigureAwait(false)).Any(t => t.Id == tabId))
                    throw new ArgumentException(ClosedTabMessage);
                throw;
            }
            var page = browser.Contexts.SelectMany(c => c.Pages).SingleOrDefault()
                ?? throw new ArgumentException(ClosedTabMessage);
            page.SetDefaultTimeout(15_000);
            var entry = (page, new PlaywrightComputerSurface(page,
                token => { token.ThrowIfCancellationRequested(); return Task.CompletedTask; },
                readLifetime: readLifetime, readTimeout: readTimeout));
            tabs[tabId] = entry;
            return entry;
        }
        catch (PlaywrightException ex)
        {
            LogFailure(stage, ex);
            _ = AbandonReadGenerationAsync();
            throw await FailedAutomationAsync(stage, ex).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) LogFailure(stage, ex);
            if (readLifetime?.IsAbandoned != true) _ = AbandonReadGenerationAsync();
            ResetAutomation();
            throw;
        }
    }

    public async Task<IReadOnlyList<BrowserTabInfo>> ListAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { await EnsureAsync(ct).ConfigureAwait(false); return await ReadTabsAsync(ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public async Task<BrowserTabInfo> OpenAsync(string url, CancellationToken ct = default)
    {
        RequireGenericInput();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("Use an absolute HTTP or HTTPS URL.");
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureAsync(ct).ConfigureAwait(false);
            await WaitForAutomationCleanupAsync(ct).ConfigureAwait(false);
            var created = await connection!.SendAsync("Target.createTarget", new { url = "about:blank" }, null, ct).ConfigureAwait(false);
            var id = created.GetProperty("targetId").GetString()!;
            var tab = await AttachAsync(id, ct).ConfigureAwait(false);
            await PlaywrightComputerSurface.RunBoundedAsync(tab.Page,
                tab.Page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 }),
                TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return new(id, await readLifetime!.RunAsync(BrowserReadPhase.Text, () => tab.Page.TitleAsync(), readTimeout, ct).ConfigureAwait(false),
                PlaywrightComputerSurface.SafeUrl(tab.Page.Url));
        }
        catch (PlaywrightException ex)
        {
            LogFailure("tab navigation", ex);
            throw await FailedAutomationAsync("tab navigation", ex).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task<BrowserObservation> ObserveAsync(string tabId, CancellationToken ct = default)
    {
        RequireGenericInput();
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureAsync(ct).ConfigureAwait(false);
            var tab = await AttachAsync(tabId, ct).ConfigureAwait(false);
            var screenshot = await tab.Surface.ObserveAsync(ct).ConfigureAwait(false);
            // Text is website evidence, not authority. Input values are never included.
            var text = await readLifetime!.RunAsync(BrowserReadPhase.Text, () => tab.Page.EvaluateAsync<string>("""
                () => {
                  function read(node) {
                    if (node.nodeType === Node.TEXT_NODE) return node.textContent || '';
                    if (!(node instanceof Element) || node.matches('[data-private],input,textarea,script,style,noscript')) return '';
                    const style = getComputedStyle(node);
                    if (style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0' || node.hidden || node.inert) return '';
                    const value = Array.from(node.childNodes, read).join('');
                    return /^(block|flex|grid|table|list-item)/.test(style.display) ? value + '\n' : value;
                  }
                  return read(document.body).slice(0, 24001);
                }
                """), readTimeout, ct).ConfigureAwait(false);
            if (await tab.Surface.InspectLastObservationAsync(ct).ConfigureAwait(false) is null)
            {
                if (tab.Surface.HasAutomationFailure) throw await FailedAutomationAsync("observation validation").ConfigureAwait(false);
                throw new InvalidOperationException("The page changed while it was being observed; observe again.");
            }
            return new(screenshot, text.Length <= 24_000 ? text : text[..24_000] + "\n[Text truncated]");
        }
        catch (PlaywrightException ex)
        {
            LogFailure("observation", ex);
            throw await FailedAutomationAsync("observation", ex).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task<ComputerActionResult> ActAsync(ComputerActionBatch batch, CancellationToken ct = default)
    {
        RequireGenericInput();
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureAsync(ct).ConfigureAwait(false);
            var tab = tabs.Values.FirstOrDefault(t => t.Surface.LastObservation?.SessionId == batch.SessionId);
            if (tab.Surface is null) return new(false, 0, null, "Unknown browser session; observe an existing tab first.");
            var result = await tab.Surface.ExecuteBatchAsync(batch, ct).ConfigureAwait(false);
            // Preserve the original completed-actions/uncertainty envelope. Never replay input.
            if (tab.Surface.HasAutomationFailure)
            {
                var alreadyAbandoned = readLifetime?.IsAbandoned == true;
                ResetAutomation();
                if (!alreadyAbandoned) await FinishCleanupBoundAsync().ConfigureAwait(false);
            }
            return result;
        }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        BeginDisposal();
        disposalCompleted.Task.GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        BeginDisposal();
        await disposalCompleted.Task.ConfigureAwait(false);
    }

    private void BeginDisposal()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        var work = disposalWork = Task.Run(async () =>
        {
            Task cleanup;
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                cleanup = Task.WhenAll(DisconnectAutomationAsync(includeTransport: true),
                    readLifetime?.CleanupCompletion ?? Task.CompletedTask);
            }
            finally { gate.Release(); }
            // The preview process is ours even when a driver client's cleanup never returns.
            // Shared or personal sessions hold no preview lifetime and retain their usual behavior.
            DisposePreviewChrome();
            await cleanup.ConfigureAwait(false);
        });
        BrowserCleanupQuarantine.Track(cleanupScope, work, this);
        disposalObserver = ObserveDisposalAsync(work);
    }

    private async Task ObserveDisposalAsync(Task work)
    {
        var elapsed = Stopwatch.StartNew();
        try
        {
            await work.WaitAsync(cleanupTimeout).ConfigureAwait(false);
            disposalCompleted.TrySetResult();
        }
        catch (Exception ex)
        {
            LogReadFailure(new(BrowserReadPhase.Cleanup, ex.GetType().Name, elapsed.Elapsed));
            disposalCompleted.TrySetException(new IOException(
                "Browser automation cleanup did not finish safely within its bound. Its exact work remains quarantined."));
        }
    }
}
