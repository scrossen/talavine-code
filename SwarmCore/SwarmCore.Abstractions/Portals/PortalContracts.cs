using System.Text.Json.Serialization;

namespace SwarmCore.Abstractions.Portals;

[JsonConverter(typeof(JsonStringEnumConverter<PortalAccountCategory>))]
public enum PortalAccountCategory
{
    Other = 0,
    Billing = 1,
    AdsMarketing = 2,
    Banking = 3,
    Hosting = 4,
    ClientPortal = 5,
    Government = 6,
    Saas = 7,
}

[JsonConverter(typeof(JsonStringEnumConverter<PortalAccountScope>))]
public enum PortalAccountScope
{
    Work = 0,
    Personal = 1,
}

[JsonConverter(typeof(JsonStringEnumConverter<PortalAuthMode>))]
public enum PortalAuthMode
{
    PersistentSession = 0,
    VaultPassword = 1,
    VaultPasswordPlusTotp = 2,
    VaultPasswordPlusEmailOtp = 3,
    VaultPasswordPlusSmsOtp = 4,
    OAuthApi = 5,
    PasskeyOrManual = 6,
}

[JsonConverter(typeof(JsonStringEnumConverter<PortalDiscoverySource>))]
public enum PortalDiscoverySource
{
    InboxAuto = 0,
    VaultImport = 1,
    Manual = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<PortalAccountStatus>))]
public enum PortalAccountStatus
{
    Active = 0,
    NeedsAttention = 1,
    Paused = 2,
    Archived = 3,
}

[JsonConverter(typeof(JsonStringEnumConverter<PortalSignalKind>))]
public enum PortalSignalKind
{
    Welcome = 0,
    BillingReceipt = 1,
    RenewalNotice = 2,
    SecurityOrLoginNotice = 3,
    AccountStatement = 4,
}

[Flags]
public enum PortalAccountUserEditedFields
{
    None = 0,
    DisplayName = 1 << 0,
    LoginUrl = 1 << 1,
    Category = 1 << 2,
    Scope = 1 << 3,
    MatterId = 1 << 4,
    ClientLink = 1 << 5,
    VaultSecretName = 1 << 6,
    AuthMode = 1 << 7,
    Status = 1 << 8,
    OwnerEmailAddress = 1 << 9,
}

/// <summary>Non-secret provenance receipt linking a portal account to a source inbox message.</summary>
public sealed record PortalSourceMessageRef(
    Guid AccountId,
    Guid MessageId,
    string Subject,
    DateTime ReceivedUtc,
    PortalSignalKind SignalKind);

/// <summary>
/// Metadata-only record of a user's business, personal, or client online account.
/// Never stores passwords, TOTP seeds, OTP codes, session cookies, or OAuth tokens.
/// </summary>
public sealed record PortalAccountRecord
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string DisplayName { get; init; } = "";
    public string CanonicalDomain { get; init; } = "";
    public string LoginUrl { get; init; } = "";
    public PortalAccountCategory Category { get; init; } = PortalAccountCategory.Other;
    public PortalAccountScope Scope { get; init; } = PortalAccountScope.Personal;
    public Guid? MatterId { get; init; }
    public string? ClientLink { get; init; }
    public string OwnerEmailAddress { get; init; } = "";
    /// <summary>Opaque reference into ISecretVault / imported credentials; never a secret value.</summary>
    public string? VaultSecretName { get; init; }
    public PortalAuthMode AuthMode { get; init; } = PortalAuthMode.PersistentSession;
    public PortalDiscoverySource DiscoverySource { get; init; } = PortalDiscoverySource.Manual;
    public IReadOnlyList<PortalSourceMessageRef> SourceMessageRefs { get; init; } = [];
    public string? BillingCadenceHint { get; init; }
    public DateTime? LastBillingNoticeUtc { get; init; }
    public DateTime? LastActivityUtc { get; init; }
    public PortalAccountStatus Status { get; init; } = PortalAccountStatus.Active;
    public PortalAccountUserEditedFields UserEditedFields { get; init; } = PortalAccountUserEditedFields.None;
    public long Version { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime UpdatedAtUtc { get; init; }
    public DateTime? DeletedAtUtc { get; init; }
}
