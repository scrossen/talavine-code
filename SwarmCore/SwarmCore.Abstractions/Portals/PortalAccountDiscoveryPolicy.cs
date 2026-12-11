using System.Globalization;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Networking;

namespace SwarmCore.Abstractions.Portals;

/// <summary>Non-secret vault entry metadata used to correlate accounts with stored logins.</summary>
public sealed record PortalVaultSignal(
    string SecretName,
    string? Site,
    string? UsernameHint,
    string? Label,
    bool HasTotp,
    DateTime UpdatedUtc);

/// <summary>Non-secret local inbox metadata signal used for deterministic account discovery.</summary>
public sealed record PortalInboxMessageSignal(
    Guid AccountId,
    Guid MessageId,
    string OwnerEmailAddress,
    string SenderDomain,
    string? SenderDisplayName,
    string Subject,
    string? Preview,
    DateTime ReceivedUtc,
    string? SenderAddress = null,
    bool IsReplyOrThreadContinuation = false,
    bool IsInRepliedThread = false,
    bool HasMailingListHeader = false,
    bool IsAutoSubmitted = false);

/// <summary>
/// Deterministic, zero-LLM classifier and deduplicator that builds and refreshes
/// <see cref="PortalAccountRecord"/> entries from local vault metadata and inbox signals.
/// </summary>
public interface IPortalAccountDiscoveryPolicy
{
    IReadOnlyList<PortalAccountRecord> DiscoverAndMerge(
        IReadOnlyList<PortalVaultSignal> vaultSignals,
        IReadOnlyList<PortalInboxMessageSignal> inboxSignals,
        IReadOnlyList<PortalAccountRecord> existingAccounts,
        DateTime utcNow);
}

public sealed partial class PortalAccountDiscoveryPolicy : IPortalAccountDiscoveryPolicy
{
    private const int MaxSourceMessageRefs = 10;

    private static readonly HashSet<string> PersonalWebmailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com", "msn.com",
        "yahoo.com", "ymail.com", "icloud.com", "me.com", "mac.com", "aol.com",
        "proton.me", "protonmail.com", "fastmail.com", "zoho.com",
    };

    private static readonly Regex WelcomeRegex = new(
        @"^(?:welcome to |thanks for (?:signing up|creating|joining)|your [\w\s.&-]{1,30} account\b)|\b(account created|activate your account|confirm your email|verify your email)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RenewalRegex = new(
        @"\b(auto[- ]?renew|subscription renew|upcoming renewal|will renew|renewing soon|plan renewal|expir(?:es|ing) soon)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BillingRegex = new(
        @"\b(auto[- ]?pay|billing statement|your (?:[\w\s.&-]{0,40})?\bbill\b|charge(?:d)? \$|payout|payment (?:received|processed|confirmation|failed|due|declined|scheduled)|subscription (?:receipt|invoice|payment|charge|billed|renew\w*|confirm\w*|cancel\w*|plan|trial)|(?:monthly|quarterly|annual|your (?:[\w\s.&-]{1,35}))?\s*(?:receipt|invoice)\b|(?:invoice|receipt)#?\s*\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StatementRegex = new(
        @"\b(statement (?:is )?ready|monthly statement|quarterly statement|annual summary|tax (?:form|document|summary)|1099|\bw-?9\b|account summary|payouts? (?:failed|paused|on the way|scheduled|initiated|sent)|dispute|chargeback|billing alert|merchant account)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SecurityRegex = new(
        @"\b(new (?:sign[- ]?in|login|device)|security alert|two[- ]?factor|2fa|verification code|one[- ]?time (?:code|passcode|password)|password (?:changed|reset)|reset your password|suspicious activity|bank account verification|micro[- ]?deposit verification|account verification|verify your (?:account|identity|business|email)|webhook (?:delivery|endpoint) (?:issue|issues|error|failure|failed)|api key|action required.{0,40}account|pending .{0,25}verification)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReplyPrefixRegex = new(
        @"^\s*(?:re|fwd|fw)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AutomatedSenderLocalRegex = new(
        @"(no[-_.]?reply|donotreply|do[-_.]?not[-_.]?reply|notifications?|alerts?|billing|invoices?|receipts?|payments?|accounts?|security|support|service|help|info|hello|team|updates?|mail|mailer|auto|system|admin|orders?|statements?|members?|online|care|portal|verify|auth|login|signin|confirm|welcome|subscriptions?|renewals?|ebill|autopay|customerservice|customercare|clientservices|utility|utilities|business|onboarding|rewards|loyalty|policy|claims|tax|payroll|finance|registrar|domains|hosting|cloud|dev|api|store|shop|reservations?|booking|crm|communications?|notice|dispatch|status|cards?|bank)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AutomatedSenderSubdomainRegex = new(
        @"^(?:mail|email|e|em|m|msg|notify|notifications|alerts|billing|account|accounts|auth|id|sso|login|security|support|service|orders|statement|statements|online|welcome|member|members|reply|noreply|tx|transactional|communications?|dashboard|portal)\.",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NoiseDigestRegex = new(
        @"(?:\b(job alerts?|daily digest|weekly digest|weekly roundup|morning briefing|newsletter|\bneighbors\b|new posts in|top stories|(?:tech\s+)?deals|unsubscribe)\b|,\s*(?:[\w\s.&-]{0,30}\b(?:weekly|daily|monthly|digest|briefing|dispatch|newsletter|edition|insider|roundup|review|bulletin))\b|\b(?:ai|tech|business|market|morning|evening|sunday|monday|friday)\s+(?:weekly|daily|briefing|dispatch|digest)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EditorialBillHeadlineRegex = new(
        @"\byour\s+(?:[\w\s.&-]{0,30})?\bbill\s+(?:could|might|may|can|will\s+still)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ThirdPartyReceiptSubjectRegex = new(
        @"^your\s+(?:(?<merchant>.+?)\s+(?:receipt|invoice|refund)|(?:receipt|invoice|refund)\s+from\s+(?<merchant>.+?))(?:\s+#|\s+\[#|\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PlusAddressedBillingRegex = new(
        @"^(?:receipt|receipts|invoice|invoices|billing|statement|statements)\+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public IReadOnlyList<PortalAccountRecord> DiscoverAndMerge(
        IReadOnlyList<PortalVaultSignal> vaultSignals,
        IReadOnlyList<PortalInboxMessageSignal> inboxSignals,
        IReadOnlyList<PortalAccountRecord> existingAccounts,
        DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(vaultSignals);
        ArgumentNullException.ThrowIfNull(inboxSignals);
        ArgumentNullException.ThrowIfNull(existingAccounts);

        var normalizedExisting = existingAccounts
            .GroupBy(e => GroupKey(e.CanonicalDomain, e.OwnerEmailAddress), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAtUtc).First(), StringComparer.OrdinalIgnoreCase);

        var vaultByDomain = new Dictionary<string, List<(PortalVaultSignal Signal, string Domain, string? LoginUrl)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var vault in vaultSignals)
        {
            if (string.IsNullOrWhiteSpace(vault.SecretName)) continue;
            var domain = ExtractCanonicalDomain(vault.Site);
            if (domain is null) continue;
            if (!vaultByDomain.TryGetValue(domain, out var list))
            {
                list = [];
                vaultByDomain[domain] = list;
            }
            list.Add((vault, domain, NormalizeHttpsUrl(vault.Site, domain)));
        }

        var ownerWorkDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scannedOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var msg in inboxSignals)
        {
            var owner = NormalizeEmail(msg.OwnerEmailAddress);
            if (!string.IsNullOrEmpty(owner))
                scannedOwners.Add(owner);
            var ownerDom = ExtractCanonicalDomain(owner);
            if (ownerDom is not null && !PersonalWebmailDomains.Contains(ownerDom))
                ownerWorkDomains.Add(ownerDom);
        }

        var inboxGroups = new Dictionary<string, List<(PortalInboxMessageSignal Signal, PortalSignalKind Kind, string Domain)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var msg in inboxSignals)
        {
            if (msg.IsInRepliedThread || msg.IsReplyOrThreadContinuation) continue;
            if (!string.IsNullOrWhiteSpace(msg.Subject) && ReplyPrefixRegex.IsMatch(msg.Subject)) continue;

            var domain = ExtractCanonicalDomain(msg.SenderDomain);
            if (domain is null) continue;
            if (PersonalWebmailDomains.Contains(domain) && !vaultByDomain.ContainsKey(domain)) continue;
            if (ownerWorkDomains.Contains(domain) && !vaultByDomain.ContainsKey(domain)) continue;
            if (IsThirdPartyProcessorReceipt(msg.SenderAddress, msg.SenderDisplayName, msg.Subject, domain)) continue;

            // Match portal signals strictly on the subject line (avoid casual keywords buried in email bodies/previews).
            var kind = ClassifySignal(msg.Subject, preview: null, msg.SenderDisplayName);
            if (kind is null) continue;

            if (msg.HasMailingListHeader && kind != PortalSignalKind.SecurityOrLoginNotice)
                continue;

            if (!msg.IsAutoSubmitted
                && kind != PortalSignalKind.SecurityOrLoginNotice
                && !domain.EndsWith(".gov", StringComparison.OrdinalIgnoreCase)
                && LooksLikeHumanSender(msg.SenderAddress, msg.SenderDomain))
            {
                continue;
            }

            var owner = NormalizeEmail(msg.OwnerEmailAddress);
            var key = GroupKey(domain, owner);
            if (!inboxGroups.TryGetValue(key, out var list))
            {
                list = [];
                inboxGroups[key] = list;
            }
            list.Add((msg, kind.Value, domain));
        }

        var results = new List<PortalAccountRecord>();
        var handledKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, items) in inboxGroups)
        {
            handledKeys.Add(key);
            var domain = items[0].Domain;
            var owner = NormalizeEmail(items[0].Signal.OwnerEmailAddress);
            normalizedExisting.TryGetValue(key, out var existing);

            if (existing is not null && (existing.DeletedAtUtc is not null || existing.Status == PortalAccountStatus.Archived))
            {
                results.Add(existing);
                continue;
            }

            var matchedVault = MatchVaultForGroup(domain, owner, vaultByDomain);
            var merged = BuildOrMergeFromInbox(domain, owner, items, matchedVault, existing, utcNow);
            results.Add(merged);
        }

        // Also create/refresh entries for vault signals that had no matching inbox emails yet.
        foreach (var (domain, entries) in vaultByDomain)
        {
            foreach (var (vault, _, loginUrl) in entries)
            {
                var owner = LooksLikeEmail(vault.UsernameHint) ? NormalizeEmail(vault.UsernameHint!) : "";
                var key = GroupKey(domain, owner);
                // If an inbox group already exists for this domain+owner, or if owner is empty and an inbox group for this domain already linked this vault secret, skip.
                if (handledKeys.Contains(key)) continue;
                if (string.IsNullOrEmpty(owner) && results.Any(r =>
                        string.Equals(r.CanonicalDomain, domain, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(r.VaultSecretName, vault.SecretName, StringComparison.OrdinalIgnoreCase)))
                    continue;

                handledKeys.Add(key);
                normalizedExisting.TryGetValue(key, out var existing);
                if (existing is not null && (existing.DeletedAtUtc is not null || existing.Status == PortalAccountStatus.Archived))
                {
                    results.Add(existing);
                    continue;
                }

                results.Add(BuildOrMergeFromVaultOnly(domain, owner, vault, loginUrl, existing, utcNow));
            }
        }

        // Preserve any existing records not seen in this scan, while quietly archiving unedited
        // InboxAuto false positives from scanned mailboxes that no longer pass portal discovery rules.
        foreach (var existing in existingAccounts)
        {
            var key = GroupKey(existing.CanonicalDomain, existing.OwnerEmailAddress);
            if (handledKeys.Contains(key))
                continue;

            var ownerScanned = scannedOwners.Contains(NormalizeEmail(existing.OwnerEmailAddress));
            if (existing.DeletedAtUtc is null
                && existing.Status == PortalAccountStatus.Active
                && existing.DiscoverySource == PortalDiscoverySource.InboxAuto
                && existing.UserEditedFields == PortalAccountUserEditedFields.None
                && string.IsNullOrWhiteSpace(existing.VaultSecretName)
                && existing.MatterId is null
                && (ownerScanned || ShouldAutoArchiveStaleNoiseRecord(existing)))
            {
                results.Add(existing with { Status = PortalAccountStatus.Archived, UpdatedAtUtc = utcNow });
                continue;
            }

            results.Add(existing);
        }

        return results;
    }

    public static string? ExtractCanonicalDomain(string? domainOrUrl)
    {
        if (string.IsNullOrWhiteSpace(domainOrUrl)) return null;
        var raw = domainOrUrl.Trim();
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.IdnHost))
            raw = uri.IdnHost;
        else
        {
            var at = raw.LastIndexOf('@');
            if (at >= 0 && at < raw.Length - 1) raw = raw[(at + 1)..];
            var slash = raw.IndexOf('/');
            if (slash >= 0) raw = raw[..slash];
        }
        return PublicSuffixList.RegistrableDomainOf(raw);
    }

    public static PortalSignalKind? ClassifySignal(string? subject, string? preview)
        => ClassifySignal(subject, preview, senderDisplayName: null);

    public static PortalSignalKind? ClassifySignal(string? subject, string? preview, string? senderDisplayName)
    {
        // Only evaluate subject when classifying portal discovery signals (preview body snippets trigger casual human mentions);
        // fall back to preview only when callers explicitly pass a preview-only unit test input without subject.
        var text = !string.IsNullOrWhiteSpace(subject) ? subject.Trim() : (preview?.Trim() ?? "");
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (ReplyPrefixRegex.IsMatch(text)) return null;

        var strongSecurity = SecurityRegex.IsMatch(text);
        if (!strongSecurity && NoiseDigestRegex.IsMatch($"{senderDisplayName} {subject}"))
            return null;

        if (RenewalRegex.IsMatch(text)) return PortalSignalKind.RenewalNotice;
        if (StatementRegex.IsMatch(text)) return PortalSignalKind.AccountStatement;
        if (BillingRegex.IsMatch(text) && !EditorialBillHeadlineRegex.IsMatch(text)) return PortalSignalKind.BillingReceipt;
        if (strongSecurity) return PortalSignalKind.SecurityOrLoginNotice;
        if (WelcomeRegex.IsMatch(text)) return PortalSignalKind.Welcome;
        return null;
    }

    internal static bool LooksLikeHumanSender(string? senderAddress, string? senderDomainOrHost)
    {
        if (string.IsNullOrWhiteSpace(senderAddress))
            return false;
        var at = senderAddress.Trim().IndexOf('@');
        if (at <= 0)
            return false;

        var localPart = senderAddress.Trim()[..at];
        var host = senderAddress.Trim()[(at + 1)..].TrimEnd('>', ' ');
        if (string.IsNullOrWhiteSpace(host))
            host = senderDomainOrHost?.Trim() ?? "";

        if (AutomatedSenderLocalRegex.IsMatch(localPart))
            return false;
        if (!string.IsNullOrWhiteSpace(host) && AutomatedSenderSubdomainRegex.IsMatch(host))
            return false;

        return true;
    }

    internal static bool IsThirdPartyProcessorReceipt(
        string? senderAddress,
        string? senderDisplayName,
        string? subject,
        string canonicalDomain)
    {
        var domainRoot = canonicalDomain.Split('.')[0];
        if (!string.IsNullOrWhiteSpace(senderAddress))
        {
            var at = senderAddress.Trim().IndexOf('@');
            if (at > 0)
            {
                var localPart = senderAddress.Trim()[..at];
                if (PlusAddressedBillingRegex.IsMatch(localPart))
                {
                    // Even on plus-addressed billing senders, keep receipts explicitly from the processor itself.
                    var senderMatchesDomain = !string.IsNullOrWhiteSpace(senderDisplayName)
                        && senderDisplayName.Contains(domainRoot, StringComparison.OrdinalIgnoreCase);
                    if (!senderMatchesDomain)
                        return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(subject))
        {
            var match = ThirdPartyReceiptSubjectRegex.Match(subject.Trim());
            if (match.Success)
            {
                var merchant = match.Groups["merchant"].Value.Trim();
                if (!string.IsNullOrWhiteSpace(merchant)
                    && !merchant.Contains(domainRoot, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(senderDisplayName)
                        || !senderDisplayName.Contains(domainRoot, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ShouldAutoArchiveStaleNoiseRecord(PortalAccountRecord existing)
    {
        if (NoiseDigestRegex.IsMatch(existing.DisplayName ?? ""))
            return true;
        if (!string.IsNullOrWhiteSpace(existing.DisplayName)
            && Regex.IsMatch(existing.DisplayName, @"\bfrom\b.+\b(daily|weekly)\b", RegexOptions.IgnoreCase))
            return true;
        if (existing.SourceMessageRefs.Count == 0)
            return false;

        return existing.SourceMessageRefs.All(r =>
            IsThirdPartyProcessorReceipt(null, existing.DisplayName, r.Subject, existing.CanonicalDomain)
            || NoiseDigestRegex.IsMatch($"{existing.DisplayName} {r.Subject}"));
    }

    private static PortalAccountRecord BuildOrMergeFromInbox(
        string domain,
        string owner,
        List<(PortalInboxMessageSignal Signal, PortalSignalKind Kind, string Domain)> items,
        (PortalVaultSignal Signal, string Domain, string? LoginUrl)? matchedVault,
        PortalAccountRecord? existing,
        DateTime utcNow)
    {
        var ordered = items.OrderByDescending(i => i.Signal.ReceivedUtc).ToList();
        var latest = ordered[0];
        var refs = MergeMessageRefs(
            [],
            ordered.Select(i => new PortalSourceMessageRef(
                i.Signal.AccountId,
                i.Signal.MessageId,
                SanitizeSubjectForRef(i.Signal.Subject, i.Kind),
                EnsureUtc(i.Signal.ReceivedUtc),
                i.Kind)));

        var lastBilling = ordered
            .Where(i => i.Kind is PortalSignalKind.BillingReceipt or PortalSignalKind.RenewalNotice or PortalSignalKind.AccountStatement)
            .Select(i => (DateTime?)EnsureUtc(i.Signal.ReceivedUtc))
            .FirstOrDefault();
        if (existing?.LastBillingNoticeUtc is { } prevBill && (lastBilling is null || prevBill > lastBilling))
            lastBilling = prevBill;

        var lastActivity = EnsureUtc(latest.Signal.ReceivedUtc);
        if (existing?.LastActivityUtc is { } prevAct && prevAct > lastActivity)
            lastActivity = prevAct;

        var cadence = InferBillingCadence(ordered) ?? existing?.BillingCadenceHint;
        var inferredCategory = InferCategory(domain, ordered.Select(i => i.Signal.Subject + " " + i.Signal.SenderDisplayName));
        var inferredName = InferDisplayName(domain, ordered.Select(i => i.Signal.SenderDisplayName), matchedVault?.Signal.Label);
        var catalogUrl = ResolveCatalogStartUrl(domain);
        var inferredUrl = matchedVault?.LoginUrl ?? catalogUrl ?? $"https://{domain}/";
        var inferredScope = InferScope(inferredCategory, owner);
        var (inferredVaultName, inferredAuthMode) = InferAuth(matchedVault?.Signal, ordered);

        if (existing is null)
        {
            return new PortalAccountRecord
            {
                Id = Guid.NewGuid(),
                DisplayName = inferredName,
                CanonicalDomain = domain,
                LoginUrl = inferredUrl,
                Category = inferredCategory,
                Scope = inferredScope,
                OwnerEmailAddress = owner,
                VaultSecretName = inferredVaultName,
                AuthMode = inferredAuthMode,
                DiscoverySource = PortalDiscoverySource.InboxAuto,
                SourceMessageRefs = refs,
                BillingCadenceHint = cadence,
                LastBillingNoticeUtc = lastBilling,
                LastActivityUtc = lastActivity,
                Status = PortalAccountStatus.Active,
                UserEditedFields = PortalAccountUserEditedFields.None,
                Version = 0,
                CreatedAtUtc = utcNow,
                UpdatedAtUtc = utcNow,
            };
        }

        var edited = existing.UserEditedFields;
        var nextDisplayName = edited.HasFlag(PortalAccountUserEditedFields.DisplayName)
            ? existing.DisplayName
            : inferredName;
        var nextLoginUrl = edited.HasFlag(PortalAccountUserEditedFields.LoginUrl)
            ? existing.LoginUrl
            : IsRootPlaceholderUrl(existing.LoginUrl, domain) ? inferredUrl : existing.LoginUrl;
        var nextVault = edited.HasFlag(PortalAccountUserEditedFields.VaultSecretName)
            ? existing.VaultSecretName
            : existing.VaultSecretName ?? inferredVaultName;
        var nextAuth = edited.HasFlag(PortalAccountUserEditedFields.AuthMode)
            ? existing.AuthMode
            : existing.AuthMode == PortalAuthMode.PersistentSession && inferredAuthMode != PortalAuthMode.PersistentSession
                ? inferredAuthMode
                : existing.AuthMode;

        return existing with
        {
            DisplayName = nextDisplayName,
            LoginUrl = nextLoginUrl,
            Category = edited.HasFlag(PortalAccountUserEditedFields.Category) ? existing.Category : (inferredCategory != PortalAccountCategory.Other ? inferredCategory : existing.Category),
            Scope = edited.HasFlag(PortalAccountUserEditedFields.Scope) ? existing.Scope : inferredScope,
            VaultSecretName = nextVault,
            AuthMode = nextAuth,
            SourceMessageRefs = refs,
            BillingCadenceHint = cadence,
            LastBillingNoticeUtc = lastBilling,
            LastActivityUtc = lastActivity,
            UpdatedAtUtc = utcNow,
        };
    }

    private static PortalAccountRecord BuildOrMergeFromVaultOnly(
        string domain,
        string owner,
        PortalVaultSignal vault,
        string? loginUrl,
        PortalAccountRecord? existing,
        DateTime utcNow)
    {
        var inferredCategory = InferCategory(domain, [vault.Label ?? ""]);
        var inferredName = InferDisplayName(domain, [], vault.Label);
        var inferredUrl = loginUrl ?? $"https://{domain}/";
        var inferredAuth = vault.HasTotp ? PortalAuthMode.VaultPasswordPlusTotp : PortalAuthMode.VaultPassword;
        var lastActivity = EnsureUtc(vault.UpdatedUtc);

        if (existing is null)
        {
            return new PortalAccountRecord
            {
                Id = Guid.NewGuid(),
                DisplayName = inferredName,
                CanonicalDomain = domain,
                LoginUrl = inferredUrl,
                Category = inferredCategory,
                Scope = InferScope(inferredCategory, owner),
                OwnerEmailAddress = owner,
                VaultSecretName = vault.SecretName,
                AuthMode = inferredAuth,
                DiscoverySource = PortalDiscoverySource.VaultImport,
                SourceMessageRefs = [],
                LastActivityUtc = lastActivity,
                Status = PortalAccountStatus.Active,
                UserEditedFields = PortalAccountUserEditedFields.None,
                Version = 0,
                CreatedAtUtc = utcNow,
                UpdatedAtUtc = utcNow,
            };
        }

        var edited = existing.UserEditedFields;
        var nextActivity = existing.LastActivityUtc is { } prev && prev > lastActivity ? prev : lastActivity;
        return existing with
        {
            DisplayName = edited.HasFlag(PortalAccountUserEditedFields.DisplayName) ? existing.DisplayName : existing.DisplayName is { Length: > 0 } ? existing.DisplayName : inferredName,
            LoginUrl = edited.HasFlag(PortalAccountUserEditedFields.LoginUrl) ? existing.LoginUrl : existing.LoginUrl is { Length: > 0 } ? existing.LoginUrl : inferredUrl,
            Category = edited.HasFlag(PortalAccountUserEditedFields.Category) ? existing.Category : existing.Category == PortalAccountCategory.Other ? inferredCategory : existing.Category,
            VaultSecretName = edited.HasFlag(PortalAccountUserEditedFields.VaultSecretName) ? existing.VaultSecretName : existing.VaultSecretName ?? vault.SecretName,
            AuthMode = edited.HasFlag(PortalAccountUserEditedFields.AuthMode) ? existing.AuthMode : existing.AuthMode == PortalAuthMode.PersistentSession ? inferredAuth : existing.AuthMode,
            LastActivityUtc = nextActivity,
            UpdatedAtUtc = utcNow,
        };
    }

    private static (PortalVaultSignal Signal, string Domain, string? LoginUrl)? MatchVaultForGroup(
        string domain,
        string owner,
        Dictionary<string, List<(PortalVaultSignal Signal, string Domain, string? LoginUrl)>> vaultByDomain)
    {
        if (!vaultByDomain.TryGetValue(domain, out var candidates) || candidates.Count == 0)
            return null;

        if (!string.IsNullOrEmpty(owner))
        {
            var exactOwner = candidates
                .Where(c => LooksLikeEmail(c.Signal.UsernameHint) && string.Equals(NormalizeEmail(c.Signal.UsernameHint!), owner, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.Signal.UpdatedUtc)
                .FirstOrDefault();
            if (exactOwner.Signal is not null) return exactOwner;
        }

        // Only auto-link a non-email-matched vault entry if there is a single login for this domain.
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static IReadOnlyList<PortalSourceMessageRef> MergeMessageRefs(
        IReadOnlyList<PortalSourceMessageRef> existing,
        IEnumerable<PortalSourceMessageRef> incoming)
    {
        return existing
            .Concat(incoming)
            .GroupBy(r => (r.AccountId, r.MessageId))
            .Select(g => g.OrderByDescending(x => x.ReceivedUtc).First())
            .OrderByDescending(r => r.ReceivedUtc)
            .Take(MaxSourceMessageRefs)
            .ToArray();
    }

    private static (string? VaultSecretName, PortalAuthMode AuthMode) InferAuth(
        PortalVaultSignal? vault,
        List<(PortalInboxMessageSignal Signal, PortalSignalKind Kind, string Domain)> ordered)
    {
        if (vault is not null)
        {
            if (vault.HasTotp) return (vault.SecretName, PortalAuthMode.VaultPasswordPlusTotp);
            if (ordered.Any(i => i.Kind == PortalSignalKind.SecurityOrLoginNotice &&
                ((i.Signal.Subject + " " + i.Signal.Preview).Contains("code", StringComparison.OrdinalIgnoreCase))))
                return (vault.SecretName, PortalAuthMode.VaultPasswordPlusEmailOtp);
            return (vault.SecretName, PortalAuthMode.VaultPassword);
        }

        if (ordered.Any(i => i.Kind == PortalSignalKind.SecurityOrLoginNotice &&
            ((i.Signal.Subject + " " + i.Signal.Preview).Contains("code", StringComparison.OrdinalIgnoreCase))))
            return (null, PortalAuthMode.VaultPasswordPlusEmailOtp);

        return (null, PortalAuthMode.PersistentSession);
    }

    private static string? InferBillingCadence(
        List<(PortalInboxMessageSignal Signal, PortalSignalKind Kind, string Domain)> ordered)
    {
        var billingItems = ordered
            .Where(i => i.Kind is PortalSignalKind.BillingReceipt or PortalSignalKind.RenewalNotice or PortalSignalKind.AccountStatement)
            .OrderByDescending(i => i.Signal.ReceivedUtc)
            .ToList();
        if (billingItems.Count == 0) return null;

        var combined = string.Join(' ', billingItems.Select(i => i.Signal.Subject + " " + i.Signal.Preview));
        if (Regex.IsMatch(combined, @"\b(annual|yearly|per year|/yr)\b", RegexOptions.IgnoreCase)) return "Annual";
        if (Regex.IsMatch(combined, @"\b(monthly|per month|/mo)\b", RegexOptions.IgnoreCase)) return "Monthly";
        if (Regex.IsMatch(combined, @"\b(weekly|per week|/wk)\b", RegexOptions.IgnoreCase)) return "Weekly";

        if (billingItems.Count >= 2)
        {
            var spanDays = (billingItems[0].Signal.ReceivedUtc - billingItems[1].Signal.ReceivedUtc).TotalDays;
            if (spanDays is >= 25 and <= 35) return "Monthly";
            if (spanDays is >= 340 and <= 390) return "Annual";
            if (spanDays is >= 5 and <= 9) return "Weekly";
        }
        return null;
    }

    private static PortalAccountCategory InferCategory(string domain, IEnumerable<string?> hints)
    {
        var text = (domain + " " + string.Join(' ', hints.Where(h => !string.IsNullOrWhiteSpace(h)))).ToLowerInvariant();
        if (domain.EndsWith(".gov", StringComparison.OrdinalIgnoreCase) || text.Contains("irs") || text.Contains("tax") || text.Contains("dmv"))
            return PortalAccountCategory.Government;
        if (Regex.IsMatch(text, @"\b(ads|adwords|analytics|campaign|meta business|campaign manager|marketing)\b"))
            return PortalAccountCategory.AdsMarketing;
        // Check explicit payment/billing platforms before generic bank/card terms so notices like
        // "bank account verification" or "Stripe card" stay under Billing.
        if (Regex.IsMatch(text, @"\b(stripe|paddle|quickbooks|xero|gusto|bill\.com|paypal|squareup)\b"))
            return PortalAccountCategory.Billing;
        if (Regex.IsMatch(text, @"\b(bank|credit|checking|savings|card|brokerage|treasury|chase|wells fargo|amex|citi|fidelity|schwab|mercury)\b"))
            return PortalAccountCategory.Banking;
        if (Regex.IsMatch(text, @"\b(invoice|billing|payout|bill|statement)\b"))
            return PortalAccountCategory.Billing;
        if (Regex.IsMatch(text, @"\b(aws|azure|cloudflare|vercel|netlify|heroku|digitalocean|linode|godaddy|namecheap|registrar|dns|hosting)\b"))
            return PortalAccountCategory.Hosting;
        if (Regex.IsMatch(text, @"\b(portal|client|patient|tenant|resident)\b"))
            return PortalAccountCategory.ClientPortal;
        if (Regex.IsMatch(text, @"\b(slack|notion|figma|github|linear|jira|zoom|dropbox|microsoft|google|adobe|hubspot|salesforce)\b"))
            return PortalAccountCategory.Saas;
        return PortalAccountCategory.Other;
    }

    private static PortalAccountScope InferScope(PortalAccountCategory category, string owner)
    {
        if (category is PortalAccountCategory.AdsMarketing or PortalAccountCategory.Hosting or PortalAccountCategory.ClientPortal or PortalAccountCategory.Billing)
            return PortalAccountScope.Work;
        if (!string.IsNullOrEmpty(owner))
        {
            var ownerDomain = ExtractCanonicalDomain(owner);
            if (ownerDomain is not null && !PersonalWebmailDomains.Contains(ownerDomain))
                return PortalAccountScope.Work;
        }
        return PortalAccountScope.Personal;
    }

    private static string InferDisplayName(string domain, IEnumerable<string?> senderNames, string? vaultLabel)
    {
        if (!string.IsNullOrWhiteSpace(vaultLabel)) return vaultLabel.Trim();
        var domainRoot = domain.Split('.')[0];
        var cleaned = senderNames
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim().Trim('"'))
            .Where(s => !s.Contains('@')
                && s.Length >= 2
                && s.Length <= 60
                && !s.Contains(" from ", StringComparison.OrdinalIgnoreCase)
                && !s.Contains(" is now ", StringComparison.OrdinalIgnoreCase)
                && !NoiseDigestRegex.IsMatch(s))
            .ToList();

        var domainMatched = cleaned.FirstOrDefault(s =>
        {
            var compact = new string(s.Where(char.IsLetterOrDigit).ToArray());
            return s.Contains(domainRoot, StringComparison.OrdinalIgnoreCase)
                || (compact.Length >= 3 && domainRoot.Contains(compact, StringComparison.OrdinalIgnoreCase));
        });
        if (!string.IsNullOrWhiteSpace(domainMatched))
            return domainMatched;

        if (cleaned.Count > 0)
        {
            return cleaned
                .GroupBy(s => s, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .First()
                .First();
        }
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(domainRoot);
    }

    private static string? ResolveCatalogStartUrl(string canonicalDomain)
    {
        foreach (var profile in SwarmCore.Abstractions.Computer.SiteLoginCatalog.All)
        {
            var profileDomain = ExtractCanonicalDomain(profile.AllowedOrigin);
            if (string.Equals(profileDomain, canonicalDomain, StringComparison.OrdinalIgnoreCase))
                return profile.StartUrl;
        }
        return null;
    }

    private static bool IsRootPlaceholderUrl(string? url, string canonicalDomain)
    {
        if (string.IsNullOrWhiteSpace(url)) return true;
        return string.Equals(url.Trim(), $"https://{canonicalDomain}/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(url.Trim(), $"https://{canonicalDomain}", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeHttpsUrl(string? raw, string fallbackDomain)
    {
        if (!string.IsNullOrWhiteSpace(raw) && Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo))
            return uri.AbsoluteUri;
        return $"https://{fallbackDomain}/";
    }

    private static string GroupKey(string domain, string owner)
        => $"{domain.Trim().ToLowerInvariant()}|{NormalizeEmail(owner)}";

    private static string NormalizeEmail(string? email)
        => string.IsNullOrWhiteSpace(email) ? "" : email.Trim().ToLowerInvariant();

    private static bool LooksLikeEmail(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Contains('@') && !value.Contains(' ');

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    private static string SanitizeSubjectForRef(string? subject, PortalSignalKind kind)
    {
        if (string.IsNullOrWhiteSpace(subject)) return "";
        var sanitized = subject.Trim();
        if (kind == PortalSignalKind.SecurityOrLoginNotice
            || Regex.IsMatch(sanitized, @"\b(code|otp|passcode|pin|2fa|verification)\b", RegexOptions.IgnoreCase))
        {
            sanitized = Regex.Replace(sanitized, @"\b\d{4,8}\b", "[code]");
        }
        return sanitized.Length <= 180 ? sanitized : sanitized[..180];
    }
}
