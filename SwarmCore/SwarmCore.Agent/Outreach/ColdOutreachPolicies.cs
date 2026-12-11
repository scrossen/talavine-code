using System.Globalization;
using System.Net.Mail;
using System.Text.RegularExpressions;
using SwarmCore.Agent.Prospecting;

namespace SwarmCore.Agent.Outreach;

public enum OutreachMailProviderKind
{
    GoogleWorkspace,
    Microsoft365,
    CustomTls
}

public enum OutreachWarmupMode
{
    BuiltInPeerPool,
    ExternalSequencer
}

public enum OutreachCampaignMode
{
    Paused,
    Review,
    Autonomous
}

public enum OutreachLeadGateDisposition
{
    Ready,
    QuarantinedCatchAll,
    QuarantinedRoleAccount,
    QuarantinedUnverified,
    RejectedInvalid,
    SkippedSuppressed,
    SkippedExistingCustomer
}

public enum OutreachReplyDisposition
{
    HardBounce,
    OptOut,
    AutoReplyOutOfOffice,
    InterestedOrQuestion
}

public sealed record SecondaryDomainValidation(
    bool IsAllowed,
    string NormalizedDomain,
    string?NormalizedPrimaryDomain,
    string? ErrorMessage);

public sealed record RecommendedDnsRecord(
    string RecordType,
    string HostName,
    string Value,
    string Purpose,
    bool HasCopyableValue = true);

public sealed record OutreachDomainDnsObservation(
    string SecondaryDomain,
    string PrimaryDomain,
    IReadOnlyList<string> MxHosts,
    IReadOnlyList<string> RootTxtRecords,
    IReadOnlyList<string> DmarcTxtRecords,
    string? MatchedDkimSelector,
    string? MatchedDkimRecord,
    string? TrackingHost,
    string? TrackingCnameTarget,
    int? RedirectStatusCode,
    string? RedirectLocation);

public sealed record OutreachDomainReadinessReport(
    string SecondaryDomain,
    string PrimaryDomain,
    bool MxConfigured,
    string DetectedMailProvider,
    bool SpfValid,
    string SpfSummary,
    bool DkimValid,
    string DkimSummary,
    bool DmarcValid,
    string DmarcPolicy,
    string DmarcSummary,
    bool RedirectValid,
    string RedirectSummary,
    bool TrackingDomainValid,
    string TrackingDomainSummary,
    bool ReadyForWarmup,
    bool ReadyForColdSend,
    IReadOnlyList<string> Issues,
    IReadOnlyList<RecommendedDnsRecord> RecommendedRecords);

public sealed record OutreachWarmupAllowance(
    int WarmupDayNumber,
    int RequiredWarmupDays,
    bool IsWarmupComplete,
    int ConfiguredDailyCap,
    int EffectiveColdSendLimitToday,
    int RecommendedWarmupEmailsToday,
    string StageSummary);

public sealed record OutreachInfrastructureEstimate(
    int SecondaryDomains,
    int TotalInboxes,
    int PerInboxDailyCap,
    int SafeDailyColdEmails,
    int SafeMonthlyColdEmails,
    decimal EstimatedDomainsMonthlyUsd,
    decimal EstimatedMailboxesMonthlyUsd,
    decimal EstimatedSequencerMonthlyUsd,
    decimal EstimatedVerificationPerThousandUsd,
    decimal TotalFixedMonthlyUsd,
    string Summary);

public sealed record ColdCopyLintReport(
    bool IsPlainTextClean,
    bool WithinRecommendedWordLimit,
    bool CanSaveAndSend,
    int WordCount,
    int RecommendedMaxWords,
    int HardMaxWords,
    bool EndsWithQuestion,
    IReadOnlyList<string> MergeTokensUsed,
    IReadOnlyList<string> BlockingErrors,
    IReadOnlyList<string> CoachingWarnings);

public sealed record OutreachSenderCandidate(
    Guid InboxId,
    string EmailAddress,
    string Domain,
    bool IsEnabled,
    bool IsAuthenticated,
    bool DomainReadyForColdSend,
    bool IsCircuitBroken,
    int SentToday,
    int EffectiveDailyColdLimit,
    DateTimeOffset? LastSentAtUtc);

/// <summary>
/// Shared, deterministic policies for multi-domain cold email infrastructure:
/// 1. Primary-domain shield &amp; lookalike secondary domain generator
/// 2. SPF / DKIM / DMARC / MX / 301-redirect readiness evaluator
/// 3. 14–21 day inbox warmup gate, daily volume ramp, and cost calculator
/// 4. Email list hygiene gate &amp; &lt;2% bounce circuit breaker
/// 5. Plain-text &lt;75-word copy linter &amp; merge renderer
/// 6. Deterministic least-used inbox rotator with sticky follow-up sender
/// </summary>
public static partial class ColdOutreachPolicies
{
    public const int DefaultDailyCapPerInbox = 25;
    public const int HardMaxDailyCapPerInbox = 30;
    public const int DefaultRequiredWarmupDays = 14;
    public const int FullRampWarmupDays = 21;
    public const int RecommendedWordLimit = 74;
    public const int HardWordLimit = 74;
    public const double DefaultMaxBounceRate = 0.02; // Strict <2% bounce guard

    private static readonly HashSet<string> DisposableDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "mailinator.com", "guerrillamail.com", "tempmail.com", "10minutemail.com",
        "yopmail.com", "trashmail.com", "sharklasers.com", "getnada.com",
        "temp-mail.org", "dispostable.com", "maildrop.cc", "fakeinbox.com"
    };

    private static readonly HashSet<string> ConsumerFreemailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com",
        "yahoo.com", "icloud.com", "me.com", "aol.com", "proton.me", "protonmail.com"
    };

    private static readonly HashSet<string> RoleLocalParts = new(StringComparer.OrdinalIgnoreCase)
    {
        "info", "admin", "administrator", "support", "help", "sales", "contact",
        "hello", "team", "office", "billing", "accounts", "privacy", "security",
        "abuse", "postmaster", "webmaster", "noreply", "no-reply", "donotreply",
        "marketing", "press", "careers", "jobs", "hr", "legal"
    };

    public static (string ImapHost, int ImapPort, string SmtpHost, int SmtpPort) GetProviderServerPreset(OutreachMailProviderKind kind) =>
        kind switch
        {
            OutreachMailProviderKind.GoogleWorkspace => ("imap.gmail.com", 993, "smtp.gmail.com", 587),
            OutreachMailProviderKind.Microsoft365 => ("outlook.office365.com", 993, "smtp.office365.com", 587),
            _ => ("", 993, "", 587)
        };

    public static IReadOnlyList<string> SuggestLookalikeDomains(string primaryDomain)
    {
        var normalized = TryNormalizeDomain(primaryDomain);
        if (string.IsNullOrEmpty(normalized))
            return [];

        var firstDot = normalized.IndexOf('.');
        if (firstDot <= 0)
            return [];

        var rawLabel = normalized[..firstDot];
        var cleanBrand = new string(rawLabel.Where(c => char.IsAsciiLetterOrDigit(c)).ToArray()).ToLowerInvariant();
        if (string.IsNullOrEmpty(cleanBrand) || cleanBrand.Length > 45)
            return [];

        return
        [
            $"get{cleanBrand}.com",
            $"try{cleanBrand}.com",
            $"{cleanBrand}app.com",
            $"{cleanBrand}hq.com",
            $"meet{cleanBrand}.com"
        ];
    }

    /// <summary>
    /// Enforces the Primary-Domain Shield: cold outreach must NEVER send from the business's primary domain
    /// or any subdomain of the primary domain, nor from shared consumer freemail domains.
    /// </summary>
    public static SecondaryDomainValidation ValidateSecondaryDomain(string? candidateDomain, string? primaryDomain)
    {
        var normalizedCandidate = TryNormalizeDomain(candidateDomain);
        if (string.IsNullOrEmpty(normalizedCandidate))
        {
            return new(false, string.Empty, TryNormalizeDomain(primaryDomain),
                "Enter a valid secondary domain such as getyourcompany.com.");
        }

        if (ConsumerFreemailDomains.Contains(normalizedCandidate))
        {
            return new(false, normalizedCandidate, TryNormalizeDomain(primaryDomain),
                "Use a dedicated secondary domain you own rather than a shared consumer email domain.");
        }

        var normalizedPrimary = TryNormalizeDomain(primaryDomain);
        if (string.IsNullOrEmpty(normalizedPrimary))
        {
            return new(false, normalizedCandidate, null,
                "Save your primary business domain first so cold outreach can protect it from ever being used as a cold sender.");
        }

        if (string.Equals(normalizedCandidate, normalizedPrimary, StringComparison.OrdinalIgnoreCase))
        {
            return new(false, normalizedCandidate, normalizedPrimary,
                $"Never send cold outreach from your primary domain ({normalizedPrimary}). Use a separate lookalike domain such as get{normalizedPrimary.Split('.')[0]}.com so your normal business email stays protected.");
        }

        if (normalizedCandidate.EndsWith("." + normalizedPrimary, StringComparison.OrdinalIgnoreCase))
        {
            return new(false, normalizedCandidate, normalizedPrimary,
                $"Subdomains of {normalizedPrimary} share root-domain reputation with your primary domain. Register a separate lookalike domain instead.");
        }

        return new(true, normalizedCandidate, normalizedPrimary, null);
    }

    public static SecondaryDomainValidation ValidateSenderMailboxAgainstPrimary(string? senderEmail, string? primaryDomain)
    {
        if (string.IsNullOrWhiteSpace(senderEmail) || !MailAddress.TryCreate(senderEmail.Trim(), out var parsed)
            || !string.Equals(parsed.Address, senderEmail.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new(false, string.Empty, TryNormalizeDomain(primaryDomain), "Enter a valid mailbox email address.");
        }

        var host = parsed.Host.ToLowerInvariant();
        return ValidateSecondaryDomain(host, primaryDomain);
    }

    public static IReadOnlyList<RecommendedDnsRecord> BuildRecommendedDnsRecords(
        string secondaryDomain,
        string primaryDomain,
        OutreachMailProviderKind providerKind,
        string? dmarcReportEmail = null)
    {
        var sec = TryNormalizeDomain(secondaryDomain) ?? "getyourbrand.com";
        var pri = TryNormalizeDomain(primaryDomain) ?? "yourbrand.com";
        var rua = !string.IsNullOrWhiteSpace(dmarcReportEmail) && MailAddress.TryCreate(dmarcReportEmail.Trim(), out var parsedRua)
            ? parsedRua.Address
            : $"dmarc@{sec}";

        var spfValue = providerKind switch
        {
            OutreachMailProviderKind.GoogleWorkspace => "v=spf1 include:_spf.google.com ~all",
            OutreachMailProviderKind.Microsoft365 => "v=spf1 include:spf.protection.outlook.com -all",
            _ => "Get the SPF value from your mail host’s domain setup."
        };

        var dkimHost = providerKind switch
        {
            OutreachMailProviderKind.GoogleWorkspace => "google._domainkey",
            OutreachMailProviderKind.Microsoft365 => "selector1._domainkey",
            _ => "default._domainkey"
        };

        var dkimNote = providerKind switch
        {
            OutreachMailProviderKind.GoogleWorkspace => "Generate your 2048-bit DKIM TXT value in Google Workspace Admin -> Apps -> Gmail -> Authenticate email.",
            OutreachMailProviderKind.Microsoft365 => "Publish the selector1 and selector2 CNAME records shown in Microsoft 365 Defender -> Email authentication -> DKIM.",
            _ => "Publish your mail provider's RSA DKIM public key TXT/CNAME record."
        };

        return
        [
            new("MX", "@", "Use the destination and priority shown in your mail host’s setup for this domain.", "Routes incoming mail to your mailbox.", false),
            new("TXT", "@", spfValue, "Identifies your allowed mail servers. Update an existing SPF record instead of adding a second one.", providerKind != OutreachMailProviderKind.CustomTls),
            new(providerKind == OutreachMailProviderKind.Microsoft365 ? "CNAME" : "TXT", dkimHost, dkimNote, "Use the exact name and public value generated by your mail host.", false),
            new("TXT", "_dmarc", $"v=DMARC1; p=none; rua=mailto:{rua}; adkim=r; aspf=r", "DMARC: Starts with p=none (move to p=quarantine once warmed up) and sends alignment reports."),
            new("301 Redirect", sec, $"https://{pri}/", $"Redirects anyone who visits {sec} in a browser straight to your main website ({pri}).")
        ];
    }

    public static OutreachDomainReadinessReport EvaluateDomainPosture(
        OutreachDomainDnsObservation observation,
        OutreachMailProviderKind preferredProvider = OutreachMailProviderKind.GoogleWorkspace,
        bool requireTrackingDomain = false)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var issues = new List<string>();

        var mxConfigured = observation.MxHosts.Count > 0;
        var detectedProvider = DetectMailProviderFromMx(observation.MxHosts);
        if (!mxConfigured)
            issues.Add("No MX records found. Finish connecting Google Workspace or Microsoft 365 mail routing on this domain.");

        // SPF evaluation: RFC 7208 requires AT MOST ONE v=spf1 TXT record at the root.
        var spfRecords = observation.RootTxtRecords
            .Select(r => r.Trim())
            .Where(r => r.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        bool spfValid = false;
        string spfSummary;
        if (spfRecords.Length == 0)
        {
            spfSummary = "Missing SPF TXT record.";
            issues.Add("Missing SPF record at @ (v=spf1 ...).");
        }
        else if (spfRecords.Length > 1)
        {
            spfSummary = $"Multiple SPF records found ({spfRecords.Length}); merge them into a single v=spf1 record.";
            issues.Add("Multiple v=spf1 TXT records exist on @, which causes SPF PermError.");
        }
        else
        {
            var spf = spfRecords[0];
            if (spf.Contains("+all", StringComparison.OrdinalIgnoreCase))
            {
                spfSummary = "SPF uses +all (unsafe open sender policy). Replace +all with ~all or -all.";
                issues.Add("SPF record ends with +all, which inbox filters penalize.");
            }
            else if (!spf.Contains("~all", StringComparison.OrdinalIgnoreCase) && !spf.Contains("-all", StringComparison.OrdinalIgnoreCase) && !spf.Contains("redirect=", StringComparison.OrdinalIgnoreCase))
            {
                spfSummary = "SPF record is missing a terminating ~all or -all qualifier.";
                issues.Add("End your SPF record with ~all or -all.");
            }
            else
            {
                spfValid = true;
                spfSummary = spf;
            }
        }

        // DKIM evaluation (RFC 6376 §3.6.1: an empty p= tag indicates a revoked key and must fail)
        var dkimValid = IsActiveDkimRecord(observation.MatchedDkimRecord);
        var dkimSummary = dkimValid
            ? $"Verified on selector '{observation.MatchedDkimSelector}'."
            : "No active DKIM key detected on checked selectors (e.g., google, selector1, selector2, default).";
        if (!dkimValid)
            issues.Add("No DKIM key was found under the selectors checked. Open email signing at your mail host, copy its selector into the domain settings here, and check again. If the host asks for a DNS record, publish the name and value it shows.");

        // DMARC evaluation
        var dmarcRecords = observation.DmarcTxtRecords
            .Select(r => r.Trim())
            .Where(r => r.StartsWith("v=DMARC1", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        bool dmarcValid = false;
        var dmarcPolicy = "missing";
        string dmarcSummary;
        if (dmarcRecords.Length == 0)
        {
            dmarcSummary = "Missing _dmarc TXT record.";
            issues.Add("Publish a _dmarc TXT record (at least v=DMARC1; p=none; rua=mailto:...).");
        }
        else if (dmarcRecords.Length > 1)
        {
            dmarcSummary = "Multiple _dmarc TXT records found; keep only one.";
            issues.Add("Multiple _dmarc TXT records cause DMARC evaluation failure.");
        }
        else
        {
            var dmarc = dmarcRecords[0];
            var match = PolicyRegex().Match(dmarc);
            if (match.Success)
            {
                dmarcPolicy = match.Groups[1].Value.ToLowerInvariant();
                if (dmarcPolicy is "none" or "quarantine" or "reject")
                {
                    dmarcValid = true;
                    dmarcSummary = $"Active (p={dmarcPolicy})";
                }
                else
                {
                    dmarcSummary = $"Unrecognized DMARC policy p={dmarcPolicy}.";
                    issues.Add("Set DMARC policy p=none, p=quarantine, or p=reject.");
                }
            }
            else
            {
                dmarcSummary = "DMARC record is missing a p= policy tag.";
                issues.Add("Include p=none (or p=quarantine) in your _dmarc TXT record.");
            }
        }

        // 301/302/307/308 redirect to primary domain
        var normalizedPrimary = TryNormalizeDomain(observation.PrimaryDomain);
        var redirectValid = false;
        string redirectSummary;
        if (observation.RedirectStatusCode is 301 or 302 or 307 or 308
            && !string.IsNullOrWhiteSpace(observation.RedirectLocation))
        {
            var targetHost = ExtractHostOrRelative(observation.RedirectLocation);
            if (!string.IsNullOrEmpty(normalizedPrimary)
                && !string.IsNullOrEmpty(targetHost)
                && (string.Equals(targetHost, normalizedPrimary, StringComparison.OrdinalIgnoreCase)
                    || targetHost.EndsWith("." + normalizedPrimary, StringComparison.OrdinalIgnoreCase)))
            {
                redirectValid = true;
                redirectSummary = $"{observation.RedirectStatusCode} redirect -> {observation.RedirectLocation}";
            }
            else
            {
                redirectSummary = $"Redirects ({observation.RedirectStatusCode}) to {observation.RedirectLocation} instead of {normalizedPrimary}.";
                issues.Add($"Point your secondary domain's 301 redirect to https://{normalizedPrimary}/.");
            }
        }
        else
        {
            redirectSummary = "No 301/302 redirect detected to your primary website.";
            issues.Add($"Configure a 301 redirect from {observation.SecondaryDomain} to https://{normalizedPrimary}/ in Cloudflare, Namecheap, or Porkbun.");
        }

        // Optional custom tracking domain (plain-text pixel-free mode needs no tracking domain by default!)
        bool trackingValid = true;
        string trackingSummary = "Plain-text pixel-free mode enabled (no tracking CNAME needed).";
        if (!string.IsNullOrWhiteSpace(observation.TrackingHost) || requireTrackingDomain)
        {
            trackingValid = !string.IsNullOrWhiteSpace(observation.TrackingCnameTarget);
            trackingSummary = trackingValid
                ? $"{observation.TrackingHost} -> {observation.TrackingCnameTarget}"
                : $"Tracking CNAME {observation.TrackingHost ?? "track." + observation.SecondaryDomain} is not configured.";
            if (!trackingValid && requireTrackingDomain)
                issues.Add(trackingSummary);
        }

        var readyForWarmup = mxConfigured && spfValid && dkimValid && dmarcValid;
        var readyForColdSend = readyForWarmup && redirectValid && (!requireTrackingDomain || trackingValid);

        return new(
            observation.SecondaryDomain,
            observation.PrimaryDomain,
            mxConfigured,
            detectedProvider,
            spfValid,
            spfSummary,
            dkimValid,
            dkimSummary,
            dmarcValid,
            dmarcPolicy,
            dmarcSummary,
            redirectValid,
            redirectSummary,
            trackingValid,
            trackingSummary,
            readyForWarmup,
            readyForColdSend,
            issues,
            BuildRecommendedDnsRecords(observation.SecondaryDomain, observation.PrimaryDomain, preferredProvider));
    }

    /// <summary>
    /// Enforces the 14–21 day warmup ramp before full cold sending begins:
    /// - Days 1..13 (or &lt; requiredWarmupDays): 0 cold prospect emails; warmup traffic only.
    /// - Days 14..17: gentle ramp (up to 10 cold emails/day).
    /// - Days 18..20: mid ramp (up to 20 cold emails/day).
    /// - Day 21+: full configured cap (25–30 cold emails/day, hard-capped at 30).
    /// </summary>
    public static OutreachWarmupAllowance ComputeInboxDailyAllowance(
        DateTimeOffset? warmupStartedAtUtc,
        DateTimeOffset nowUtc,
        int configuredDailyCap = DefaultDailyCapPerInbox,
        int requiredWarmupDays = DefaultRequiredWarmupDays,
        bool manualPrewarmedOverride = false)
    {
        var boundedCap = Math.Clamp(configuredDailyCap, 1, HardMaxDailyCapPerInbox);
        var boundedRequiredDays = Math.Clamp(requiredWarmupDays, 14, 30);

        if (manualPrewarmedOverride)
        {
            return new(
                FullRampWarmupDays,
                boundedRequiredDays,
                true,
                boundedCap,
                boundedCap,
                10,
                $"Warmed inbox (capped at {boundedCap}/day)");
        }

        if (warmupStartedAtUtc is null || warmupStartedAtUtc.Value > nowUtc)
        {
            return new(
                0,
                boundedRequiredDays,
                false,
                boundedCap,
                0,
                10,
                $"Warmup not started yet (requires {boundedRequiredDays}–21 days before cold outreach).");
        }

        var elapsedDays = (int)Math.Floor((nowUtc - warmupStartedAtUtc.Value).TotalDays) + 1;
        var warmupTraffic = Math.Clamp(6 + (elapsedDays * 2), 8, 30);

        if (elapsedDays <= boundedRequiredDays)
        {
            // Note: Day 1..14 inclusive when requiredWarmupDays=14 means cold sends unlock AFTER 14 completed days (Day 15+),
            // or if elapsedDays > boundedRequiredDays. Wait: let's make "14 days completed" = elapsedfullDays >= requiredWarmupDays!
        }

        var completedFullDays = (int)Math.Floor((nowUtc - warmupStartedAtUtc.Value).TotalDays);
        var displayDay = completedFullDays + 1;

        if (completedFullDays < boundedRequiredDays)
        {
            var remaining = boundedRequiredDays - completedFullDays;
            return new(
                displayDay,
                boundedRequiredDays,
                false,
                boundedCap,
                0,
                warmupTraffic,
                $"Warmup day {displayDay} of {boundedRequiredDays} ({remaining} day{(remaining == 1 ? "" : "s")} left before cold sends unlock)");
        }

        if (completedFullDays < 17)
        {
            var limit = Math.Min(boundedCap, 10);
            return new(displayDay, boundedRequiredDays, true, boundedCap, limit, 15,
                $"Post-warmup ramp (day {displayDay}): {limit} cold emails/day");
        }

        if (completedFullDays < 21)
        {
            var limit = Math.Min(boundedCap, 20);
            return new(displayDay, boundedRequiredDays, true, boundedCap, limit, 12,
                $"Post-warmup ramp (day {displayDay}): {limit} cold emails/day");
        }

        return new(
            displayDay,
            boundedRequiredDays,
            true,
            boundedCap,
            boundedCap,
            10,
            $"Fully warmed (day {displayDay}): {boundedCap} cold emails/day");
    }

    public static OutreachInfrastructureEstimate CalculateInfrastructurePlan(
        int secondaryDomains = 3,
        int inboxesPerDomain = 3,
        int perInboxDailyCap = DefaultDailyCapPerInbox,
        int sendingDaysPerMonth = 22,
        bool usingExternalWarmupSequencer = false)
    {
        var domains = Math.Clamp(secondaryDomains, 1, 20);
        var perDomain = Math.Clamp(inboxesPerDomain, 1, 5);
        var cap = Math.Clamp(perInboxDailyCap, 1, HardMaxDailyCapPerInbox);
        var days = Math.Clamp(sendingDaysPerMonth, 1, 31);

        var totalInboxes = domains * perDomain;
        var dailyEmails = totalInboxes * cap;
        var monthlyEmails = dailyEmails * days;

        // ~$12/yr per .com lookalike domain (~$1/mo each), ~$7.20/user/mo Google Workspace / M365 Business Basic
        var domainsMonthly = Math.Round(domains * 1.00m, 2);
        var mailboxesMonthly = Math.Round(totalInboxes * 7.20m, 2);
        var sequencerMonthly = usingExternalWarmupSequencer ? 39.00m : 0.00m;
        var verifyPerThousand = 3.00m;
        var totalFixed = domainsMonthly + mailboxesMonthly + sequencerMonthly;

        var summary = $"{domains} secondary domains × {perDomain} inboxes = {totalInboxes} inboxes sending up to {dailyEmails} plain-text cold emails/day (~{monthlyEmails:N0}/month across {days} weekdays).";

        return new(
            domains,
            totalInboxes,
            cap,
            dailyEmails,
            monthlyEmails,
            domainsMonthly,
            mailboxesMonthly,
            sequencerMonthly,
            verifyPerThousand,
            totalFixed,
            summary);
    }

    public static (OutreachLeadGateDisposition Disposition, string Reason) EvaluateLeadHygiene(
        string? email,
        string? verificationStatus,
        bool hasMxRecords,
        bool isSuppressed,
        bool isExistingCustomer,
        bool allowCatchAll = false,
        bool allowRoleAccounts = false,
        bool requireProviderVerification = true)
    {
        if (string.IsNullOrWhiteSpace(email) || !MailAddress.TryCreate(email.Trim(), out var parsed)
            || !string.Equals(parsed.Address, email.Trim(), StringComparison.OrdinalIgnoreCase)
            || email.Any(char.IsControl))
        {
            return (OutreachLeadGateDisposition.RejectedInvalid, "Malformed email syntax.");
        }

        if (isSuppressed)
            return (OutreachLeadGateDisposition.SkippedSuppressed, "Address is on the workspace suppression / opt-out list.");

        if (isExistingCustomer)
            return (OutreachLeadGateDisposition.SkippedExistingCustomer, "Contact or domain belongs to an existing customer or active deal.");

        var localPart = parsed.User.ToLowerInvariant();
        var host = parsed.Host.ToLowerInvariant();

        if (DisposableDomains.Contains(host))
            return (OutreachLeadGateDisposition.RejectedInvalid, "Disposable temporary email domain.");

        if (!hasMxRecords)
            return (OutreachLeadGateDisposition.RejectedInvalid, "Recipient domain has no active MX mail servers.");

        var baseLocal = localPart.Split('+')[0];
        var status = verificationStatus?.Trim().ToLowerInvariant() ?? "unverified";

        if (status is "invalid" or "undeliverable" or "bounced" or "disposable" or "spamtrap" or "abuse" or "do_not_mail")
            return (OutreachLeadGateDisposition.RejectedInvalid, $"Email verifier rejected mailbox ({verificationStatus}).");

        if ((RoleLocalParts.Contains(baseLocal) || status == "roleaccount") && !allowRoleAccounts)
            return (OutreachLeadGateDisposition.QuarantinedRoleAccount, $"Role-based inbox ({baseLocal}@) quarantined to protect reply and spam rates.");

        if (status is "catchall" or "catch_all" or "catch-all" or "accept_all")
        {
            return allowCatchAll
                ? (OutreachLeadGateDisposition.Ready, "Catch-all accepted by explicit workspace override.")
                : (OutreachLeadGateDisposition.QuarantinedCatchAll, "Catch-all domain quarantined so bounce rate stays under 2%.");
        }

        if (ProspectEmailStatus.IsVerified(status))
            return (OutreachLeadGateDisposition.Ready, "Verified deliverable personal work mailbox.");

        if (requireProviderVerification)
        {
            return (OutreachLeadGateDisposition.QuarantinedUnverified,
                "Awaiting MillionVerifier, ZeroBounce, or Hunter verification before cold sending.");
        }

        return (OutreachLeadGateDisposition.Ready, "MX-valid mailbox (provider verification requirement disabled).");
    }

    /// <summary>
    /// Pauses sending when observed hard bounces reach the configured share of sends.
    /// </summary>
    public static bool ShouldTripBounceCircuitBreaker(
        int totalSent,
        int hardBounces,
        double maxBounceRate = DefaultMaxBounceRate)
    {
        if (hardBounces <= 0) return false;
        if (totalSent <= 0) return false;
        var rate = (double)hardBounces / totalSent;
        return rate >= maxBounceRate;
    }

    public static ColdCopyLintReport LintPlainTextStep(
        string? subject,
        string? body,
        int recommendedMaxWords = RecommendedWordLimit,
        int hardMaxWords = HardWordLimit)
    {
        var blocking = new List<string>();
        var warnings = new List<string>();

        var cleanSubject = (subject ?? string.Empty).Trim();
        var cleanBody = (body ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(cleanSubject))
            blocking.Add("Enter a short plain-text subject line.");
        else if (cleanSubject.Length > 90)
            warnings.Add("Keep cold email subjects short (2–6 words, under 60 characters) so they read like an internal note.");

        if (string.IsNullOrWhiteSpace(cleanBody))
            blocking.Add("Enter a plain-text message body.");

        if (HtmlTagRegex().IsMatch(cleanBody) || HtmlTagRegex().IsMatch(cleanSubject))
            blocking.Add("HTML tags, images, and tracking pixels are blocked. Cold outreach sends pure plain text only for maximum primary-inbox placement.");

        if (cleanBody.Contains("http://", StringComparison.OrdinalIgnoreCase) || cleanBody.Contains("https://", StringComparison.OrdinalIgnoreCase))
            warnings.Add("Avoid links in Step 1 cold emails—plain text without URLs lands in the primary inbox more reliably.");

        var bodyWithoutOptOut = StripTrailingOptOutLine(cleanBody);
        var words = WordRegex().Matches(MergeTokenRegex().Replace(cleanBody, "word")).Count;
        if (words > hardMaxWords)
            blocking.Add($"Message is {words} words (hard maximum is {hardMaxWords} words). Shorten the message before sending.");
        else if (words > recommendedMaxWords)
            warnings.Add($"Message is {words} words. Keeping cold outreach under {recommendedMaxWords} words (pain point + 1-sentence value prop + quick question) lifts reply rates.");

        var endsWithQuestion = bodyWithoutOptOut.TrimEnd().EndsWith('?');
        if (!string.IsNullOrWhiteSpace(cleanBody) && !endsWithQuestion)
            warnings.Add("End with a low-friction question (for example, 'Worth a quick look?') rather than asking for a 30-minute call.");

        var tokens = MergeTokenRegex().Matches(cleanSubject + "\n" + cleanBody)
            .Select(m => m.Groups[1].Value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new(
            IsPlainTextClean: !HtmlTagRegex().IsMatch(cleanBody) && !HtmlTagRegex().IsMatch(cleanSubject),
            WithinRecommendedWordLimit: words <= recommendedMaxWords,
            CanSaveAndSend: blocking.Count == 0,
            WordCount: words,
            RecommendedMaxWords: recommendedMaxWords,
            HardMaxWords: hardMaxWords,
            EndsWithQuestion: endsWithQuestion,
            MergeTokensUsed: tokens,
            BlockingErrors: blocking,
            CoachingWarnings: warnings);
    }

    public static (bool Ok, string Rendered, IReadOnlyList<string> MissingTokens) RenderPlainTextTemplate(
        string template,
        IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var missing = new List<string>();

        var rendered = MergeTokenRegex().Replace(template ?? string.Empty, match =>
        {
            var token = match.Groups[1].Value.Trim();
            var parts = token.Split('|', 2, StringSplitOptions.TrimEntries);
            var key = parts[0];
            var fallback = parts.Length > 1 ? parts[1] : null;

            if (values.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                return val.Trim();
            if (!string.IsNullOrWhiteSpace(fallback))
                return fallback;

            missing.Add(key);
            return match.Value;
        });

        return (missing.Count == 0, rendered, missing.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    /// <summary>
    /// Selects the sender mailbox:
    /// - Follow-up steps (&gt; 1) MUST use the sticky inbox that sent Step 1 so the thread stays natural.
    /// - Step 1 rotates evenly across healthy, DNS-authenticated, warmed secondary-domain inboxes with remaining daily quota
    ///   (lowest SentToday/EffectiveDailyColdLimit utilization first, then oldest LastSentAtUtc).
    /// </summary>
    public static OutreachSenderCandidate? SelectSenderInbox(
        IReadOnlyList<OutreachSenderCandidate> pool,
        Guid? stickySenderInboxId = null)
    {
        ArgumentNullException.ThrowIfNull(pool);

        bool Eligible(OutreachSenderCandidate c) =>
            c.IsEnabled
            && c.IsAuthenticated
            && c.DomainReadyForColdSend
            && !c.IsCircuitBroken
            && c.EffectiveDailyColdLimit > 0
            && c.SentToday < c.EffectiveDailyColdLimit;

        if (stickySenderInboxId is { } sticky && sticky != Guid.Empty)
        {
            return pool.FirstOrDefault(c => c.InboxId == sticky && Eligible(c));
        }

        return pool
            .Where(Eligible)
            .OrderBy(c => (double)c.SentToday / c.EffectiveDailyColdLimit)
            .ThenBy(c => c.SentToday)
            .ThenBy(c => c.LastSentAtUtc ?? DateTimeOffset.MinValue)
            .ThenBy(c => c.InboxId)
            .FirstOrDefault();
    }

    public static OutreachReplyDisposition ClassifyIncomingMessage(
        string? fromAddress,
        string? subject,
        string? plainTextBody,
        bool hasDeliveryStatusMultipart = false)
    {
        var from = (fromAddress ?? string.Empty).ToLowerInvariant();
        var subj = (subject ?? string.Empty).ToLowerInvariant();
        var fullBody = (plainTextBody ?? string.Empty).ToLowerInvariant();

        if (hasDeliveryStatusMultipart
            || from.StartsWith("mailer-daemon@", StringComparison.Ordinal)
            || from.StartsWith("postmaster@", StringComparison.Ordinal)
            || subj.Contains("undeliverable", StringComparison.Ordinal)
            || subj.Contains("delivery status notification (failure)", StringComparison.Ordinal)
            || subj.Contains("mail delivery failed", StringComparison.Ordinal)
            || subj.Contains("returned mail", StringComparison.Ordinal)
            || (fullBody.Contains("550 ", StringComparison.Ordinal) && fullBody.Contains("user unknown", StringComparison.Ordinal))
            || fullBody.Contains("5.1.1", StringComparison.Ordinal)
            || fullBody.Contains("address rejected", StringComparison.Ordinal))
        {
            return OutreachReplyDisposition.HardBounce;
        }

        var unquotedBody = ExtractTopLevelReplyText(plainTextBody).ToLowerInvariant();

        if (subj.StartsWith("automatic reply:", StringComparison.Ordinal)
            || subj.StartsWith("auto:", StringComparison.Ordinal)
            || subj.Contains("out of office", StringComparison.Ordinal)
            || unquotedBody.Contains("i am out of the office", StringComparison.Ordinal)
            || unquotedBody.Contains("currently out of office", StringComparison.Ordinal)
            || unquotedBody.Contains("out of the office until", StringComparison.Ordinal))
        {
            return OutreachReplyDisposition.AutoReplyOutOfOffice;
        }

        var bareReply = BareReplyTokenRegex().Replace(unquotedBody, " ").Trim();
        if (bareReply is "stop" or "no"
            || unquotedBody.Contains("unsubscribe", StringComparison.Ordinal)
            || unquotedBody.Contains("remove me", StringComparison.Ordinal)
            || unquotedBody.Contains("take me off", StringComparison.Ordinal)
            || unquotedBody.Contains("stop emailing", StringComparison.Ordinal)
            || unquotedBody.Contains("do not contact", StringComparison.Ordinal)
            || unquotedBody.Contains("not interested", StringComparison.Ordinal)
            || unquotedBody.Contains("no thanks", StringComparison.Ordinal)
            || unquotedBody.Contains("no thank you", StringComparison.Ordinal)
            || unquotedBody.Contains("opt out", StringComparison.Ordinal)
            || unquotedBody.Contains("opt-out", StringComparison.Ordinal)
            || unquotedBody.Contains("please stop", StringComparison.Ordinal)
            || unquotedBody.Contains("don't follow up", StringComparison.Ordinal)
            || unquotedBody.Contains("dont follow up", StringComparison.Ordinal)
            || unquotedBody.Contains("do not follow up", StringComparison.Ordinal))
        {
            return OutreachReplyDisposition.OptOut;
        }

        return OutreachReplyDisposition.InterestedOrQuestion;
    }

    public static string ExtractTopLevelReplyText(string? plainTextBody)
    {
        if (string.IsNullOrWhiteSpace(plainTextBody))
            return string.Empty;

        var lines = plainTextBody.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var topLines = new List<string>(lines.Length);

        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.Trim();

            if (QuotedReplyHeaderRegex().IsMatch(trimmed)
                || OriginalMessageSeparatorRegex().IsMatch(trimmed))
            {
                break;
            }

            if (trimmed.StartsWith("On ", StringComparison.OrdinalIgnoreCase)
                && i + 1 < lines.Length
                && lines[i + 1].TrimEnd().EndsWith("wrote:", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (trimmed.StartsWith("From:", StringComparison.OrdinalIgnoreCase)
                && i + 1 < lines.Length
                && LooksLikeQuotedHeaderContinuation(lines, i + 1))
            {
                break;
            }

            if (trimmed.StartsWith('>'))
                continue;

            topLines.Add(rawLine);
        }

        return string.Join("\n", topLines).Trim();
    }

    private static bool LooksLikeQuotedHeaderContinuation(string[] lines, int startIndex)
    {
        var limit = Math.Min(lines.Length, startIndex + 3);
        for (var j = startIndex; j < limit; j++)
        {
            var next = lines[j].TrimStart();
            if (next.StartsWith("Sent:", StringComparison.OrdinalIgnoreCase)
                || next.StartsWith("Date:", StringComparison.OrdinalIgnoreCase)
                || next.StartsWith("To:", StringComparison.OrdinalIgnoreCase)
                || next.StartsWith("Subject:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsActiveDkimRecord(string? record)
    {
        if (string.IsNullOrWhiteSpace(record))
            return false;

        var trimmed = record.Trim();
        if (trimmed.Contains("v=DKIM1", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("p=", StringComparison.OrdinalIgnoreCase))
        {
            return DkimPublicKeyRegex().IsMatch(trimmed);
        }

        return trimmed.Contains("domainkey.", StringComparison.OrdinalIgnoreCase)
               || trimmed.EndsWith(".domainkey", StringComparison.OrdinalIgnoreCase)
               || trimmed.Contains("_domainkey.", StringComparison.OrdinalIgnoreCase);
    }

    public static string? TryNormalizeDomain(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return ProspectProviderHttp.NormalizeDomain(raw.Trim()); }
        catch (ArgumentException) { return null; }
    }

    private static string DetectMailProviderFromMx(IReadOnlyList<string> mxHosts)
    {
        if (mxHosts.Any(h => h.Contains("google.com", StringComparison.OrdinalIgnoreCase) || h.Contains("googlemail.com", StringComparison.OrdinalIgnoreCase)))
            return "Google Workspace";
        if (mxHosts.Any(h => h.Contains("protection.outlook.com", StringComparison.OrdinalIgnoreCase) || h.Contains("mail.protection.outlook.com", StringComparison.OrdinalIgnoreCase)))
            return "Microsoft 365";
        return mxHosts.Count > 0 ? $"Custom ({mxHosts[0]})" : "Not configured";
    }

    private static string? ExtractHostOrRelative(string location)
    {
        if (Uri.TryCreate(location.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var host = uri.IdnHost.ToLowerInvariant();
            return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
        }
        return null;
    }

    private static string StripTrailingOptOutLine(string body)
    {
        var lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);
        if (lines.Count > 1 && IsOptOutFooterLine(lines[^1]))
        {
            lines.RemoveAt(lines.Count - 1);
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
                lines.RemoveAt(lines.Count - 1);
        }
        return string.Join("\n", lines);
    }

    private static bool IsOptOutFooterLine(string line) =>
        line.Contains("unsubscribe", StringComparison.OrdinalIgnoreCase)
        || line.Contains("opt out", StringComparison.OrdinalIgnoreCase)
        || line.Contains("opt-out", StringComparison.OrdinalIgnoreCase)
        || line.Contains("reply stop", StringComparison.OrdinalIgnoreCase)
        || line.Contains("no longer wish", StringComparison.OrdinalIgnoreCase)
        || line.Contains("no thanks", StringComparison.OrdinalIgnoreCase)
        || line.Contains("no thank you", StringComparison.OrdinalIgnoreCase)
        || line.Contains("won't follow up", StringComparison.OrdinalIgnoreCase)
        || line.Contains("wont follow up", StringComparison.OrdinalIgnoreCase)
        || line.Contains("don't follow up", StringComparison.OrdinalIgnoreCase)
        || line.Contains("do not follow up", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\bp\s*=\s*([a-zA-Z]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PolicyRegex();

    [GeneratedRegex(@"\bp\s*=\s*[A-Za-z0-9+/]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex DkimPublicKeyRegex();

    [GeneratedRegex(@"^On\s+.+\bwrote:\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotedReplyHeaderRegex();

    [GeneratedRegex(@"^(?:-{2,}\s*(?:Original Message|Forwarded message)\s*-{2,}.*|_{4,}\s*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OriginalMessageSeparatorRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex BareReplyTokenRegex();

    [GeneratedRegex(@"<\s*(?:/\s*[a-zA-Z][a-zA-Z0-9-]*\s*>|[a-zA-Z][a-zA-Z0-9-]*(?:\s+[^<>]*?)?/\s*>|!--|[a-zA-Z][a-zA-Z0-9-]*\s+[a-zA-Z_:][a-zA-Z0-9_.:-]*\s*(?:=|>|\s)|(?:html|head|body|div|span|p|br|hr|img|table|thead|tbody|tfoot|tr|td|th|a|ul|ol|li|dl|dt|dd|b|i|u|s|em|strong|small|big|sub|sup|blockquote|pre|code|h[1-6]|style|script|font|center|form|input|button|select|option|textarea|label|svg|iframe|object|embed|meta|link|base|section|article|header|footer|nav|main|aside|figure|figcaption|video|audio|source|canvas)\s*>)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\{\{\s*([a-zA-Z0-9_.| -]+)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex MergeTokenRegex();

    [GeneratedRegex(@"[\p{L}\p{N}'’-]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();
}
