namespace SwarmCore.Abstractions.Ecosystem;

/// <summary>Supported cross-product handoff workflows across the four active SwarmCore products.</summary>
public enum SwarmHandoffKind
{
    MatterToCode,
    MessageToCode,
    CrmTicketToCode,
    CrmExtensionToCode,
    CodeDeliverableToCrm,
    CodeBuildToSwarmSpan,
}

/// <summary>
/// A concrete, end-to-end multi-product workflow recipe demonstrating how independent SwarmCore
/// products snap together through explicit, user-initiated bridges.
/// </summary>
public sealed record SwarmFamilyWorkflowRecipe(
    string Id,
    string Title,
    string ProblemSolved,
    IReadOnlyList<string> ProductIds,
    IReadOnlyList<string> Steps,
    string BoundaryNote);

/// <summary>
/// Deterministic, secret-free prompt generated for Talavine Code that names only stable
/// resource references (<c>talavine://</c> URIs, CRM ticket numbers, or tenant MCP URLs) so
/// Code fetches live, role-scoped details over MCP instead of copying raw threads or secrets.
/// </summary>
public sealed record SwarmCodeHandoffPrompt(
    SwarmHandoffKind Kind,
    string Title,
    string TargetReference,
    string PromptText);

/// <summary>
/// Builds secret-free, user-initiated handoff prompts and workflow recipes across
/// Talavine, Talavine CRM, Talavine Code, and SwarmSpan.
/// </summary>
public static class SwarmProductHandoff
{
    /// <summary>Four canonical coupled workflows across the Talavine product family.</summary>
    public static IReadOnlyList<SwarmFamilyWorkflowRecipe> Workflows { get; } =
    [
        new(
            "inquiry-to-proposal",
            "Client inquiry to signed proposal",
            "Turn an email in your work inbox into a tracked CRM deal, proposal acceptance link, and client onboarding checklist without double entry.",
            [SwarmProductIds.Talavine, SwarmProductIds.TalavineCrm],
            [
                "Connect one opted-in Work mailbox in Talavine (personal mail stays outside).",
                "Choose 'Send to CRM as inquiry' on the client's message or ask the Assistant.",
                "Review the brief and send the CRM proposal acceptance link from your workspace.",
                "Follow delivery tasks and follow-ups from Today's CRM card."
            ],
            "Personal email stays local; CRM records stay tenant-scoped; nothing copies into CRM in the background."),
        new(
            "ticket-to-tested-fix",
            "Client bug or spec to multi-model fix",
            "Fix a customer issue or build a requested change using real inbox specs and CRM tickets without copy-pasting threads into an editor.",
            [SwarmProductIds.Talavine, SwarmProductIds.TalavineCrm, SwarmProductIds.TalavineCode],
            [
                "Copy a secret-free handoff prompt from a Talavine Matter or a Talavine CRM ticket.",
                "Run Talavine Code connected to local Talavine MCP and your CRM workspace OAuth 2.1 MCP.",
                "Use /versus or /compare --judge to pit models against the real requirements and review diffs.",
                "Record a deliverable note back to the CRM case or Talavine task with an idempotent operation id."
            ],
            "External MCP defaults to read-only for Talavine; CRM enforces your own user role; outbound replies remain human-reviewed."),
        new(
            "cross-os-release",
            "One codebase to Mac + Windows releases",
            "Build, sign, and test across an Apple Silicon Mac and Windows x64/ARM64 PCs without emailing zip files or juggling cloud storage.",
            [SwarmProductIds.TalavineCode, SwarmProductIds.SwarmSpan],
            [
                "Install and pair your Mac and Windows PCs once with SwarmSpan on your local network.",
                "Keep SwarmSpan's local MCP bridge enabled and open /peers inside Talavine Code.",
                "Assign the Mac DMG build/notarization and Windows x64/ARM64 builds to the paired machines.",
                "Pull finished artifacts and SHA-256 receipts back to your desk."
            ],
            "Files, clipboards, and peer work move directly across your own paired devices with no cloud intermediary."),
        new(
            "custom-crm-extension",
            "Custom CRM tables and workflows without Enterprise pricing",
            "Give your business custom CRM tables, forms, and actions tailored to how you work without upgrading to an Enterprise CRM tier.",
            [SwarmProductIds.TalavineCrm, SwarmProductIds.TalavineCode],
            [
                "Copy the Extension SDK handoff prompt from CRM Settings → Connected apps and bridges.",
                "Author and validate a portable JSON package in Talavine Code against /extension-sdk/v1/README.txt.",
                "Import and preview the package in CRM /extensions with strict tenant isolation and version checks."
            ],
            "Extensions run inside strict tenant isolation without raw SQL, schema DDL, or cross-tenant access.")
    ];

    /// <summary>Builds a secret-free prompt for Talavine Code referencing a local Talavine Matter.</summary>
    public static SwarmCodeHandoffPrompt ForMatter(string matterId, string? matterTitle = null, string? crmTenantHost = null)
    {
        var cleanId = RequireSingleToken(matterId, nameof(matterId));
        var reference = $"talavine://matter/{cleanId}";
        var titleSuffix = SanitizeSingleLine(matterTitle);
        var label = string.IsNullOrEmpty(titleSuffix) ? $"Matter {cleanId}" : $"Matter \"{titleSuffix}\" ({cleanId})";
        var crmClause = TryNormalizeHttpsOrigin(crmTenantHost, out var crmOrigin)
            ? $" If you also need deal or ticket status, inspect your connected CRM MCP workspace ({crmOrigin}/mcp)."
            : string.Empty;

        var prompt =
            $"Inspect {label} via the connected `talavine` MCP server (resource reference `{reference}`) before proposing changes. " +
            $"Check linked emails, documents, and any conflicting requirements side by side.{crmClause} " +
            "Propose a minimal plan, verify tests in this repository, and summarize the changes with source references. " +
            "Do not send external emails or mutate CRM records without explicit confirmation.";

        return new SwarmCodeHandoffPrompt(
            SwarmHandoffKind.MatterToCode,
            $"Work on {label} in Talavine Code",
            reference,
            prompt);
    }

    /// <summary>Builds a secret-free prompt for Talavine Code referencing a single local Talavine message.</summary>
    public static SwarmCodeHandoffPrompt ForMessage(string accountId, string messageId, string? subjectHint = null)
    {
        var cleanAccount = RequireSingleToken(accountId, nameof(accountId));
        var cleanMessage = RequireSingleToken(messageId, nameof(messageId));
        var reference = $"talavine://message/{cleanAccount}/{cleanMessage}";
        var subject = SanitizeSingleLine(subjectHint);
        var about = string.IsNullOrEmpty(subject) ? reference : $"\"{subject}\" ({reference})";

        var prompt =
            $"Read the local Talavine message {about} through your connected `talavine` MCP server (and related thread messages if needed). " +
            "Identify the requested engineering change or bug, inspect the matching code in this repository, implement and test the fix, " +
            "and prepare a concise status summary I can review before replying.";

        return new SwarmCodeHandoffPrompt(
            SwarmHandoffKind.MessageToCode,
            "Investigate message in Talavine Code",
            reference,
            prompt);
    }

    /// <summary>Builds a secret-free prompt for Talavine Code referencing a CRM support ticket on an HTTPS tenant host.</summary>
    public static SwarmCodeHandoffPrompt ForCrmTicket(string crmTenantHost, string ticketNumber, string? subjectHint = null, bool includeTalavineHubHint = true)
    {
        var crmOrigin = RequireHttpsOrigin(crmTenantHost, nameof(crmTenantHost));
        var cleanTicket = RequireSingleToken(ticketNumber, nameof(ticketNumber));
        var reference = $"crm:ticket:{cleanTicket}";
        var mcpUrl = $"{crmOrigin}/mcp";
        var subject = SanitizeSingleLine(subjectHint);
        var label = string.IsNullOrEmpty(subject) ? cleanTicket : $"{cleanTicket} ({subject})";
        var hubClause = includeTalavineHubHint
            ? " If local emails, specs, or call notes are relevant, check your connected `talavine` MCP hub as well."
            : string.Empty;

        var prompt =
            $"Inspect Talavine CRM support ticket `{label}` via your connected CRM OAuth MCP server (`{mcpUrl}`).{hubClause} " +
            "Reproduce the issue in this repository, fix it with passing tests, and prepare a deliverable handback note for the CRM case using a deterministic `apps.operation_id` so retries stay idempotent. " +
            "Do not send a customer reply automatically.";

        return new SwarmCodeHandoffPrompt(
            SwarmHandoffKind.CrmTicketToCode,
            $"Fix CRM ticket {cleanTicket} in Talavine Code",
            reference,
            prompt);
    }

    /// <summary>Builds a secret-free prompt for Talavine Code to author a portable JSON CRM Extension SDK v1 package.</summary>
    public static SwarmCodeHandoffPrompt ForCrmExtension(string crmTenantHost, string? goalHint = null)
    {
        var crmOrigin = RequireHttpsOrigin(crmTenantHost, nameof(crmTenantHost));
        var sdkUrl = $"{crmOrigin}/extension-sdk/v1/README.txt";
        var mcpUrl = $"{crmOrigin}/mcp";
        var goal = SanitizeSingleLine(goalHint);
        var goalClause = string.IsNullOrEmpty(goal)
            ? "Design a portable JSON Extension SDK v1 package (custom tables, forms, and bounded set/add actions) matching my workspace needs."
            : $"Build a portable JSON Extension SDK v1 package for: {goal}.";

        var prompt =
            $"Fetch and follow `{sdkUrl}` (and inspect permitted schema context via `{mcpUrl}` if connected). " +
            $"{goalClause} " +
            "Validate all field types, stable IDs, additive upgrade safety, and tenant-isolation constraints so the package imports cleanly in CRM `/extensions` without custom SQL.";

        return new SwarmCodeHandoffPrompt(
            SwarmHandoffKind.CrmExtensionToCode,
            "Author a CRM Extension SDK v1 package",
            sdkUrl,
            prompt);
    }

    /// <summary>Builds a prompt for Talavine Code to coordinate a multi-machine build via SwarmSpan peers.</summary>
    public static SwarmCodeHandoffPrompt ForSwarmSpanPeerBuild(string buildGoal)
    {
        var cleanGoal = SanitizeSingleLine(buildGoal);
        if (string.IsNullOrWhiteSpace(cleanGoal))
            throw new ArgumentException("A non-empty build goal is required.", nameof(buildGoal));

        var prompt =
            $"Check paired devices via `peers.list` (SwarmSpan bridge), verify each target machine's advertised OS/architecture and readiness, " +
            $"and coordinate this build across my paired computers: {cleanGoal}. " +
            "Pull finished artifacts and logs back with SHA-256 verification instead of relying on unverified launch messages.";

        return new SwarmCodeHandoffPrompt(
            SwarmHandoffKind.CodeBuildToSwarmSpan,
            "Run cross-machine build via SwarmSpan",
            "swarmspan://peers",
            prompt);
    }

    private static string RequireSingleToken(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A non-empty identifier is required.", paramName);

        var trimmed = value.Trim();
        if (trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace))
            throw new ArgumentException("Identifier must not contain whitespace or control characters.", paramName);

        return trimmed;
    }

    private static string RequireHttpsOrigin(string hostOrUrl, string paramName)
    {
        if (!TryNormalizeHttpsOrigin(hostOrUrl, out var origin))
            throw new ArgumentException("Provide a valid public HTTPS CRM host or URL.", paramName);

        return origin;
    }

    public static bool TryNormalizeHttpsOrigin(string? hostOrUrl, out string normalizedOrigin)
    {
        normalizedOrigin = string.Empty;
        if (string.IsNullOrWhiteSpace(hostOrUrl))
            return false;

        var raw = hostOrUrl.Trim();
        if (raw.Any(char.IsControl) || raw.Any(char.IsWhiteSpace))
            return false;

        var candidate = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(uri.Host) || uri.IsLoopback)
            return false;

        normalizedOrigin = uri.IsDefaultPort
            ? $"https://{uri.Host.ToLowerInvariant()}"
            : $"https://{uri.Host.ToLowerInvariant()}:{uri.Port}";
        return true;
    }

    private static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var chars = value.Trim()
            .Select(c => char.IsControl(c) ? ' ' : c)
            .ToArray();
        var collapsed = string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length > 140 ? collapsed[..140].TrimEnd() : collapsed;
    }
}
