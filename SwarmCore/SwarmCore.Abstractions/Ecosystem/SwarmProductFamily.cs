using System.Diagnostics;
using System.Text.Json;

namespace SwarmCore.Abstractions.Ecosystem;

/// <summary>Canonical identifiers for the four active products built on SwarmCore.</summary>
public static class SwarmProductIds
{
    public const string Talavine = "talavine";
    public const string TalavineCrm = "talavine-crm";
    public const string TalavineCode = "talavine-code";
    public const string SwarmSpan = "swarmspan";
}

/// <summary>Platform family used by <see cref="SwarmLocalEnvironment"/>.</summary>
public enum SwarmHostPlatform
{
    Windows,
    MacOS,
    Linux,
}

/// <summary>Static product identity, standalone job, and public entry URLs.</summary>
public sealed record SwarmProductDescriptor(
    string Id,
    string Name,
    string Tagline,
    string StandaloneSummary,
    string LearnMoreUrl,
    string ActionUrl,
    bool IsHostedService = false);

/// <summary>Describes an explicit, user-controlled bridge between two sibling products.</summary>
public sealed record SwarmProductBridge(
    string SourceProductId,
    string TargetProductId,
    string Title,
    string WhatConnects,
    string BoundaryRule,
    string SetupStep);

/// <summary>Read-only, secret-free local status for a desktop companion product on the current machine.</summary>
public sealed record SwarmLocalCompanionStatus(
    string ProductId,
    bool IsInstalled,
    bool IsBridgeReady,
    string StatusLabel,
    string StatusDetail,
    string? DetectedVersion = null,
    string? ActiveProfile = null);

/// <summary>Snapshot of companion readiness on this computer, safe to render in any UI or diagnostic view.</summary>
public sealed record SwarmLocalEcosystemSnapshot(
    SwarmLocalCompanionStatus Talavine,
    SwarmLocalCompanionStatus TalavineCode,
    SwarmLocalCompanionStatus SwarmSpan,
    bool CodeHasTalavineMcpConfigured,
    bool CodeHasCrmMcpConfigured)
{
    public SwarmLocalCompanionStatus? Find(string productId) => productId switch
    {
        SwarmProductIds.Talavine => Talavine,
        SwarmProductIds.TalavineCode => TalavineCode,
        SwarmProductIds.SwarmSpan => SwarmSpan,
        _ => null,
    };
}

/// <summary>
/// Testable file/environment coordinates for <see cref="SwarmProductFamily.ProbeLocalEcosystem"/>.
/// Never reads or stores credentials, bearer tokens, or private message contents.
/// </summary>
public sealed record SwarmLocalEnvironment
{
    public required SwarmHostPlatform Platform { get; init; }
    public required string HomeDirectory { get; init; }
    public string? LocalAppDataDirectory { get; init; }
    public string? DocumentsDirectory { get; init; }
    public string? XdgDataDirectory { get; init; }
    public string? TalavineDbDirectoryOverride { get; init; }
    public string? SwarmCodeHomeOverride { get; init; }
    public string? AppControlDirectoryOverride { get; init; }
    public string? SwarmSpanDataDirectoryOverride { get; init; }
    public string? SearchPath { get; init; }
    public string? ExecutableExtensions { get; init; }
    public IReadOnlyList<string> MacApplicationDirectories { get; init; } = [];

    /// <summary>Optional process-liveness override for deterministic unit testing.</summary>
    public Func<int, DateTimeOffset?>? GetProcessStartUtc { get; init; }

    public static SwarmLocalEnvironment FromCurrentProcess()
    {
        var platform = OperatingSystem.IsWindows()
            ? SwarmHostPlatform.Windows
            : OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst()
                ? SwarmHostPlatform.MacOS
                : SwarmHostPlatform.Linux;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Environment.GetEnvironmentVariable("HOME")
                ?? Environment.GetEnvironmentVariable("USERPROFILE")
                ?? string.Empty;
        }

        var searchPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var extraDirs = platform == SwarmHostPlatform.Windows
            ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm") }
            : new[] { "/opt/homebrew/bin", "/usr/local/bin", Path.Combine(home, ".local", "bin") };
        foreach (var extra in extraDirs)
        {
            if (!string.IsNullOrWhiteSpace(extra))
                searchPath = string.IsNullOrEmpty(searchPath) ? extra : searchPath + Path.PathSeparator + extra;
        }

        return new SwarmLocalEnvironment
        {
            Platform = platform,
            HomeDirectory = home,
            LocalAppDataDirectory = NullIfBlank(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            DocumentsDirectory = NullIfBlank(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            XdgDataDirectory = platform == SwarmHostPlatform.Linux
                ? NullIfBlank(Environment.GetEnvironmentVariable("XDG_DATA_HOME"))
                : null,
            TalavineDbDirectoryOverride = NullIfBlank(Environment.GetEnvironmentVariable("Talavine_DB_DIR")),
            SwarmCodeHomeOverride = NullIfBlank(Environment.GetEnvironmentVariable("SWARMCODE_HOME")),
            AppControlDirectoryOverride = NullIfBlank(Environment.GetEnvironmentVariable("SWARMCORE_APP_CONTROL_DIR")),
            SwarmSpanDataDirectoryOverride = null,
            SearchPath = searchPath,
            ExecutableExtensions = platform == SwarmHostPlatform.Windows
                ? Environment.GetEnvironmentVariable("PATHEXT")
                : null,
            MacApplicationDirectories = platform == SwarmHostPlatform.MacOS
                ? ["/Applications", Path.Combine(home, "Applications")]
                : [],
        };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>
/// Single host-neutral source of truth for the four active SwarmCore products, their explicit
/// cross-product bridges, and secret-free local companion readiness detection.
/// </summary>
public static class SwarmProductFamily
{
    public const string DefaultCrmOrigin = "https://crm.talavine.com";
    public const string DefaultCrmMcpEndpoint = "https://crm.talavine.com/mcp";
    public const string TogetherUrl = "https://talavine.com/products/together";
    public const string ClientCycleUrl = "https://talavine.com/client-cycle";

    public static SwarmProductDescriptor Talavine { get; } = new(
        SwarmProductIds.Talavine,
        "Talavine",
        "Your personal & business data hub",
        "Connect Gmail, Outlook, Microsoft 365, any work IMAP, Apple Messages, files, calendars, Matters, and local Whisper call notes on your computer — keeping work and personal separate.",
        "https://talavine.com/",
        "https://talavine.com/download");

    public static SwarmProductDescriptor TalavineCrm { get; } = new(
        SwarmProductIds.TalavineCrm,
        "Talavine CRM",
        "Clients, deals, tickets & AI helpers",
        "Run the client side of your business in one hosted workspace — contacts, deal pipelines, proposals, support tickets, custom tables, and AI helpers that don't use a paid seat.",
        "https://talavine.com/products/crm",
        "https://talavine.com/crm/signup",
        IsHostedService: true);

    public static SwarmProductDescriptor TalavineCode { get; } = new(
        SwarmProductIds.TalavineCode,
        "Talavine Code",
        "Open-source multi-model coding workspace (MIT)",
        "Make models compete and review each other with /compare --judge, route around refusals, and build websites, apps, or portable CRM extensions.",
        "https://talavine.com/talavine-code",
        "https://talavine.com/talavine-code#download");

    public static SwarmProductDescriptor SwarmSpan { get; } = new(
        SwarmProductIds.SwarmSpan,
        "SwarmSpan",
        "Mac & PC clipboard, LAN files & build bridge",
        "Share searchable clipboard history, stream SHA-256 verified files, and coordinate multi-machine builds across paired Macs and Windows PCs on your local network.",
        "https://talavine.com/swarmspan",
        "https://talavine.com/swarmspan#download");

    public static IReadOnlyList<SwarmProductDescriptor> All { get; } =
        [Talavine, TalavineCrm, TalavineCode, SwarmSpan];

    public static IReadOnlyList<SwarmProductBridge> Bridges { get; } =
    [
        new(
            SwarmProductIds.Talavine,
            SwarmProductIds.TalavineCrm,
            "One opted-in work account",
            "Read permitted CRM contacts, deals, briefings, and agenda on Today; log chosen emails, notes, contacts, or tickets with audit receipts; open CRM pages with a 1-minute signed-in link.",
            "Personal email accounts stay completely outside the connection. Nothing copies into CRM automatically in the background.",
            "In Talavine, open Accounts & connections (/crm/setup), pick one Work mailbox, and sign in to your CRM workspace."),
        new(
            SwarmProductIds.Talavine,
            SwarmProductIds.TalavineCode,
            "Local MCP & Goal Inbox",
            "Give Talavine Code read-only MCP access to your hub's emails, specs, and notes, connect to running Talavine app control on 127.0.0.1, or message running Code goals from Talavine's Agent inbox.",
            "External MCP defaults to read-only scopes for the pinned profile. Outbound sends or deletions require your approval in Talavine.",
            "Click Connect next to Talavine Code on Talavine's MCP Connectors page, or click Connect running Talavine inside Talavine Code Settings."),
        new(
            SwarmProductIds.TalavineCrm,
            SwarmProductIds.TalavineCode,
            "OAuth 2.1 MCP & Extension SDK",
            "Sign Talavine Code into your CRM workspace over OAuth 2.1 MCP to read permitted tickets/deals and record deliverable handbacks, or author portable JSON custom tables and actions with Extension SDK v1.",
            "Code acts as your user with at most your CRM role's access. Extensions never run raw SQL or cross tenant boundaries.",
            "In Talavine Code Settings → Connected apps, enter your workspace /mcp URL and click Sign in, or download the SDK from CRM /extensions."),
        new(
            SwarmProductIds.TalavineCode,
            SwarmProductIds.SwarmSpan,
            "Multi-machine peer swarm",
            "Delegate Mac DMG notarization, Windows x64/ARM64 builds, native test runs, local Ollama tasks, and file handoffs across paired computers from Talavine Code's Peers view.",
            "Each receiving computer enforces its own pairing trust, shared folders, and configured agent tools. No cloud account is used for LAN transfers.",
            "Install SwarmSpan on your computers, pair them with a 4-digit code, keep the MCP/agent bridge enabled, and open Peers in Talavine Code."),
        new(
            SwarmProductIds.Talavine,
            SwarmProductIds.SwarmSpan,
            "Ambient desk & peer bridge",
            "Talavine automatically discovers a local SwarmSpan bridge so the Assistant can move files, check paired device status, or transfer encrypted profile items to another computer you own.",
            "Clipboard and LAN transfers move directly between paired machines; disabled connectors stay off.",
            "Install and pair SwarmSpan on your Mac and PC; Talavine's built-in SwarmSpan connector finds it automatically."),
    ];

    public static SwarmProductDescriptor? FindProduct(string? productId) =>
        All.FirstOrDefault(p => string.Equals(p.Id, productId, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<SwarmProductBridge> BridgesFor(string productId) =>
        Bridges.Where(b =>
            string.Equals(b.SourceProductId, productId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(b.TargetProductId, productId, StringComparison.OrdinalIgnoreCase))
        .ToArray();

    /// <summary>Probes companion installations and bridge readiness on the current machine without reading secrets.</summary>
    public static SwarmLocalEcosystemSnapshot ProbeLocalEcosystem(SwarmLocalEnvironment? environment = null)
    {
        var env = environment ?? SwarmLocalEnvironment.FromCurrentProcess();
        var talavine = ProbeTalavine(env);
        var (code, hasTalavineMcp, hasCrmMcp) = ProbeTalavineCode(env);
        var swarmSpan = ProbeSwarmSpan(env);
        return new SwarmLocalEcosystemSnapshot(talavine, code, swarmSpan, hasTalavineMcp, hasCrmMcp);
    }

    private static SwarmLocalCompanionStatus ProbeTalavine(SwarmLocalEnvironment env)
    {
        var liveEndpoint = ProbeLiveAppControl(env, "talavine");
        if (liveEndpoint.IsLive)
        {
            var detail = string.IsNullOrWhiteSpace(liveEndpoint.Profile)
                ? "Running on this computer and ready for local app connections."
                : $"Running profile '{liveEndpoint.Profile}' and ready for local app connections.";
            return new SwarmLocalCompanionStatus(
                SwarmProductIds.Talavine,
                IsInstalled: true,
                IsBridgeReady: true,
                StatusLabel: "Running",
                StatusDetail: detail,
                DetectedVersion: liveEndpoint.Version,
                ActiveProfile: liveEndpoint.Profile);
        }

        var installed = HasTalavineInstallOrData(env);
        return installed
            ? new SwarmLocalCompanionStatus(
                SwarmProductIds.Talavine,
                IsInstalled: true,
                IsBridgeReady: false,
                StatusLabel: "Installed",
                StatusDetail: "Open Talavine to enable live local app control, or connect its stdio MCP server.")
            : new SwarmLocalCompanionStatus(
                SwarmProductIds.Talavine,
                IsInstalled: false,
                IsBridgeReady: false,
                StatusLabel: "Not installed",
                StatusDetail: "Install Talavine to bring work & personal inboxes, files, and Whisper call notes together.");
    }

    private static (SwarmLocalCompanionStatus Status, bool HasTalavineMcp, bool HasCrmMcp) ProbeTalavineCode(SwarmLocalEnvironment env)
    {
        var dataRoot = ResolveSwarmCodeDataRoot(env);
        var mcpConfigPath = Path.Combine(dataRoot, "mcp-servers.json");
        var (hasTalavineMcp, hasCrmMcp) = InspectMcpServerNamesSafe(mcpConfigPath);

        var installed = Directory.Exists(dataRoot)
            || File.Exists(mcpConfigPath)
            || IsCommandOnPath(env, "swarmcode")
            || (env.Platform == SwarmHostPlatform.Windows
                && !string.IsNullOrWhiteSpace(env.LocalAppDataDirectory)
                && (File.Exists(Path.Combine(env.LocalAppDataDirectory, "Programs", "TalavineCode", "SwarmCode.App.exe"))
                    || File.Exists(Path.Combine(env.LocalAppDataDirectory, "TalavineCode", "SwarmCode.App.exe"))))
            || (env.Platform == SwarmHostPlatform.MacOS
                && (HasMacBundle(env, "Talavine Code.app") || HasMacBundle(env, "SwarmCode.app")));

        if (!installed)
        {
            return (new SwarmLocalCompanionStatus(
                SwarmProductIds.TalavineCode,
                IsInstalled: false,
                IsBridgeReady: false,
                StatusLabel: "Not installed",
                StatusDetail: "Install open-source Talavine Code (MIT) for multi-model coding, /compare --judge, and refusal fallback."),
                false,
                false);
        }

        var connectedParts = new List<string>(2);
        if (hasTalavineMcp) connectedParts.Add("Talavine hub");
        if (hasCrmMcp) connectedParts.Add("CRM");

        var bridgeReady = connectedParts.Count > 0;
        var detail = bridgeReady
            ? $"Connected to {string.Join(" and ", connectedParts)} in mcp-servers.json."
            : "Installed on this computer. Connect Talavine or Talavine CRM in one click when needed.";

        return (new SwarmLocalCompanionStatus(
            SwarmProductIds.TalavineCode,
            IsInstalled: true,
            IsBridgeReady: bridgeReady,
            StatusLabel: bridgeReady ? "Connected" : "Installed",
            StatusDetail: detail),
            hasTalavineMcp,
            hasCrmMcp);
    }

    private static SwarmLocalCompanionStatus ProbeSwarmSpan(SwarmLocalEnvironment env)
    {
        foreach (var dataDir in ResolveSwarmSpanCandidateDirs(env))
        {
            var tokenPath = Path.Combine(dataDir, "control-token.json");
            if (HasValidControlPortSafe(tokenPath))
            {
                return new SwarmLocalCompanionStatus(
                    SwarmProductIds.SwarmSpan,
                    IsInstalled: true,
                    IsBridgeReady: true,
                    StatusLabel: "Bridge ready",
                    StatusDetail: "Local SwarmSpan control & MCP bridge is configured on this computer.");
            }
        }

        var installed = ResolveSwarmSpanCandidateDirs(env).Any(Directory.Exists)
            || (env.Platform == SwarmHostPlatform.Windows
                && !string.IsNullOrWhiteSpace(env.LocalAppDataDirectory)
                && (File.Exists(Path.Combine(env.LocalAppDataDirectory, "Programs", "SwarmSpan", "SwarmSpan.exe"))
                    || File.Exists(Path.Combine(env.LocalAppDataDirectory, "SwarmSpan", "SwarmSpan.exe"))))
            || (env.Platform == SwarmHostPlatform.MacOS && HasMacBundle(env, "SwarmSpan.app"));

        return installed
            ? new SwarmLocalCompanionStatus(
                SwarmProductIds.SwarmSpan,
                IsInstalled: true,
                IsBridgeReady: false,
                StatusLabel: "Installed",
                StatusDetail: "Start SwarmSpan and enable its local MCP bridge to delegate cross-device files and builds.")
            : new SwarmLocalCompanionStatus(
                SwarmProductIds.SwarmSpan,
                IsInstalled: false,
                IsBridgeReady: false,
                StatusLabel: "Not installed",
                StatusDetail: "Install SwarmSpan to share clipboards, LAN files, and multi-machine builds across Mac and PC.");
    }

    private static bool HasTalavineInstallOrData(SwarmLocalEnvironment env)
    {
        if (!string.IsNullOrWhiteSpace(env.TalavineDbDirectoryOverride) && Directory.Exists(env.TalavineDbDirectoryOverride))
            return true;

        var dataCandidates = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(env.LocalAppDataDirectory))
            dataCandidates.Add(Path.Combine(env.LocalAppDataDirectory, "Talavine"));
        if (env.Platform == SwarmHostPlatform.MacOS && !string.IsNullOrWhiteSpace(env.HomeDirectory))
            dataCandidates.Add(Path.Combine(env.HomeDirectory, "Library", "Application Support", "Talavine"));
        if (env.Platform == SwarmHostPlatform.Linux)
        {
            var xdg = env.XdgDataDirectory ?? Path.Combine(env.HomeDirectory, ".local", "share");
            dataCandidates.Add(Path.Combine(xdg, "Talavine"));
        }

        if (dataCandidates.Any(dir => File.Exists(Path.Combine(dir, "profiles.json")) || Directory.Exists(Path.Combine(dir, "profiles"))))
            return true;

        if (env.Platform == SwarmHostPlatform.Windows && !string.IsNullOrWhiteSpace(env.LocalAppDataDirectory))
        {
            if (File.Exists(Path.Combine(env.LocalAppDataDirectory, "Programs", "Talavine", "Talavine.App.exe"))
                || File.Exists(Path.Combine(env.LocalAppDataDirectory, "TalavineApp", "Talavine.App.exe")))
                return true;
        }

        if (env.Platform == SwarmHostPlatform.MacOS && HasMacBundle(env, "Talavine.app"))
            return true;

        return false;
    }

    private static (bool IsLive, string? Profile, string? Version) ProbeLiveAppControl(SwarmLocalEnvironment env, string appName)
    {
        var dirs = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(env.AppControlDirectoryOverride))
        {
            dirs.Add(env.AppControlDirectoryOverride);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(env.LocalAppDataDirectory))
                dirs.Add(Path.Combine(env.LocalAppDataDirectory, "SwarmCore", "app-control"));
            if (env.Platform == SwarmHostPlatform.MacOS)
            {
                if (!string.IsNullOrWhiteSpace(env.HomeDirectory))
                    dirs.Add(Path.Combine(env.HomeDirectory, "Library", "Application Support", "SwarmCore", "app-control"));
                if (!string.IsNullOrWhiteSpace(env.DocumentsDirectory))
                    dirs.Add(Path.Combine(env.DocumentsDirectory, "SwarmCore", "app-control"));
            }
        }

        var liveness = env.GetProcessStartUtc ?? DefaultGetProcessStartUtc;
        foreach (var dir in dirs.Distinct(env.Platform == SwarmHostPlatform.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            var path = Path.Combine(dir, appName + ".json");
            try
            {
                if (!File.Exists(path)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!TryGetInt32CaseInsensitive(root, "processId", out var pid) || pid <= 0) continue;

                var actualStart = liveness(pid);
                if (actualStart is null) continue;

                if (TryGetStringCaseInsensitive(root, "processStartUtc", out var recordedRaw)
                    && DateTimeOffset.TryParse(recordedRaw, out var recordedStart)
                    && Math.Abs((actualStart.Value - recordedStart).TotalSeconds) >= 2)
                {
                    continue;
                }

                TryGetStringCaseInsensitive(root, "profile", out var profile);
                TryGetStringCaseInsensitive(root, "version", out var version);
                return (true, NullIfBlank(profile), NullIfBlank(version));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Ignore unreadable or transient files; never surface raw contents.
            }
        }

        return (false, null, null);
    }

    private static string ResolveSwarmCodeDataRoot(SwarmLocalEnvironment env)
    {
        if (!string.IsNullOrWhiteSpace(env.SwarmCodeHomeOverride))
            return env.SwarmCodeHomeOverride;

        return env.Platform switch
        {
            SwarmHostPlatform.Windows => Path.Combine(
                env.LocalAppDataDirectory ?? Path.Combine(env.HomeDirectory, "AppData", "Local"), "SwarmCode"),
            SwarmHostPlatform.MacOS => Path.Combine(env.HomeDirectory, "Library", "Application Support", "SwarmCode"),
            _ => Path.Combine(env.XdgDataDirectory ?? Path.Combine(env.HomeDirectory, ".local", "share"), "SwarmCode"),
        };
    }

    private static IReadOnlyList<string> ResolveSwarmSpanCandidateDirs(SwarmLocalEnvironment env)
    {
        if (!string.IsNullOrWhiteSpace(env.SwarmSpanDataDirectoryOverride))
            return [env.SwarmSpanDataDirectoryOverride];

        var list = new List<string>(3);
        if (env.Platform == SwarmHostPlatform.MacOS && !string.IsNullOrWhiteSpace(env.HomeDirectory))
            list.Add(Path.Combine(env.HomeDirectory, "Library", "Application Support", "SwarmSpan"));
        if (!string.IsNullOrWhiteSpace(env.LocalAppDataDirectory))
            list.Add(Path.Combine(env.LocalAppDataDirectory, "SwarmSpan"));
        if (env.Platform == SwarmHostPlatform.Linux && !string.IsNullOrWhiteSpace(env.HomeDirectory))
            list.Add(Path.Combine(env.XdgDataDirectory ?? Path.Combine(env.HomeDirectory, ".local", "share"), "SwarmSpan"));
        return list;
    }

    private static (bool HasTalavine, bool HasCrm) InspectMcpServerNamesSafe(string path)
    {
        try
        {
            if (!File.Exists(path)) return (false, false);
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (false, false);
            if (!TryGetPropertyCaseInsensitive(doc.RootElement, "mcpServers", out var servers)
                || servers.ValueKind != JsonValueKind.Object)
                return (false, false);

            var hasTalavine = false;
            var hasCrm = false;
            foreach (var prop in servers.EnumerateObject())
            {
                if (string.Equals(prop.Name, "talavine", StringComparison.OrdinalIgnoreCase))
                    hasTalavine = true;
                else if (string.Equals(prop.Name, "crm", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "swarmcrm", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "talavine-crm", StringComparison.OrdinalIgnoreCase))
                    hasCrm = true;
                else if (prop.Value.ValueKind == JsonValueKind.Object
                    && TryGetStringCaseInsensitive(prop.Value, "url", out var url)
                    && url is not null
                    && url.Contains(".crm.talavine.com", StringComparison.OrdinalIgnoreCase))
                    hasCrm = true;
            }
            return (hasTalavine, hasCrm);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (false, false);
        }
    }

    private static bool HasValidControlPortSafe(string tokenPath)
    {
        try
        {
            if (!File.Exists(tokenPath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(tokenPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            return TryGetInt32CaseInsensitive(root, "port", out var port)
                && port is >= 1 and <= 65535
                && TryGetStringCaseInsensitive(root, "token", out var token)
                && !string.IsNullOrWhiteSpace(token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool HasMacBundle(SwarmLocalEnvironment env, string bundleName) =>
        env.MacApplicationDirectories.Any(dir => !string.IsNullOrWhiteSpace(dir) && Directory.Exists(Path.Combine(dir, bundleName)));

    private static bool IsCommandOnPath(SwarmLocalEnvironment env, string commandName)
    {
        if (string.IsNullOrWhiteSpace(env.SearchPath)) return false;
        var extensions = env.Platform == SwarmHostPlatform.Windows
            ? (env.ExecutableExtensions ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Append(".ps1")
                .ToArray()
            : [string.Empty];

        foreach (var dir in env.SearchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions)
            {
                try
                {
                    if (File.Exists(Path.Combine(dir.Trim(), commandName + ext)))
                        return true;
                }
                catch (ArgumentException) { }
            }
        }
        return false;
    }

    private static DateTimeOffset? DefaultGetProcessStartUtc(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            return proc.HasExited ? null : new DateTimeOffset(proc.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryGetStringCaseInsensitive(JsonElement obj, string name, out string? value)
    {
        if (TryGetPropertyCaseInsensitive(obj, name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString();
            return true;
        }
        value = null;
        return false;
    }

    private static bool TryGetInt32CaseInsensitive(JsonElement obj, string name, out int value)
    {
        if (TryGetPropertyCaseInsensitive(obj, name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
            return true;
        value = 0;
        return false;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
