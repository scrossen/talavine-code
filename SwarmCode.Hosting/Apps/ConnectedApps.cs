using System.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SwarmCode.Hosting.Mcp;
using SwarmCore.Agent.AppControl;
using SwarmCore.Coding;
using SwarmCore.Mcp.Core;
using SwarmCore.Secrets;

namespace SwarmCode.Hosting.Apps;

/// <summary>
/// The person's apps SwarmCode can operate by prompt: Talavine and other apps running on this computer that publish
/// an app-control endpoint, plus any MCP server connected by URL (the CRM signs in through its OAuth). Connecting
/// saves the server in <c>mcp-servers.json</c> (token in the vault, only a <c>{{secret:...}}</c> reference in the
/// file), so it also mounts as ordinary MCP tools in later turns; the <c>apps</c> tools here work at once, in every
/// lane, because they resolve the app on each call.
/// </summary>
public sealed class ConnectedApps(SwarmCodeDataPaths paths, ISecretVault vault, Microsoft.Extensions.Logging.ILogger? logger = null,
    McpSessionPool<HttpMcpRelay>? sessions = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private static readonly HttpClient OAuthHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>The URL of SwarmCode's published OAuth client document, when one is configured for hosted servers.</summary>
    public Uri? PublicClientIdUrl { get; init; } = Uri.TryCreate(Environment.GetEnvironmentVariable("SWARMCODE_OAUTH_CLIENT_ID"), UriKind.Absolute, out var u) ? u : null;

    /// <summary>Opens a URL for the person; the default uses the OS shell.</summary>
    public Func<Uri, Task> OpenBrowser { get; init; } = DefaultOpenBrowser;
    internal Func<Uri, string?, CancellationToken, Task<McpOAuthResult>>? SignInOverride { get; init; }
    public string OAuthClientName { get; init; } = "Talavine Code";

    private ExternalMcpServersFile File => new(paths);

    public sealed record AppInfo(string Name, string DisplayName, string Url, string Source, bool Running, bool Saved);

    public async Task<IReadOnlyList<AppInfo>> ListAsync(CancellationToken ct = default)
    {
        await Task.CompletedTask;
        var saved = File.Read().Servers.Where(s => s.Url is not null).ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        var apps = new List<AppInfo>();
        foreach (var endpoint in AppControlDiscovery.List())
            apps.Add(new(endpoint.App, endpoint.DisplayName, endpoint.Url, "running on this computer", true, saved.ContainsKey(endpoint.App)));
        foreach (var server in saved.Values.Where(s => apps.All(a => !string.Equals(a.Name, s.Name, StringComparison.OrdinalIgnoreCase))))
            apps.Add(new(server.Name, server.Name, server.Url!, "connected by URL", false, true));
        return apps;
    }

    /// <summary>
    /// Connects <paramref name="target"/>: the name of a running app or saved HTTP server (for example "talavine"),
    /// or the MCP URL of a server such as a CRM (<c>https://crm.example.com/mcp</c>). A URL signs in through the
    /// server's OAuth in the person's browser; <paramref name="tokenSecret"/> instead names a vault entry that
    /// already holds an API key for it.
    /// </summary>
    public Task<string> ConnectAsync(string target, string? name, string? tokenSecret, string? scope, CancellationToken ct = default)
        => ConnectCoreAsync(target, name, tokenSecret, scope, false, ct);

    /// <summary>Browser sign-in with a checked saved-entry baseline and an attempt-owned credential.</summary>
    public Task<string> ConnectOAuthAsync(string target, string name, string scope, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || McpHttpLaunch.ValidationProblem(new McpServerLaunch { Url = target }) is not null)
            throw new ArgumentException("Use a valid secure MCP endpoint for browser sign-in.");
        return ConnectCoreAsync(target, name, null, scope, true, ct);
    }

    private async Task<string> ConnectCoreAsync(string target, string? name, string? tokenSecret, string? scope,
        bool preserveExisting, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target)) throw new ArgumentException("Say which app to connect: an app name such as talavine, or a server URL.");
        target = target.Trim();
        if (!Uri.TryCreate(target, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            var endpoint = AppControlDiscovery.Find(target);
            if (endpoint is null)
            {
                // Names from apps.list include saved HTTP servers, even when no local app publishes discovery.
                // Reuse their credentials and trust settings; do not start OAuth or replace the saved entry.
                var saved = File.Read().Servers.FirstOrDefault(s => s.Url is not null
                    && string.Equals(s.Name, target, StringComparison.OrdinalIgnoreCase));
                if (saved is not null)
                {
                    await using var savedRelay = await OpenAsync(saved.Name, ct).ConfigureAwait(false);
                    var savedTools = await savedRelay.ListToolsAsync(null, ct).ConfigureAwait(false);
                    return Describe(saved.Name, saved.Name, saved.Url!,
                        $"Connected using the saved connection. It offers {savedTools.Tools.Count} tools.");
                }
                throw new InvalidOperationException(
                    $"No app named '{target}' is running on this computer with app control on. Running apps: "
                    + string.Join(", ", AppControlDiscovery.List().Select(a => a.App).DefaultIfEmpty("none"))
                    + ". Open it (Talavine publishes its endpoint when it starts) or give its MCP URL.");
            }
            var secretName = SecretFor(endpoint.App);
            await vault.SetAsync(new SecretWriteRequest { Name = secretName, Value = endpoint.Token, Kind = SecretKinds.Generic, Site = endpoint.Url }, ct).ConfigureAwait(false);
            var problem = File.UpsertHttp(endpoint.App, endpoint.Url, SecretReference.Placeholder(secretName), trusted: true, required: false);
            if (problem is not null) throw new InvalidOperationException(problem);
            return Describe(endpoint.App, endpoint.DisplayName, endpoint.Url, "Connected to the app running on this computer.");
        }

        var serverName = string.IsNullOrWhiteSpace(name) ? NameFromUrl(url) : name.Trim().ToLowerInvariant();
        if (!ExternalMcpServersFile.IsValidName(serverName)) throw new ArgumentException($"'{serverName}' is not a usable name; pass a short name such as crm.");
        ExternalMcpServer? existing = null;
        string? baseline = null;
        if (preserveExisting)
        {
            (existing, baseline) = File.ReadEntryForUpdate(serverName);
            if (existing is not null && (!Uri.TryCreate(existing.Url, UriKind.Absolute, out var prior) || prior != url))
                throw new InvalidOperationException("This connection name belongs to a different endpoint. Its settings and credential were kept.");
            serverName = existing?.Name ?? serverName;
        }
        var tokenName = SecretFor(serverName) + (preserveExisting ? "-oauth-" + Guid.NewGuid().ToString("N") : "");
        if (preserveExisting && (await vault.ListAsync(ct).ConfigureAwait(false))
            .Count(item => item.Name.StartsWith(SecretFor(serverName) + "-oauth-", StringComparison.Ordinal)) >= 32)
            throw new InvalidOperationException("This connection has reached its retained sign-in limit. Review its saved credentials before signing in again.");
        var attemptSecretCreated = false;
        var savedConnection = false;
        try
        {
        string note;
        if (!string.IsNullOrWhiteSpace(tokenSecret))
        {
            var entry = await vault.GetEntryAsync(tokenSecret.Trim(), ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"No stored credential named '{tokenSecret}'. Ask the person to save the key with /secret {tokenSecret} and try again.");
            // A stored key goes only to the site it was saved for, so an injected instruction cannot send, say, a
            // GitHub token to another server. The person records the site when saving the key.
            if (!Uri.TryCreate(entry.Site, UriKind.Absolute, out var site)
                || !string.Equals(site.GetLeftPart(UriPartial.Authority), url.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"The stored credential '{tokenSecret}' is not saved for {url.GetLeftPart(UriPartial.Authority)}. Ask the person to save the key "
                    + $"for that site (in Settings > Credentials, with the site set to {url.GetLeftPart(UriPartial.Authority)}) and try again.");
            tokenName = tokenSecret.Trim();
            note = "Connected with the stored key.";
        }
        else
        {
            var oauth = new McpOAuthLoopbackClient(OAuthHttp);
            var result = SignInOverride is not null ? await SignInOverride(url, scope, ct).ConfigureAwait(false)
                : await oauth.SignInAsync(url, OAuthClientName, PublicClientIdUrl, scope, async approveUrl =>
            {
                // The browser may not open (no desktop, another default browser); the link is in the log to open by hand.
                logger?.LogInformation("Sign-in for {Server}: approve at {Url}", serverName, approveUrl);
                await OpenBrowser(approveUrl).ConfigureAwait(false);
            }, TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
            McpOAuthLoopbackClient.RequireResourceBinding(url, result.Resource.AbsoluteUri);
            var write = new SecretWriteRequest { Name = tokenName, Value = result.AccessToken, Kind = SecretKinds.Generic, Site = url.GetLeftPart(UriPartial.Authority) };
            if (preserveExisting)
            {
                if (!await vault.TryCreateAsync(write, ct).ConfigureAwait(false)) throw new InvalidOperationException("The sign-in credential could not be saved safely. Existing credentials were kept.");
                attemptSecretCreated = true;
            }
            else await vault.SetAsync(write, ct).ConfigureAwait(false);
            note = "Signed in" + (string.IsNullOrWhiteSpace(result.Scope) ? "." : " with access: " + result.Scope + ".");
        }
        ct.ThrowIfCancellationRequested();
        var saveProblem = File.UpsertHttp(serverName, url.ToString(), SecretReference.Placeholder(tokenName),
            trusted: preserveExisting && existing?.Trusted == true, required: preserveExisting && existing?.Required == true,
            requireUnchanged: preserveExisting, expectedEntry: baseline);
        if (saveProblem is not null) throw new InvalidOperationException(saveProblem);
        savedConnection = true;
        // The connection is durable now. The caller verifies its business context separately;
        // a canceled probe must not turn a successful save into a false sign-in failure.
        if (preserveExisting) return Describe(serverName, serverName, url.ToString(), note);
        // Prove the connection now rather than on first use.
        await using var relay = await OpenAsync(serverName, ct).ConfigureAwait(false);
        var tools = await relay.ListToolsAsync(null, ct).ConfigureAwait(false);
        return Describe(serverName, serverName, url.ToString(), note + $" It offers {tools.Tools.Count} tools.");
        }
        finally
        {
            if (attemptSecretCreated && !savedConnection) await vault.DeleteAsync(tokenName, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<string> DisconnectAsync(string name, CancellationToken ct = default)
    {
        var observed = File.ReadEntryForUpdate(name);
        var prior = observed.Server;
        name = prior?.Name ?? name;
        var problem = File.Remove(name, true, observed.Baseline);
        if (problem is not null) return problem;
        if (sessions is not null) await sessions.RetireOwnerAsync(PoolOwner(name)).ConfigureAwait(false);
        // Unlinking is separate from deleting a credential: backups or a competing
        // connection may still use it. Credential management owns explicit deletion.
        return problem ?? $"Disconnected {name}.";
    }

    /// <summary>What the app can do. Apps with app control answer from their own catalog; other servers list their MCP tools.</summary>
    public async Task<string> FindToolsAsync(string app, string? query, int skip, CancellationToken ct = default)
    {
        await using var relay = await OpenAsync(app, ct).ConfigureAwait(false);
        var tools = (await relay.ListToolsAsync(null, ct).ConfigureAwait(false)).Tools;
        if (Named(tools, "find_tools") is { } find)
        {
            var result = await CallRawAsync(relay, find, new JsonObject { ["query"] = query, ["skip"] = skip }, ct).ConfigureAwait(false);
            return result;
        }
        var terms = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = tools
            .Where(t => terms.Length == 0 || terms.Any(term => (t.Name + " " + t.Description).Contains(term, StringComparison.OrdinalIgnoreCase)))
            .Select(t => new { id = t.Name, description = t.Description, readOnly = t.Annotations?.ReadOnlyHint, inputSchema = t.InputSchema })
            .ToList();
        return JsonSerializer.Serialize(new { app, tools = matches.Skip(skip).Take(AppControlToolSurface.PageSize), total = matches.Count,
            how = "Call one with apps_call_tool using its id and an input matching inputSchema." }, Json);
    }

    /// <summary>Runs one of the app's tools for the person.</summary>
    public Task<string> CallToolAsync(string app, string tool, JsonObject input, string request, string? operationId, CancellationToken ct = default)
        => CallToolCoreAsync(app, tool, input, request, operationId, false, ct);

    public Task<string> ReadToolAsync(string app, string tool, JsonObject input, string request, CancellationToken ct = default)
        => CallToolCoreAsync(app, tool, input, request, null, true, ct);

    private async Task<string> CallToolCoreAsync(string app, string tool, JsonObject input, string request, string? operationId, bool readOnly, CancellationToken ct)
    {
        AppRelayLease relay;
        IReadOnlyList<Tool> tools;
        try { relay = await OpenAsync(app, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new SwarmCore.Agent.Catalog.ToolCallNotDispatchedException("The app connection could not open. No action was sent. " + ex.Message); }
        await using var heldRelay = relay;
        try
        {
            tools = (await relay.ListToolsAsync(null, ct).ConfigureAwait(false)).Tools.ToArray();
            if (readOnly)
            {
                var find = Named(tools, "find_tools") ?? throw new InvalidOperationException("The app's tool catalog changed.");
                var catalog = await CallRawAsync(relay, find, new JsonObject { ["query"] = tool, ["skip"] = 0 }, ct).ConfigureAwait(false);
                if (!AppControlReadContracts.DeclaresReadOnly(catalog, tool))
                    throw new InvalidOperationException("This tool does not have a read-only contract. Use the action path and its normal approval checks.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new SwarmCore.Agent.Catalog.ToolCallNotDispatchedException("The app's tools could not be checked. No action was sent. " + ex.Message); }
        var call = Named(tools, "call_tool");
        if (!readOnly && tools.Any(t => t.Name == tool) && tool != call && tool != Named(tools, "find_tools") && tool != Named(tools, "ask"))
            return await CallRawAsync(relay, tool, input, ct).ConfigureAwait(false);
        if (call is not null)
            return await CallRawAsync(relay, call, new JsonObject
            {
                ["tool"] = tool, ["input"] = input.DeepClone(), ["request"] = request, ["operation_id"] = operationId,
            }, ct).ConfigureAwait(false);
        throw new InvalidOperationException($"{app} has no tool '{tool}'. Use apps_find_tools to list what it offers.");
    }

    /// <summary>Asks the app's own assistant, when it has one.</summary>
    public async Task<string> AskAsync(string app, string request, string? conversationId, CancellationToken ct = default)
    {
        await using var relay = await OpenAsync(app, ct).ConfigureAwait(false);
        var tools = (await relay.ListToolsAsync(null, ct).ConfigureAwait(false)).Tools;
        var ask = Named(tools, "ask")
            ?? throw new InvalidOperationException($"{app} has no assistant to ask. Use apps_find_tools and apps_call_tool instead.");
        return await CallRawAsync(relay, ask, new JsonObject { ["request"] = request, ["conversation_id"] = conversationId }, ct).ConfigureAwait(false);
    }

    /// <summary>Stable account/profile binding; credentials never leave the transport.</summary>
    public string ConnectionScope(string app)
    {
        var endpoint = AppControlDiscovery.Find(app);
        var identity = endpoint is not null
            ? !string.IsNullOrWhiteSpace(endpoint.Profile) ? $"local:{endpoint.App}:{endpoint.Profile}" : throw new InvalidOperationException("The app has not identified its active profile.")
            : File.Read().Servers.FirstOrDefault(s => s.Name.Equals(app, StringComparison.OrdinalIgnoreCase) && s.Url is not null) is { } saved
                ? $"saved:{saved.Name}:{saved.Url}:{saved.BearerTokenReference}"
                : throw new InvalidOperationException("This connection is unavailable.");
        return SwarmCore.Agent.Runtime.AgentInstructionRevisionPolicy.Hash(identity);
    }

    /// <summary>A fixed source-pack read. Neither an assistant request nor an arbitrary model-selected tool can run here.</summary>
    public async Task<string> ReadContextPackAsync(string app, string expectedScope, string query, CancellationToken ct = default)
    {
        void RequireScope() { if (ConnectionScope(app) != expectedScope) throw new UnauthorizedAccessException("The connected profile changed. Review the goal's Talavine connection before reading more data."); }
        RequireScope();
        await using var relay = await OpenAsync(app, ct).ConfigureAwait(false);
        var offered = (await relay.ListToolsAsync(null, ct).ConfigureAwait(false)).Tools;
        string result;
        if (offered.FirstOrDefault(t => t.Name == "get_context_pack" && t.Annotations?.ReadOnlyHint == true) is { } direct)
            result = await CallRawAsync(relay, direct.Name, new JsonObject { ["query"] = query, ["maxTokens"] = 2000 }, ct).ConfigureAwait(false);
        else
        {
            var find = Named(offered, "find_tools") ?? throw new InvalidOperationException("The connection offers no source-pack discovery.");
            using var discovery = JsonDocument.Parse(await CallRawAsync(relay, find,
                new JsonObject { ["query"] = "context.build-pack", ["skip"] = 0 }, ct).ConfigureAwait(false));
            if (!discovery.RootElement.TryGetProperty("tools", out var available)
                || !available.EnumerateArray().Any(t => t.TryGetProperty("id", out var id) && id.GetString() == "context.build-pack"
                    && t.TryGetProperty("readOnly", out var read) && read.ValueKind == JsonValueKind.True))
                throw new InvalidOperationException("The connection has no available read-only context pack tool.");
            var call = Named(offered, "call_tool") ?? throw new InvalidOperationException("The connection has no tool dispatcher.");
            RequireScope();
            result = await CallRawAsync(relay, call, new JsonObject { ["tool"] = "context.build-pack",
                ["input"] = new JsonObject { ["query"] = query, ["maxTokens"] = 2000, ["maxWireTokens"] = 3000, ["purpose"] = "goals-prompt-and-execution" },
                ["request"] = query }, ct).ConfigureAwait(false);
        }
        RequireScope();
        // App-control wraps the actual pack in a checked operation envelope. A failed read is not evidence.
        for (var depth = 0; depth < 3; depth++)
        {
            using var payload = JsonDocument.Parse(result);
            var value = payload.RootElement;
            if (value.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("The context pack was not a structured response.");
            if (value.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True
                || value.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False
                || value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
                throw new InvalidOperationException("The connected app could not produce a verified context pack.");
            if (value.TryGetProperty("state", out var state) && state.GetString() != "Completed")
                throw new InvalidOperationException("The connected app's context read has not completed.");
            if (value.TryGetProperty("result", out var nested) && nested.ValueKind == JsonValueKind.String)
                result = nested.GetString()!;
            else break;
        }
        if (result.Length > 32000) throw new InvalidOperationException("The source pack exceeds the goal's review limit. Narrow the question.");
        return result;
    }

    private async Task<AppRelayLease> OpenAsync(string app, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(app)) throw new ArgumentException("app is required (see apps_list).");
        // A running local app is always reached through its current discovery record, so a restart on another
        // port never strands a saved connection.
        if (AppControlDiscovery.Find(app) is { } endpoint)
        {
            var configuration = JsonSerializer.Serialize(endpoint, Json);
            return await LeaseAsync(app, new Uri(endpoint.Url), endpoint.Token, configuration,
                _ => Task.FromResult(AppControlDiscovery.Find(app) is { } current && JsonSerializer.Serialize(current, Json) == configuration), ct).ConfigureAwait(false);
        }
        var observed = File.ReadEntryForUpdate(app);
        var server = observed.Server;
        if (server?.Url is null)
        {
            if (sessions is not null) await sessions.RetireOwnerAsync(PoolOwner(app)).ConfigureAwait(false);
            throw new InvalidOperationException($"'{app}' is not connected. Use apps_list to see apps, then apps_connect.");
        }
        string? bearer = null;
        if (server.BearerTokenReference is { } reference)
        {
            var secret = SecretReference.Names(reference).FirstOrDefault()
                ?? throw new InvalidOperationException($"{app}'s saved token reference is malformed; connect it again.");
            bearer = await vault.GetValueAsync(secret, ct).ConfigureAwait(false);
            if (bearer is null)
            {
                if (sessions is not null) await sessions.RetireOwnerAsync(PoolOwner(app)).ConfigureAwait(false);
                throw new InvalidOperationException($"{app}'s token is missing from the vault; connect it again.");
            }
        }
        return await LeaseAsync(app, new Uri(server.Url!), bearer, observed.Baseline!, async inner =>
        {
            if (AppControlDiscovery.Find(app) is not null || File.ReadEntryForUpdate(app).Baseline != observed.Baseline) return false;
            if (server.BearerTokenReference is not { } reference) return bearer is null;
            var secret = SecretReference.Names(reference).FirstOrDefault();
            return secret is not null && await vault.GetValueAsync(secret, inner).ConfigureAwait(false) == bearer;
        }, ct).ConfigureAwait(false);
    }

    private async Task<AppRelayLease> LeaseAsync(string app, Uri url, string? bearer, string configuration,
        Func<CancellationToken, Task<bool>> isCurrent, CancellationToken ct)
    {
        // This stamp never leaves memory or appears in logs. Resolving the vault value on EVERY
        // acquisition detects rotation even when the saved reference and endpoint are unchanged.
        var identity = JsonSerializer.Serialize(new { profile = paths.RootDirectory, url = url.AbsoluteUri, configuration, bearer }, Json);
        var stamp = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
        AppRelayLease result;
        if (sessions is null) result = new(await Connect(url, bearer, app, ct).ConfigureAwait(false), null, isCurrent);
        else
        {
            var lease = await sessions.AcquireAsync(PoolOwner(app), stamp,
                inner => Connect(url, bearer, app, inner), ct).ConfigureAwait(false);
            result = new(lease.Value, lease, isCurrent);
        }
        try
        {
            if (!await isCurrent(ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("The app connection changed while it was opening. Review its current connection before continuing.");
            return result;
        }
        catch { result.Retire(); await result.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private string PoolOwner(string app) => SwarmCore.Agent.Runtime.AgentInstructionRevisionPolicy.Hash(
        paths.RootDirectory + "\n" + app.ToLowerInvariant());

    private sealed class AppRelayLease(HttpMcpRelay relay, McpSessionPool<HttpMcpRelay>.Lease? lease,
        Func<CancellationToken, Task<bool>> isCurrent) : IAsyncDisposable
    {
        public void Retire() => lease?.Retire();
        private async Task RequireCurrentAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (await isCurrent(ct).ConfigureAwait(false)) return;
            Retire();
            throw new UnauthorizedAccessException("The app connection changed. Review its current connection before continuing.");
        }
        public async ValueTask<ListToolsResult> ListToolsAsync(ListToolsRequestParams? request, CancellationToken ct)
        { await RequireCurrentAsync(ct).ConfigureAwait(false); return await relay.ListToolsAsync(request, ct).ConfigureAwait(false); }
        public async ValueTask<CallToolResult> CallToolAsync(CallToolRequestParams request, CancellationToken ct)
        { await RequireCurrentAsync(ct).ConfigureAwait(false); return await relay.CallToolAsync(request, ct).ConfigureAwait(false); }
        public ValueTask DisposeAsync()
        {
            if (lease is null) return relay.DisposeAsync();
            if (relay.TransportFaulted) lease.Retire();
            return lease.DisposeAsync();
        }
    }

    private static async Task<HttpMcpRelay> Connect(Uri url, string? bearer, string app, CancellationToken ct)
    {
        try { return await HttpMcpRelay.ConnectAsync(url, bearer, ct).ConfigureAwait(false); }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Could not reach {app} at {url}: {ex.Message} If it was restarted or its sign-in expired, connect it again.");
        }
    }

    private static async Task<string> CallRawAsync(AppRelayLease relay, string tool, JsonObject arguments, CancellationToken ct)
    {
        var args = arguments.Where(kv => kv.Value is not null)
            .ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value, Json));
        var result = await relay.CallToolAsync(new CallToolRequestParams { Name = tool, Arguments = args }, ct).ConfigureAwait(false);
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        return result.IsError == true ? throw new InvalidOperationException(text.Length > 0 ? text : "The app reported an error.") : text;
    }

    /// <summary>
    /// The app-control operation's actual tool name: bare ("find_tools") on an app's loopback server, or prefixed by
    /// the app ("crm.find_tools") on a server that also has its own tools. The assistant is "ask" or "*.assistant_ask".
    /// </summary>
    internal static string? Named(IEnumerable<Tool> tools, string operation)
    {
        var names = tools.Select(t => t.Name).ToList();
        if (names.Contains(operation)) return operation;
        var suffix = operation == "ask" ? ".assistant_ask" : "." + operation;
        return names.FirstOrDefault(n => n.EndsWith(suffix, StringComparison.Ordinal));
    }

    private static string SecretFor(string app) => "app-" + app.ToLowerInvariant();

    private static string NameFromUrl(Uri url)
    {
        var host = url.Host.Split('.')[0].ToLowerInvariant();
        var clean = new string(host.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());
        return clean is "localhost" or "127" or "" ? "crm" : clean.Length > 32 ? clean[..32] : clean;
    }

    private static string Describe(string name, string display, string url, string note)
        => JsonSerializer.Serialize(new
        {
            app = name, name = display, url, status = note,
            next = $"Use apps_find_tools with app=\"{name}\" to see what you can do, apps_call_tool to act, and apps_ask for why-questions.",
        }, Json);

    private static Task DefaultOpenBrowser(Uri url)
    {
        if (url.Scheme is not ("https" or "http")) return Task.CompletedTask;
        try { Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        return Task.CompletedTask;
    }
}
