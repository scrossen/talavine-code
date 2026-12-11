using System.Text.Json.Serialization;

namespace SwarmCore.Abstractions.Portals;

/// <summary>Execution cadence for a read-only scheduled portal check-in.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PortalCheckInSchedule>))]
public enum PortalCheckInSchedule
{
    Manual = 0,
    Daily = 1,
    Weekly = 2,
}

/// <summary>How a portal check-in retrieves read-only status.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PortalCheckInTransport>))]
public enum PortalCheckInTransport
{
    OAuthApi = 0,
    LearnedBrowserProcedure = 1,
}

/// <summary>When a confirmed portal check-in surfaces a summary card on Today.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PortalCheckInDeltaPolicy>))]
public enum PortalCheckInDeltaPolicy
{
    NotifyOnAnyChange = 0,
    NotifyOnThresholdOrError = 1,
    AlwaysBriefOnToday = 2,
}

/// <summary>Outcome of executing one portal check-in.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PortalCheckInOutcome>))]
public enum PortalCheckInOutcome
{
    Succeeded = 0,
    PausedForHuman = 1,
    SessionExpired = 2,
    RepairSucceeded = 3,
    Failed = 4,
}

/// <summary>
/// Host-owned definition of a scheduled read-only portal check-in attached to a
/// <see cref="PortalAccountRecord"/>. Metadata only — never stores credentials or session state.
/// </summary>
public sealed record PortalCheckInDefinition
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid PortalAccountId { get; init; }
    public string Name { get; init; } = "";
    public string TargetUrlOrRoute { get; init; } = "";
    public string ReadGoalDescription { get; init; } = "";
    public PortalCheckInSchedule Schedule { get; init; } = PortalCheckInSchedule.Weekly;
    public int? QuietHoursStartLocalHour { get; init; } = 22;
    public int? QuietHoursEndLocalHour { get; init; } = 7;
    public int JitterMinutes { get; init; } = 15;
    public PortalCheckInTransport Transport { get; init; } = PortalCheckInTransport.LearnedBrowserProcedure;
    public string? OAuthConnectorId { get; init; }
    public PortalCheckInDeltaPolicy DeltaPolicy { get; init; } = PortalCheckInDeltaPolicy.NotifyOnAnyChange;

    /// <summary>
    /// Optional JSON rule, e.g. <c>{"containsAny":["failed","past due","overdue"],"numericDeltaPercent":10}</c>.
    /// </summary>
    public string? ThresholdRuleJson { get; init; }

    /// <summary>Portal Watch v1 invariant: check-ins are strictly read-only.</summary>
    public bool ReadOnly { get; init; } = true;

    public bool IsEnabled { get; init; } = true;
    public DateTime? LastRunUtc { get; init; }
    public DateTime? NextRunAfterUtc { get; init; }
    public long Version { get; init; } = 1;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? DeletedAtUtc { get; init; }
}

/// <summary>
/// Device-local execution receipt for a scheduled or manual portal check-in run.
/// Carries scrubbed summary evidence and optional ManagedScratch screenshot reference.
/// </summary>
public sealed record PortalCheckInReceipt
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid CheckInId { get; init; }
    public Guid PortalAccountId { get; init; }
    public DateTime ExecutedAtUtc { get; init; } = DateTime.UtcNow;
    public PortalCheckInOutcome Outcome { get; init; }
    public IReadOnlyDictionary<string, string> ExtractedFacts { get; init; } = new Dictionary<string, string>();
    public string? DiffSummary { get; init; }
    public string? TextExcerpt { get; init; }
    public string? ScreenshotPath { get; init; }
    public string? SourceUrl { get; init; }
    public string? FailureOrBarrierReason { get; init; }
    public bool HasMaterialChange { get; init; }
    public bool ShouldSurfaceOnToday { get; init; }
    public bool UsedLlm { get; init; }
    public int ProcedureRevision { get; init; }
}
