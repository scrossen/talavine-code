using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.Processes;

namespace SwarmCore.Coding.Native;

public sealed record NativeConnectorDescriptor(JsonObject Schema, bool ReadOnly, bool Destructive)
{
    public string AuthenticationScopeSha256 { get; init; } = "";
}
public interface INativeConnectorSession : IAsyncDisposable
{
    NativeConnectorDescriptor Descriptor { get; }
    Task<JsonObject> CallAsync(JsonObject arguments, Func<CancellationToken, Task> beforeDispatch, CancellationToken ct);
}
public interface INativeConnectorTransport
{
    Task<INativeConnectorSession> OpenAsync(string connectorId, string toolName, string workspace, CancellationToken ct);
}

/// <summary>Host-only RPC broker. No inference turn, copied credential, config writer or model-visible raw result.</summary>
public sealed class CodexConnectorTransport : INativeConnectorTransport
{
    public async Task<INativeConnectorSession> OpenAsync(string connectorId, string toolName, string workspace, CancellationToken ct)
    {
        if (!Valid(connectorId) || !Valid(toolName) || !Directory.Exists(workspace))
            throw new InvalidOperationException("The connector scope is unavailable.");
        var executable = CodexNativeLaneRunner.ResolveExecutable() ?? throw new InvalidOperationException("The authenticated native connector runtime is unavailable.");
        var start = NativeLaneSupport.TurnStartInfo(executable, [], workspace);
        foreach (var key in start.Environment.Keys.ToArray())
            if ((key.StartsWith("CODEX_", StringComparison.Ordinal) && key != "CODEX_HOME") || key.StartsWith("OPENAI_", StringComparison.Ordinal)
                || key.StartsWith("MCP_", StringComparison.Ordinal) || key.StartsWith("CHATGPT_", StringComparison.Ordinal)
                || key.StartsWith("SWARMCODE_MCP_AUTH_", StringComparison.Ordinal)) start.Environment.Remove(key);
        start.Environment.Remove(HostToolBridgeBroker.PipeEnvironmentVariable);
        start.Environment.Remove(HostToolBridgeBroker.AttemptEnvironmentVariable);
        start.Environment.Remove(NativeLaneSupport.ConversationEnvironmentVariable);
        foreach (var arg in new[] { "app-server", "--listen", "stdio://", "-c", "features.apps=true", "-c", "mcp_servers={}",
            "-c", "apps={_default={enabled=false}," + connectorId + "={enabled=true,default_tools_enabled=true,default_tools_approval_mode=\"prompt\"}}" }) start.ArgumentList.Add(arg);
        var authHome = PhysicalPathIdentity.Resolve(start.Environment.TryGetValue("CODEX_HOME", out var home) && !string.IsNullOrWhiteSpace(home)
            ? home : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"));
        var process = Process.Start(NativeLaneSupport.ForLaunch(start)) ?? throw new InvalidOperationException("The connector runtime did not start.");
        process.ErrorDataReceived += (_, _) => { }; process.BeginErrorReadLine();
        var connection = new CodexAppServerConnection(process.StandardOutput, process.StandardInput, ct);
        var session = new Session(process, connection, toolName, authHome);
        try
        {
            await connection.RequestAsync("initialize", new() { ["clientInfo"] = new JsonObject { ["name"] = "talavine-goals", ["version"] = "1" } }, ct).ConfigureAwait(false);
            await connection.NotifyAsync("initialized", ct).ConfigureAwait(false);
            var account = await connection.RequestAsync("account/read", new() { ["refreshToken"] = false }, ct).ConfigureAwait(false);
            var accountScope = AuthenticationScope(account, authHome);
            var started = await connection.RequestAsync("thread/start", new() { ["cwd"] = workspace, ["ephemeral"] = true,
                ["approvalPolicy"] = "never", ["sandbox"] = "read-only" }, ct, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            if (started["thread"] is not JsonObject thread || (bool?)thread["ephemeral"] != true || thread["path"] is not null
                || (string?)thread["id"] is not { Length: > 0 } id) throw new InvalidOperationException("The connector did not establish an ephemeral context.");
            session.ThreadId = id;
            var installed = await connection.RequestAsync("app/installed", new() { ["threadId"] = id, ["forceRefresh"] = true }, ct).ConfigureAwait(false);
            var apps = (installed["apps"] as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
            if (!apps.Any(a => (string?)a["id"] == connectorId && (bool?)a["enabled"] == true && (bool?)a["callable"] == true)
                || apps.Any(a => (string?)a["id"] != connectorId && (bool?)a["callable"] == true))
                throw new InvalidOperationException("The selected connector is not exclusively callable in this host context.");
            var status = await connection.RequestAsync("mcpServerStatus/list", new() { ["threadId"] = id, ["serverName"] = "codex_apps",
                ["detail"] = "toolsAndAuthOnly", ["limit"] = 100 }, ct).ConfigureAwait(false);
            var server = (status["data"] as JsonArray)?.OfType<JsonObject>().SingleOrDefault(s => (string?)s["name"] == "codex_apps");
            var tool = server?["tools"]?[toolName] as JsonObject ?? throw new InvalidOperationException("The scoped connector tool is unavailable.");
            session.Descriptor = ReadDescriptor(connectorId, tool) with { AuthenticationScopeSha256 = accountScope };
            return session;
        }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw new InvalidOperationException("Connector discovery failed; no action was dispatched."); }
    }
    internal static NativeConnectorDescriptor ReadDescriptor(string connectorId, JsonObject tool)
    {
        if ((string?)tool["_meta"]?["connector_id"] != connectorId)
            throw new InvalidOperationException("The connector tool's authenticated owner does not match the selected connector.");
        return new((JsonObject)tool.DeepClone(), (bool?)tool["annotations"]?["readOnlyHint"] == true,
            (bool?)tool["annotations"]?["destructiveHint"] != false);
    }
    internal static string AuthenticationScope(JsonObject response, string authHome)
    {
        if ((string?)response["account"]?["type"] != "chatgpt" || response["workspaceRouting"] is not JsonObject routing
            || (string?)routing["chatgptAccountId"] is not { Length: > 0 } accountId
            || (string?)routing["backendOrigin"] is not { Length: > 0 } origin)
            throw new InvalidOperationException("A stable authenticated native account scope is unavailable.");
        var identity = new JsonArray(PhysicalPathIdentity.Resolve(authHome), accountId, origin, (string?)routing["accountRoutingOverride"]);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToJsonString())));
    }
    private static bool Valid(string value) => value.Length is > 0 and <= 180 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
    private sealed class Session(Process process, CodexAppServerConnection connection, string tool, string authHome) : INativeConnectorSession
    {
        public string ThreadId { get; set; } = "";
        public NativeConnectorDescriptor Descriptor { get; set; } = null!;
        public async Task<JsonObject> CallAsync(JsonObject arguments, Func<CancellationToken, Task> beforeDispatch, CancellationToken ct)
        {
            var account = await connection.RequestAsync("account/read", new() { ["refreshToken"] = false }, ct).ConfigureAwait(false);
            if (AuthenticationScope(account, authHome) != Descriptor.AuthenticationScopeSha256)
                throw new InvalidOperationException("The authenticated native account changed; renew this goal's capability.");
            await beforeDispatch(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return await connection.RequestAsync("mcpServer/tool/call", new() { ["threadId"] = ThreadId, ["server"] = "codex_apps",
                ["tool"] = tool, ["arguments"] = arguments.DeepClone() }, ct, TimeSpan.FromSeconds(90)).ConfigureAwait(false);
        }
        public async ValueTask DisposeAsync()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await connection.DisposeAsync().ConfigureAwait(false);
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (TimeoutException) { }
            process.Dispose();
        }
    }
}
