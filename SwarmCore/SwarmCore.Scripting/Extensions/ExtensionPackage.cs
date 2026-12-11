using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Ontology;

namespace SwarmCore.Scripting.Extensions;

public sealed record ExtensionPackage(string SdkVersion, string Id, int Version, string Label, string[] Roles, ExtensionTable[] Tables);

public sealed record ExtensionLifecycle(
    string StatusField,
    IReadOnlyDictionary<string, string[]> AllowedTransitions);

public sealed record ExtensionRule(
    string Id,
    string Label,
    string Effect,
    ObjectPredicate When,
    string? Message = null);

public sealed record ExtensionTable(
    string Id,
    string Label,
    ExtensionField[] Fields,
    ExtensionFunction[] Functions,
    ExtensionLifecycle? Lifecycle = null,
    ExtensionRule[]? Rules = null);

public sealed record ExtensionField(
    string Id,
    string Label,
    string Type,
    bool Required = false,
    string[]? Options = null,
    string? TargetTable = null);

public sealed record ExtensionFunction(
    string Id,
    string Label,
    ExtensionAction[] Actions,
    string[]? AllowedStates = null,
    ExtensionRule[]? Rules = null);

// A condition compares a field to a literal (v1) or evaluates an ObjectPredicate (v2); assignments can set a literal or add a decimal.
public sealed record ExtensionAction(
    string Op,
    string Field,
    JsonElement Value,
    string? WhenField = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement WhenEquals = default,
    ObjectPredicate? When = null);

/// <summary>Portable, finite SDK. Never compiles code or performs IO. Hosts own authority and commits.</summary>
public static class ExtensionSdk
{
    public const string Version = "1.0";
    public const string VersionV2 = "2.0";
    public const int MaxBytes = 65536, MaxText = 2000, MaxPage = 50, MaxRules = 16, MaxEnumOptions = 32;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16,
    };

    private static readonly HashSet<string> BuiltInLinkTargets = new(["contact", "company", "deal"], StringComparer.Ordinal);

    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }

    private static void Id(string? id)
        => Require(id is not null && Regex.IsMatch(id, @"\A[a-z][a-z0-9_-]{0,47}\z", RegexOptions.CultureInvariant),
            "Stable IDs must be lowercase identifiers, 1–48 characters.");

    private static void Label(string? label)
        => Require(!string.IsNullOrWhiteSpace(label) && label.Length <= 100, "Labels must contain 1–100 characters.");

    private static void Unique(IEnumerable<string> ids)
        => Require(ids.Distinct(StringComparer.Ordinal).Count() == ids.Count(), "Duplicate stable ID.");

    public static ExtensionPackage Parse(string json)
    {
        Require(json is not null && Encoding.UTF8.GetByteCount(json) <= MaxBytes, "Package exceeds 64 KiB.");
        try
        {
            using var doc = JsonDocument.Parse(json!, new JsonDocumentOptions { MaxDepth = 16 });
            RejectDuplicates(doc.RootElement);
            var package = JsonSerializer.Deserialize<ExtensionPackage>(json!, Json)
                ?? throw new InvalidOperationException("Package is empty.");
            Validate(package);
            Require(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(package, Json)) <= MaxBytes,
                "Normalized package exceeds 64 KiB. Reduce text or declarations.");
            return package;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Invalid SDK JSON: " + ex.Message, ex);
        }
    }

    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject())
            {
                Require(names.Add(p.Name), "Duplicate JSON property: " + p.Name);
                RejectDuplicates(p.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in value.EnumerateArray())
                RejectDuplicates(v);
        }
    }

    public static void Validate(ExtensionPackage p)
    {
        Require(p.SdkVersion is Version or VersionV2, "Unsupported SDK version. Supported: 1.0, 2.0.");
        var isV2 = p.SdkVersion == VersionV2;
        Id(p.Id);
        Label(p.Label);
        Require(p.Version > 0, "Version must be positive.");
        Require(p.Roles is { Length: > 0 and <= 10 }, "Declare 1–10 existing CRM roles.");
        foreach (var role in p.Roles)
            Require(role is not null && role.Length is > 0 and <= 48, "Invalid role.");
        Unique(p.Roles);

        Require(p.Tables is { Length: > 0 and <= 8 } && p.Tables.All(t => t is not null), "Declare 1–8 non-null tables.");
        Unique(p.Tables.Select(t => t.Id));
        var tableIds = p.Tables.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var t in p.Tables)
        {
            Id(t.Id);
            Label(t.Label);
            Require(t.Fields is { Length: > 0 and <= 32 } && t.Fields.All(f => f is not null),
                "Declare 1–32 non-null fields per table.");
            Unique(t.Fields.Select(f => f.Id));
            Require(t.Fields.Count(f => f.Type == "contact" && f.Required) == 1 && t.Fields.Count(f => f.Type == "contact") == 1,
                "Each table needs exactly one required Contact reference.");

            if (!isV2)
            {
                Require(t.Lifecycle is null && t.Rules is null, "Lifecycle and rules require sdkVersion 2.0.");
            }

            foreach (var f in t.Fields)
            {
                Id(f.Id);
                Label(f.Label);
                if (!isV2)
                {
                    Require(f.Type is "text" or "decimal" or "boolean" or "date" or "contact", "Unknown field type.");
                    Require(f.Options is null && f.TargetTable is null, "Field options and targetTable require sdkVersion 2.0.");
                }
                else
                {
                    Require(f.Type is "text" or "decimal" or "boolean" or "date" or "contact" or "enum" or "link", "Unknown field type.");
                    if (f.Type == "enum")
                    {
                        Require(f.Options is { Length: > 0 and <= MaxEnumOptions },
                            "Enum fields require 1–32 options.");
                        foreach (var opt in f.Options!)
                            Require(!string.IsNullOrWhiteSpace(opt) && opt.Length <= 64, "Enum options must be 1–64 non-whitespace characters.");
                        Unique(f.Options);
                        Require(f.TargetTable is null, "Enum fields cannot specify targetTable.");
                    }
                    else if (f.Type == "link")
                    {
                        Require(f.Options is null, "Link fields cannot specify enum options.");
                        Require(!string.IsNullOrWhiteSpace(f.TargetTable)
                            && (BuiltInLinkTargets.Contains(f.TargetTable!) || tableIds.Contains(f.TargetTable!)),
                            "Link field targetTable must be contact, company, deal, or a table in this package.");
                        Require(!string.Equals(f.TargetTable, t.Id, StringComparison.Ordinal),
                            "Self-referential table links are not supported.");
                    }
                    else
                    {
                        Require(f.Options is null && f.TargetTable is null,
                            "options and targetTable are only valid on enum and link fields.");
                    }
                }
            }

            var declaredFieldIds = t.Fields.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            if (t.Lifecycle is { } lifecycle)
            {
                var statusField = t.Fields.SingleOrDefault(f => f.Id == lifecycle.StatusField);
                Require(statusField is not null && statusField.Type == "enum" && statusField.Options is { Length: > 0 },
                    "Lifecycle statusField must reference a declared enum field.");
                var states = statusField!.Options!.ToHashSet(StringComparer.Ordinal);
                Require(lifecycle.AllowedTransitions is not null, "Lifecycle allowedTransitions is required.");
                foreach (var (from, targets) in lifecycle.AllowedTransitions!)
                {
                    Require(states.Contains(from), $"Lifecycle transition key '{from}' is not a declared enum option.");
                    Require(targets is not null, "Lifecycle transition target list cannot be null.");
                    foreach (var target in targets!)
                        Require(states.Contains(target), $"Lifecycle transition target '{target}' is not a declared enum option.");
                }
            }

            ValidateRules(t.Rules, declaredFieldIds);

            Require(t.Functions is { Length: <= 16 } && t.Functions.All(f => f is not null),
                "At most 16 non-null functions per table.");
            Unique(t.Functions.Select(f => f.Id));
            foreach (var f in t.Functions)
            {
                Id(f.Id);
                Label(f.Label);
                if (!isV2)
                {
                    Require(f.AllowedStates is null && f.Rules is null, "Function allowedStates and rules require sdkVersion 2.0.");
                }
                else
                {
                    if (f.AllowedStates is { Length: > 0 })
                    {
                        Require(t.Lifecycle is not null, "Function allowedStates requires a table lifecycle.");
                        var statusOptions = t.Fields.Single(x => x.Id == t.Lifecycle!.StatusField).Options!;
                        foreach (var state in f.AllowedStates)
                            Require(statusOptions.Contains(state, StringComparer.Ordinal),
                                $"Function allowedState '{state}' is not a valid lifecycle state.");
                    }
                    ValidateRules(f.Rules, declaredFieldIds);
                }

                Require(f.Actions is { Length: > 0 and <= 32 } && f.Actions.All(a => a is not null),
                    "Declare 1–32 non-null actions per function.");
                foreach (var a in f.Actions)
                {
                    var target = t.Fields.SingleOrDefault(x => x.Id == a.Field);
                    Require(target is not null && target.Type != "contact", "Functions may only mutate declared non-Contact fields.");
                    Require(a.Op is "set" or "add", "Unknown action opcode.");
                    Require(a.Op != "add" || target!.Type == "decimal", "add requires a decimal field.");
                    CheckValue(target!, a.Value, a.Op == "add");
                    Require((a.WhenField is null) == (a.WhenEquals.ValueKind == JsonValueKind.Undefined),
                        "Conditions need both whenField and whenEquals.");
                    if (!isV2)
                    {
                        Require(a.When is null, "Action predicate 'when' requires sdkVersion 2.0.");
                    }
                    else if (a.When is not null)
                    {
                        Require(a.WhenField is null, "Cannot mix legacy whenField with v2 when predicate on the same action.");
                        ObjectPredicateEvaluator.Validate(a.When, declaredFieldIds);
                    }

                    if (a.WhenField is not null)
                    {
                        var condition = t.Fields.SingleOrDefault(x => x.Id == a.WhenField);
                        Require(condition is not null, "Unknown condition field.");
                        CheckValue(condition!, a.WhenEquals);
                    }
                }
            }
        }

        // The stored representation must satisfy the same limit when a later host reads it.
        Require(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(p, Json)) <= MaxBytes,
            "Serialized package exceeds 64 KiB. Shorten labels or action values.");
    }

    private static void ValidateRules(ExtensionRule[]? rules, IReadOnlySet<string> declaredFieldIds)
    {
        if (rules is null)
            return;
        Require(rules.Length <= MaxRules && rules.All(r => r is not null), $"At most {MaxRules} non-null rules are allowed.");
        Unique(rules.Select(r => r.Id));
        foreach (var r in rules)
        {
            Id(r.Id);
            Label(r.Label);
            Require(r.Effect is "deny" or "requireApproval" or "alert", "Rule effect must be deny, requireApproval, or alert.");
            Require(r.When is not null, "Rule 'when' predicate is required.");
            ObjectPredicateEvaluator.Validate(r.When!, declaredFieldIds);
            if (r.Message is not null)
                Require(r.Message.Length <= 500, "Rule message must be at most 500 characters.");
        }
    }

    public static void Compatible(ExtensionPackage old, ExtensionPackage next)
    {
        Validate(next);
        Require(next.Id == old.Id && next.Version > old.Version, "Upgrade must retain the package ID and increase version.");
        if (old.SdkVersion == VersionV2)
            Require(next.SdkVersion == VersionV2, "Cannot downgrade an SDK 2.0 package back to 1.0.");

        foreach (var table in old.Tables)
        {
            var t = next.Tables.SingleOrDefault(x => x.Id == table.Id);
            Require(t is not null, "Table removal is not supported.");
            foreach (var field in table.Fields)
            {
                var f = t!.Fields.SingleOrDefault(x => x.Id == field.Id);
                Require(f is not null && f.Type == field.Type && (!f.Required || field.Required),
                    "Field removal, type changes and new required constraints are not supported.");
                if (field.Type == "enum")
                {
                    var nextOptions = f!.Options ?? [];
                    Require(field.Options!.All(opt => nextOptions.Contains(opt, StringComparer.Ordinal)),
                        "Removing existing enum options is not supported.");
                }
                if (field.Type == "link")
                {
                    Require(string.Equals(field.TargetTable, f!.TargetTable, StringComparison.Ordinal),
                        "Changing a link field's targetTable is not supported.");
                }
            }
            Require(t!.Fields.Where(f => table.Fields.All(x => x.Id != f.Id)).All(f => !f.Required),
                "New fields must be optional.");
            Require(table.Functions.All(f => t.Functions.Any(x => x.Id == f.Id)),
                "Function removal is not supported.");
        }
    }

    public static void CheckValue(ExtensionField f, JsonElement v, bool forceRequired = false)
    {
        if (v.ValueKind == JsonValueKind.Null)
        {
            Require(!f.Required && !forceRequired, f.Label + " is required.");
            return;
        }
        var valid = f.Type switch
        {
            "text" => v.ValueKind == JsonValueKind.String && v.GetString()!.Length <= MaxText && (!f.Required || !string.IsNullOrWhiteSpace(v.GetString())),
            "decimal" => v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n) && n is >= -1000000000000m and <= 1000000000000m,
            "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "date" => v.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(v.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            "contact" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var id) && id > 0,
            "enum" => v.ValueKind == JsonValueKind.String && f.Options is not null && f.Options.Contains(v.GetString(), StringComparer.Ordinal),
            "link" => IsValidLinkValue(f.TargetTable, v),
            _ => false,
        };
        Require(valid, "Invalid value for " + f.Label + " (" + f.Type + ").");
    }

    private static bool IsValidLinkValue(string? targetTable, JsonElement v)
    {
        if (targetTable is not null && BuiltInLinkTargets.Contains(targetTable))
            return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var id) && id > 0;
        return v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var guid) && guid != Guid.Empty;
    }

    public static void Values(ExtensionTable t, IReadOnlyDictionary<string, JsonElement> values)
    {
        Require(values.Count <= 32 && values.Keys.All(id => t.Fields.Any(f => f.Id == id)), "Unknown or excessive fields.");
        foreach (var f in t.Fields)
            CheckValue(f, values.GetValueOrDefault(f.Id, JsonSerializer.SerializeToElement<object?>(null)));
    }

    public static ObjectRuleDecision EvaluateRules(
        ExtensionTable table,
        string? functionId,
        IReadOnlyDictionary<string, JsonElement> values,
        DateTimeOffset? utcNow = null)
    {
        var now = utcNow ?? DateTimeOffset.UtcNow;
        ExtensionFunction? fn = null;
        if (!string.IsNullOrWhiteSpace(functionId))
        {
            fn = table.Functions.SingleOrDefault(f => f.Id == functionId);
            if (fn is null)
                return ObjectRuleDecision.Denied("unknown_function", "Unknown extension function.");

            if (fn.AllowedStates is { Length: > 0 } && table.Lifecycle is { } lifecycle)
            {
                var currentState = values.TryGetValue(lifecycle.StatusField, out var stateEl) && stateEl.ValueKind == JsonValueKind.String
                    ? stateEl.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(currentState) || !fn.AllowedStates.Contains(currentState, StringComparer.Ordinal))
                {
                    return ObjectRuleDecision.Denied(
                        "invalid_state",
                        $"Function '{fn.Label}' is not allowed while '{lifecycle.StatusField}' is '{currentState ?? "(unset)"}'.");
                }
            }
        }

        var allRules = (fn?.Rules ?? []).Concat(table.Rules ?? []);
        ObjectRuleDecision? approvalDecision = null;
        foreach (var rule in allRules)
        {
            if (!ObjectPredicateEvaluator.Evaluate(rule.When, values, now))
                continue;

            var reason = string.IsNullOrWhiteSpace(rule.Message) ? rule.Label : rule.Message!;
            if (rule.Effect == "deny")
                return ObjectRuleDecision.Denied(rule.Id, reason);
            if (rule.Effect == "requireApproval" && approvalDecision is null)
                approvalDecision = ObjectRuleDecision.RequiresApproval(rule.Id, reason);
        }

        return approvalDecision ?? ObjectRuleDecision.Allowed();
    }

    public static IReadOnlyList<ExtensionRule> EvaluateAlerts(
        ExtensionTable table,
        IReadOnlyDictionary<string, JsonElement> values,
        DateTimeOffset? utcNow = null)
    {
        if (table.Rules is null || table.Rules.Length == 0)
            return [];
        var now = utcNow ?? DateTimeOffset.UtcNow;
        return table.Rules
            .Where(r => r.Effect == "alert" && ObjectPredicateEvaluator.Evaluate(r.When, values, now))
            .ToArray();
    }

    public static Dictionary<string, JsonElement> Execute(
        ExtensionTable table,
        string functionId,
        IReadOnlyDictionary<string, JsonElement> values)
        => Execute(table, functionId, values, utcNow: null);

    public static Dictionary<string, JsonElement> Execute(
        ExtensionTable table,
        string functionId,
        IReadOnlyDictionary<string, JsonElement> values,
        DateTimeOffset? utcNow)
    {
        Values(table, values);
        var function = table.Functions.SingleOrDefault(f => f.Id == functionId)
            ?? throw new InvalidOperationException("Unknown function.");

        var now = utcNow ?? DateTimeOffset.UtcNow;
        var decision = EvaluateRules(table, functionId, values, now);
        if (decision.IsDenied)
            throw new InvalidOperationException(decision.Reason ?? "Blocked by extension rule.");

        var result = values.ToDictionary(x => x.Key, x => x.Value.Clone());
        var previousState = table.Lifecycle is not null
            && result.TryGetValue(table.Lifecycle.StatusField, out var priorStateEl)
            && priorStateEl.ValueKind == JsonValueKind.String
                ? priorStateEl.GetString()
                : null;

        foreach (var a in function.Actions)
        {
            if (a.When is not null && !ObjectPredicateEvaluator.Evaluate(a.When, result, now))
                continue;
            if (a.WhenField is not null && !JsonElement.DeepEquals(
                    result.GetValueOrDefault(a.WhenField, JsonSerializer.SerializeToElement<object?>(null)),
                    a.WhenEquals))
                continue;

            result[a.Field] = a.Op switch
            {
                "set" => a.Value.Clone(),
                "add" => JsonSerializer.SerializeToElement(checked((result.TryGetValue(a.Field, out var prior) && prior.ValueKind != JsonValueKind.Null ? prior.GetDecimal() : 0) + a.Value.GetDecimal())),
                _ => throw new InvalidOperationException("Unknown action opcode.")
            };
        }

        if (table.Lifecycle is { } lifecycle && !string.IsNullOrWhiteSpace(previousState))
        {
            var nextState = result.TryGetValue(lifecycle.StatusField, out var nextEl) && nextEl.ValueKind == JsonValueKind.String
                ? nextEl.GetString()
                : null;
            if (!string.Equals(previousState, nextState, StringComparison.Ordinal))
            {
                var allowed = lifecycle.AllowedTransitions.TryGetValue(previousState, out var targets)
                    && nextState is not null
                    && targets.Contains(nextState, StringComparer.Ordinal);
                Require(allowed, $"Lifecycle transition from '{previousState}' to '{nextState ?? "(unset)"}' is not allowed.");
            }
        }

        Values(table, result);
        return result;
    }
}
