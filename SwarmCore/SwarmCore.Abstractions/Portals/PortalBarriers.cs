using System.Text.Json.Serialization;

namespace SwarmCore.Abstractions.Portals;

[JsonConverter(typeof(JsonStringEnumConverter<PortalBarrierKind>))]
public enum PortalBarrierKind
{
    HardwarePasskeyRequired = 0,
    PhonePushMfaRequired = 1,
    CaptchaOrAntiBotChallenge = 2,
    ProviderTemporaryRestriction = 3,
    SpendOrTermsApprovalRequired = 4,
    VerificationCodeUnavailable = 5,
}

public sealed record PortalBarrierDetails(
    PortalBarrierKind Kind,
    string Title,
    string Guidance);

/// <summary>
/// Pure classifier mapping browser-procedure terminal statuses to structured
/// human-checkpoint barrier kinds without site-specific branches.
/// </summary>
public static class PortalBarrierClassifier
{
    public static PortalBarrierKind? Classify(string? procedureStatus) => procedureStatus switch
    {
        "HardwarePasskeyRequired" => PortalBarrierKind.HardwarePasskeyRequired,
        "PhonePushMfaRequired" => PortalBarrierKind.PhonePushMfaRequired,
        "CaptchaOrAntiBotChallenge" => PortalBarrierKind.CaptchaOrAntiBotChallenge,
        "ProviderTemporaryRestriction" or "LoginTemporarilyLimited" => PortalBarrierKind.ProviderTemporaryRestriction,
        "SpendOrTermsApprovalRequired" or "ConsentRequired" or "ConsentChanged"
            or "SiteTermsNeedUserAction" or "SiteTermsChangedNeedUserAction" => PortalBarrierKind.SpendOrTermsApprovalRequired,
        "VerificationRequired" or "VerificationCodeUnavailable" or "VerificationCodeTimeout"
            => PortalBarrierKind.VerificationCodeUnavailable,
        _ => null,
    };
}

public static class PortalBarrierPresentation
{
    public static PortalBarrierDetails Describe(PortalBarrierKind kind) => kind switch
    {
        PortalBarrierKind.HardwarePasskeyRequired => new(
            kind,
            "Passkey or security key needed",
            "Open the browser, tap your passkey or security key, then click Resume."),
        PortalBarrierKind.PhonePushMfaRequired => new(
            kind,
            "Approve sign-in on your phone",
            "Approve the prompt in your authenticator or mobile app, then click Resume."),
        PortalBarrierKind.CaptchaOrAntiBotChallenge => new(
            kind,
            "Human verification check needed",
            "Complete the site's human check in the browser window, then click Resume."),
        PortalBarrierKind.ProviderTemporaryRestriction => new(
            kind,
            "Site temporarily paused sign-ins",
            "Wait a bit before retrying sign-in, or sign in manually in the browser."),
        PortalBarrierKind.SpendOrTermsApprovalRequired => new(
            kind,
            "Terms or approval check needed",
            "Review and confirm the site's notice in the browser, then click Resume."),
        _ => new(
            kind,
            "Verification code needed",
            "Enter the verification code in the browser window, then click Resume."),
    };
}
