using System.Text.Json;

namespace SwarmCore.Abstractions.Ontology;

/// <summary>
/// Canonical handle for any concrete business or personal record across Talavine hosts.
/// </summary>
public sealed record ObjectRef(string Scope, string TypeId, string RecordId, string? Version = null)
{
    public string ToCanonicalString() => $"{Scope}:{TypeId}:{RecordId}";

    public static bool TryParse(string? raw, out ObjectRef? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        var first = trimmed.IndexOf(':');
        if (first <= 0)
            return false;

        var second = trimmed.IndexOf(':', first + 1);
        if (second <= first + 1 || second >= trimmed.Length - 1)
            return false;

        var scope = trimmed[..first];
        var typeId = trimmed[(first + 1)..second];
        var remainder = trimmed[(second + 1)..];
        var at = remainder.IndexOf('@');
        string recordId;
        string? version = null;
        if (at > 0 && at < remainder.Length - 1)
        {
            recordId = remainder[..at];
            version = remainder[(at + 1)..];
        }
        else
        {
            recordId = remainder;
        }

        if (string.IsNullOrWhiteSpace(scope) || string.IsNullOrWhiteSpace(typeId) || string.IsNullOrWhiteSpace(recordId))
            return false;

        result = new ObjectRef(scope, typeId, recordId, version);
        return true;
    }
}

/// <summary>
/// Host-neutral source citation carried on hydrated object views and rule decisions.
/// </summary>
public sealed record ObjectSourceRef(
    string Kind,
    string? RecordId = null,
    string? AccountId = null,
    string? Uri = null,
    string? Title = null,
    string? Quote = null,
    string? ContentFingerprint = null,
    DateTimeOffset? ObservedAt = null);

public sealed record ObjectFieldSchema(
    string Name,
    string Type,
    string Label,
    bool Required = false,
    bool ReadOnly = false,
    IReadOnlyList<string>? EnumValues = null,
    string? TargetTypeId = null);

public sealed record ObjectLinkSchema(
    string Name,
    string TargetTypeId,
    string Label,
    bool Many = false);

public sealed record ObjectLifecycleSchema(
    string StatusField,
    IReadOnlyList<string> States,
    IReadOnlyDictionary<string, IReadOnlyList<string>> AllowedTransitions)
{
    public bool CanTransition(string? fromState, string? toState)
    {
        if (string.IsNullOrWhiteSpace(fromState) || string.IsNullOrWhiteSpace(toState))
            return false;
        if (string.Equals(fromState, toState, StringComparison.Ordinal))
            return true;
        return AllowedTransitions.TryGetValue(fromState, out var allowed)
            && allowed.Contains(toState, StringComparer.Ordinal);
    }
}

public sealed record ObjectTypeSchema(
    string TypeId,
    string Label,
    IReadOnlyList<ObjectFieldSchema> Fields,
    ObjectLifecycleSchema? Lifecycle = null,
    IReadOnlyList<ObjectLinkSchema>? Links = null);

public sealed record ObjectLinkInstance(
    string LinkName,
    ObjectRef Target,
    string? DisplayName = null);

public sealed record ObjectView(
    ObjectRef Ref,
    string DisplayName,
    string? State,
    IReadOnlyDictionary<string, JsonElement> Fields,
    IReadOnlyList<ObjectLinkInstance> Links,
    IReadOnlyList<ObjectSourceRef> Sources,
    DateTimeOffset? FetchedAtUtc = null);

/// <summary>
/// Lists built-in and tenant/host-defined object schemas within a scope.
/// </summary>
public interface IOntologyRegistry
{
    Task<IReadOnlyList<ObjectTypeSchema>> ListTypesAsync(string? scope = null, CancellationToken ct = default);
    Task<ObjectTypeSchema?> GetTypeAsync(string typeId, string? scope = null, CancellationToken ct = default);
}

/// <summary>
/// Hydrates one exact <see cref="ObjectView"/> under the caller's current authority.
/// </summary>
public interface IObjectViewProvider
{
    Task<ObjectView?> GetObjectViewAsync(ObjectRef objectRef, CancellationToken ct = default);
}
