using System.Text;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Interactions;

namespace SwarmCore.Agent.Playbooks;

/// <summary>
/// Commercial and distribution tier for a Process Playbook packet.
/// Supports built-in starter playbooks today as well as first-party Pro Packs, partner-authored
/// industry playbooks, and portable custom workspace playbooks.
/// </summary>
public enum PlaybookCatalogTier
{
    Included = 0,
    ProPack = 1,
    PartnerPack = 2,
    WorkspaceCustom = 3
}

/// <summary>
/// How a playbook step interacts with CRM, external services, secrets, or time/human review gates.
/// </summary>
public enum PlaybookStepExecutionLane
{
    CrmAutomatic = 0,
    DirectServiceApi = 1,
    BrowserOrConsoleGuided = 2,
    SecretVaultHandoff = 3,
    TimeGateOrHumanReview = 4
}

public enum PlaybookStepStatus
{
    Pending = 0,
    ActionRequired = 1,
    WaitingExternalGate = 2,
    Blocked = 3,
    Completed = 4
}

public sealed record PlaybookStepDefinition(
    int StepNumber,
    string StepId,
    string Title,
    string PlainSummary,
    PlaybookStepExecutionLane Lane,
    string VerificationCriteria,
    string? CrmInspectionPath = null);

public sealed record PlaybookManifest
{
    public required string Id { get; init; }
    public string Version { get; init; } = "1.0.0";
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public required string OutcomePromise { get; init; }
    public required string Category { get; init; }
    public PlaybookCatalogTier Tier { get; init; } = PlaybookCatalogTier.Included;
    public string Publisher { get; init; } = "Talavine";
    public string? RequiredProductCode { get; init; }
    public string PriceDisplay { get; init; } = "Included";
    public IReadOnlyList<string> TriggerPhrases { get; init; } = [];
    public required string McpPromptName { get; init; }
    public required string SkillName { get; init; }
    public IReadOnlyList<PlaybookStepDefinition> Steps { get; init; } = [];

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 80 || !PlaybookPolicies.KebabIdRegex().IsMatch(Id))
            throw new ArgumentException("Playbook Id must be 1-80 lowercase letters, digits, or hyphens.", nameof(Id));
        if (string.IsNullOrWhiteSpace(Title) || Title.Length > 140)
            throw new ArgumentException("Playbook Title must be 1-140 characters.", nameof(Title));
        if (string.IsNullOrWhiteSpace(Summary) || Summary.Length > 500)
            throw new ArgumentException("Playbook Summary must be 1-500 characters.", nameof(Summary));
        if (string.IsNullOrWhiteSpace(OutcomePromise) || OutcomePromise.Length > 400)
            throw new ArgumentException("Playbook OutcomePromise must be 1-400 characters.", nameof(OutcomePromise));
        if (string.IsNullOrWhiteSpace(Category) || Category.Length > 80)
            throw new ArgumentException("Playbook Category must be 1-80 characters.", nameof(Category));
        if (string.IsNullOrWhiteSpace(McpPromptName) || McpPromptName.Length > 80)
            throw new ArgumentException("Playbook McpPromptName must be 1-80 characters.", nameof(McpPromptName));
        if (string.IsNullOrWhiteSpace(SkillName) || SkillName.Length > 80)
            throw new ArgumentException("Playbook SkillName must be 1-80 characters.", nameof(SkillName));
        if (Tier is PlaybookCatalogTier.ProPack or PlaybookCatalogTier.PartnerPack
            && string.IsNullOrWhiteSpace(RequiredProductCode))
        {
            throw new ArgumentException("Commercial ProPack and PartnerPack playbooks must declare a RequiredProductCode SKU.", nameof(RequiredProductCode));
        }
        if (Steps is null || Steps.Count is < 1 or > 15)
            throw new ArgumentException("A playbook must define between 1 and 15 ordered steps.", nameof(Steps));

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Steps.Count; i++)
        {
            var s = Steps[i];
            if (s.StepNumber != i + 1)
                throw new ArgumentException($"Step '{s.StepId}' must have sequential StepNumber {i + 1}.", nameof(Steps));
            if (string.IsNullOrWhiteSpace(s.StepId) || !PlaybookPolicies.KebabIdRegex().IsMatch(s.StepId))
                throw new ArgumentException($"StepId '{s.StepId}' must be lowercase alphanumeric with hyphens.", nameof(Steps));
            if (!seenIds.Add(s.StepId))
                throw new ArgumentException($"Duplicate StepId '{s.StepId}' in playbook '{Id}'.", nameof(Steps));
            if (string.IsNullOrWhiteSpace(s.Title) || s.Title.Length > 140)
                throw new ArgumentException($"Step '{s.StepId}' requires a concise title.", nameof(Steps));
            if (string.IsNullOrWhiteSpace(s.PlainSummary) || s.PlainSummary.Length > 500)
                throw new ArgumentException($"Step '{s.StepId}' requires a plain-language summary.", nameof(Steps));
            if (s.CrmInspectionPath is not null && !PlaybookPolicies.IsSafeRelativeAppPath(s.CrmInspectionPath))
                throw new ArgumentException($"Step '{s.StepId}' CrmInspectionPath must be a safe workspace-relative path starting with '/'.", nameof(Steps));
        }
    }
}

/// <summary>
/// Directs the user to enter a password, app password, or API key directly into the encrypted
/// workspace vault UI or approved local secret store—never into chat messages or LLM tool arguments.
/// </summary>
public sealed record PlaybookSecretHandoff(
    string SecretLabel,
    string VaultSetupPath,
    string Instructions,
    string WhyNeverInChat = "Passwords and API keys are saved directly in your encrypted workspace vault—never paste them into chat.");

/// <summary>
/// Ready-to-copy records, embed snippets, or webhook URLs produced by a playbook step.
/// </summary>
public sealed record PlaybookArtifactSnippet(
    string Label,
    string Format,
    string Content,
    string? HelpNote = null);

public sealed record PlaybookStepEvaluation
{
    public required int StepNumber { get; init; }
    public required string StepId { get; init; }
    public required string Title { get; init; }
    public required string PlainSummary { get; init; }
    public required PlaybookStepExecutionLane Lane { get; init; }
    public required PlaybookStepStatus Status { get; init; }
    public required string LiveEvidenceSummary { get; init; }
    public string? NextActionPrompt { get; init; }
    public SetupMissingDetails? MissingDetails { get; init; }
    public PlaybookSecretHandoff? SecretHandoff { get; init; }
    public IReadOnlyList<PlaybookArtifactSnippet> Artifacts { get; init; } = [];
    public string? VerificationToolName { get; init; }
    public string? CrmInspectionPath { get; init; }
    public PlaybookGuidedCoach? GuidedCoach { get; init; }
}

public sealed record PlaybookCatalogSummary(
    string Id,
    string Version,
    string Title,
    string Summary,
    string OutcomePromise,
    string Category,
    PlaybookCatalogTier Tier,
    string Publisher,
    string PriceDisplay,
    string? RequiredProductCode,
    bool IsEntitled,
    int CompletedSteps,
    int TotalSteps,
    int ProgressPercent,
    bool IsFullyOperational,
    string? CurrentStepTitle,
    string McpPromptName,
    IReadOnlyList<string> TriggerPhrases);

public sealed record PlaybookRunSnapshot
{
    public required PlaybookManifest Manifest { get; init; }
    public required bool IsEntitled { get; init; }
    public string? EntitlementNote { get; init; }
    public required int CompletedSteps { get; init; }
    public required int TotalSteps { get; init; }
    public required int ProgressPercent { get; init; }
    public required bool IsFullyOperational { get; init; }
    public PlaybookStepEvaluation? CurrentStep { get; init; }
    public IReadOnlyList<PlaybookStepEvaluation> Steps { get; init; } = [];
    public required string AgentGuidance { get; init; }
}

public sealed record PlaybookStepApplyResult(
    bool Ok,
    string PlaybookId,
    string AppliedStepId,
    string Message,
    PlaybookRunSnapshot? Snapshot = null);

/// <summary>
/// Portable, JSON-serializable custom or commercial playbook definition (<c>talavine.playbook/v1</c>)
/// so vertical/partner playbooks can be authored, exported, imported, and sold without custom code.
/// </summary>
public sealed record PortablePlaybookPackage
{
    public string SchemaVersion { get; init; } = PlaybookPolicies.SchemaVersion;
    public required PlaybookManifest Manifest { get; init; }
    public IReadOnlyDictionary<string, string> DefaultParameters { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<PortablePlaybookCheckRule> CheckRules { get; init; } = [];

    public void Validate()
    {
        if (!string.Equals(SchemaVersion, PlaybookPolicies.SchemaVersion, StringComparison.Ordinal))
            throw new ArgumentException($"Unsupported playbook schema '{SchemaVersion}'. Expected '{PlaybookPolicies.SchemaVersion}'.");
        ArgumentNullException.ThrowIfNull(Manifest);
        ArgumentNullException.ThrowIfNull(DefaultParameters);
        Manifest.Validate();

        var normalizedParams = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in DefaultParameters)
        {
            if (string.IsNullOrWhiteSpace(k) || k.Trim().Length > 80)
                throw new ArgumentException("DefaultParameter keys must be 1-80 characters.");
            if (!normalizedParams.TryAdd(k.Trim(), v))
                throw new ArgumentException($"Duplicate DefaultParameter key '{k.Trim()}'.");
        }

        PlaybookPolicies.RefuseCredentialInAnswers(normalizedParams);
    }
}

public sealed record PortablePlaybookCheckRule(
    string StepId,
    string CheckType,
    string? TargetKey = null,
    int MinimumCount = 1);

public static partial class PlaybookPolicies
{
    public const string SchemaVersion = "talavine.playbook/v1";
    public const string DefaultPlaybooksHubPath = "/business/playbooks";

    // Curated starter playbook IDs shipped out-of-the-box in every workspace.
    public const string ColdOutreachPlaybookId = "cold-outreach-engine";
    public const string WebsiteStorefrontPlaybookId = "website-and-storefront";
    public const string CustomerSupportPlaybookId = "customer-support-desk";

    public static bool IsSafeRelativeAppPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var trimmed = path.Trim();
        if (path.Length > 200 || trimmed.Length == 0 || path.Any(char.IsControl))
            return false;

        if (trimmed[0] != '/'
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("/\\", StringComparison.Ordinal))
        {
            return false;
        }

        var queryOrFragmentIndex = trimmed.IndexOfAny(['?', '#']);
        var pathPortion = queryOrFragmentIndex >= 0 ? trimmed[..queryOrFragmentIndex] : trimmed;
        if (pathPortion.Contains(':', StringComparison.Ordinal))
            return false;

        return true;
    }

    public static string CombineOrigin(string? origin, string? path)
    {
        Uri? validOrigin = null;
        string? cleanOrigin = null;
        if (!string.IsNullOrWhiteSpace(origin)
            && Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var parsedOrigin)
            && parsedOrigin.UserInfo.Length == 0
            && (parsedOrigin.Scheme == Uri.UriSchemeHttps || parsedOrigin.Scheme == Uri.UriSchemeHttp))
        {
            validOrigin = parsedOrigin;
            cleanOrigin = parsedOrigin.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        }

        string safePath = DefaultPlaybooksHubPath;
        if (IsSafeRelativeAppPath(path))
        {
            safePath = path!.Trim();
        }
        else if (cleanOrigin is not null
                 && !string.IsNullOrWhiteSpace(path)
                 && path.Trim().StartsWith(cleanOrigin + "/", StringComparison.OrdinalIgnoreCase))
        {
            var remainder = path.Trim()[cleanOrigin.Length..];
            if (IsSafeRelativeAppPath(remainder))
                safePath = remainder;
        }

        return validOrigin is not null ? cleanOrigin + safePath : safePath;
    }

    public static void RefuseCredentialInAnswers(IReadOnlyDictionary<string, string?>? answers)
    {
        if (answers is null) return;
        foreach (var (key, value) in answers)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var trimmedKey = key.Trim();
            if (SetupMissingDetails.IsAuthorityField(trimmedKey))
                throw new ArgumentException($"Field '{trimmedKey}' controls workspace authority or spend and must be confirmed directly by the owner rather than inferred.");

            var lowerKey = trimmedKey.ToLowerInvariant();
            if (CredentialPatterns.IsCredentialProperty(trimmedKey)
                || InteractionCompletionCanonicalizer.IsSensitiveField(trimmedKey, [])
                || lowerKey.Contains("password", StringComparison.Ordinal)
                || lowerKey.Contains("passwd", StringComparison.Ordinal)
                || lowerKey.Contains("pwd", StringComparison.Ordinal)
                || lowerKey.Contains("passphrase", StringComparison.Ordinal)
                || lowerKey.Contains("secret", StringComparison.Ordinal)
                || lowerKey.Contains("credential", StringComparison.Ordinal)
                || lowerKey.Contains("apikey", StringComparison.Ordinal)
                || lowerKey.Contains("api_key", StringComparison.Ordinal)
                || lowerKey.Contains("api-key", StringComparison.Ordinal)
                || lowerKey.Contains("privatekey", StringComparison.Ordinal)
                || lowerKey.Contains("private_key", StringComparison.Ordinal)
                || lowerKey.Contains("private-key", StringComparison.Ordinal)
                || lowerKey.Contains("bearer", StringComparison.Ordinal)
                || lowerKey.Contains("token", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Field '{trimmedKey}' is a secret credential. Enter passwords and API keys directly in the encrypted workspace vault link rather than passing them through chat or playbook answers.");
            }

            if (!string.IsNullOrWhiteSpace(value)
                && (CredentialPatterns.Describe(value) is not null
                    || CredentialPatterns.ContainsSourceCredentialLiteral(value)
                    || value.Contains("whsec_", StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"The value for '{trimmedKey}' looks like an API key or secret token. Never pass credentials in chat—use the vault setup link instead.");
            }
        }
    }

    /// <summary>
    /// Builds clear, model-agnostic coaching instructions for ANY connected agent (Talavine Assistant,
    /// Talavine Code, CRM Assistant, OpenAI Dot/ChatGPT, Claude Desktop, Cursor, or Codex).
    /// </summary>
    public static string ComposeAgentGuidance(
        PlaybookManifest manifest,
        IReadOnlyList<PlaybookStepEvaluation> evaluations,
        bool isEntitled,
        string? crmBaseOrigin = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(evaluations);

        var sb = new StringBuilder();
        sb.AppendLine($"# Guided Playbook: {manifest.Title} ({manifest.Id} v{manifest.Version})");

        if (!isEntitled)
        {
            sb.AppendLine($"Status: Locked ({manifest.Tier} — {manifest.PriceDisplay}, SKU `{manifest.RequiredProductCode}`).");
            sb.AppendLine("Explain what this playbook sets up in 2 plain sentences and offer to unlock it from the workspace Playbooks hub (`/business/playbooks`).");
            return sb.ToString().Trim();
        }

        var completed = evaluations.Count(s => s.Status == PlaybookStepStatus.Completed);
        sb.AppendLine($"Progress: {completed} of {evaluations.Count} steps verified.");

        var doneList = evaluations.Where(s => s.Status == PlaybookStepStatus.Completed).ToList();
        if (doneList.Count > 0)
        {
            sb.AppendLine("Already verified in workspace (do NOT re-ask these):");
            foreach (var d in doneList)
                sb.AppendLine($"- Step {d.StepNumber} ({d.Title}): {d.LiveEvidenceSummary}");
        }

        var current = evaluations.FirstOrDefault(s => s.Status != PlaybookStepStatus.Completed);
        if (current is null)
        {
            sb.AppendLine("All steps are verified and operational! Summarize what is running in plain language and point the user to their review queue so they stay in control.");
            return sb.ToString().Trim();
        }

        sb.AppendLine();
        sb.AppendLine($"## Current Step -> Step {current.StepNumber} of {evaluations.Count}: {current.Title}");
        sb.AppendLine($"Lane: {current.Lane} | Status: {current.Status}");
        sb.AppendLine($"What CRM sees right now: {current.LiveEvidenceSummary}");
        if (!string.IsNullOrWhiteSpace(current.NextActionPrompt))
            sb.AppendLine($"Next action: {current.NextActionPrompt}");

        if (current.SecretHandoff is { } secret)
        {
            var vaultUrl = CombineOrigin(crmBaseOrigin, secret.VaultSetupPath);
            sb.AppendLine($"SECRET SAFETY RULE: {secret.WhyNeverInChat}");
            sb.AppendLine($"Direct the user to open `{vaultUrl}` ({secret.SecretLabel})—NEVER ask them to type or paste a password or API key into chat. Once they confirm they saved it, call `crm.playbook_step` with `playbookId=\"{manifest.Id}\"` to verify and advance.");
        }

        if (current.MissingDetails is { } missing)
        {
            sb.AppendLine("Ask the user ONLY for the missing fields below in one concise, plain-English message (show pre-filled inferred defaults so they can just say 'looks good' or adjust):");
            foreach (var inf in missing.Inferred)
                sb.AppendLine($"  - Inferred `{inf.Name}` ({inf.Label ?? inf.Name}): \"{inf.Value}\"");
            foreach (var f in missing.Fields)
                sb.AppendLine($"  - Ask `{f.Name}` ({f.Label}){(f.Required ? " [required]" : " [optional]")}: {f.HelpText ?? ""}");
            sb.AppendLine($"When the user answers, call `crm.playbook_apply` with `playbookId=\"{manifest.Id}\"`, `stepId=\"{current.StepId}\"`, and `answersJson`.");
        }

        if (current.Artifacts.Count > 0)
        {
            sb.AppendLine($"Present the {current.Artifacts.Count} ready-to-copy artifact(s) returned in `currentStep.artifacts` clearly to the user (or apply them directly in their codebase if you are running in Talavine Code).");
        }

        if (!string.IsNullOrWhiteSpace(current.VerificationToolName))
        {
            sb.AppendLine($"Verification tool: call `{current.VerificationToolName}` (or `crm.playbook_step`) after completing this step to confirm live readiness.");
        }

        if (current.GuidedCoach is { } coach)
        {
            if (coach.ExternalLinks.Count > 0)
            {
                sb.AppendLine("Helpful provider links you can share with the user:");
                foreach (var link in coach.ExternalLinks)
                    sb.AppendLine($"- {link.Label}: {link.Url}");
            }
            if (coach.NumberedInstructions.Count > 0)
            {
                sb.AppendLine("Step-by-step coach instructions:");
                for (var idx = 0; idx < coach.NumberedInstructions.Count; idx++)
                    sb.AppendLine($"  {idx + 1}. {coach.NumberedInstructions[idx]}");
            }
        }

        sb.AppendLine("External actions always start in Review mode; never ask Review vs Autonomous or ask for raw credentials in chat.");
        return sb.ToString().Trim();
    }

    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    internal static partial Regex KebabIdRegex();
}
