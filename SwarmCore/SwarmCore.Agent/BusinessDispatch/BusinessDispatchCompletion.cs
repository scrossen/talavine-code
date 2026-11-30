using SwarmCore.Agent.Business;

namespace SwarmCore.Agent.BusinessDispatch;

/// <summary>Internal host work for one immutable reserved provider operation. Never sends or grants authority.</summary>
public sealed record BusinessDispatchCompletionIdentity(int TenantId, Guid ActionId, string Fingerprint);
public sealed record BusinessDispatchCompletionResult(bool Applied, bool NeedsReview, string Detail);
public interface IBusinessDispatchCompletion
{
    bool Owns(string binding);
    Task<string?> CaptureAsync(BusinessDispatchCompletionIdentity identity, CancellationToken ct);
    Task<BusinessDispatchCompletionResult> CompleteAsync(BusinessDispatchCompletionIdentity identity, CancellationToken ct);
}

public static class BusinessAcceptedFollowupPolicy
{
    public const string NextAction = "Check for a reply";
    public static DateTimeOffset Due(BusinessBriefDefinition brief, DateTimeOffset now, DateTimeOffset? existing)
    {
        brief.Validate();
        if (existing is { } scheduled && scheduled > now && BusinessLifecycleRules.WithinWorkingHours(brief, scheduled)) return scheduled;
        var earliest = now.AddDays(1);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(brief.TimeZoneId);
        var day = TimeZoneInfo.ConvertTime(earliest, zone).Date;
        for (var i = 0; i < 15; i++)
        {
            var local = DateTime.SpecifyKind(day.AddDays(i).AddHours(brief.WorkingStartHour), DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(local)) continue;
            var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Min() : zone.GetUtcOffset(local);
            var candidate = new DateTimeOffset(local, offset).ToUniversalTime();
            if (candidate >= earliest && BusinessLifecycleRules.WithinWorkingHours(brief, candidate)) return candidate;
        }
        throw new InvalidOperationException("Review the current working days before scheduling the reply check.");
    }
}
