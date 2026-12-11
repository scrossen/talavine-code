using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwarmCore.Abstractions.Ontology;

/// <summary>
/// Bounded, non-executable predicate expression evaluated deterministically over object fields.
/// </summary>
public sealed record ObjectPredicate(
    string Op,
    string? Field = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Value = default,
    IReadOnlyList<ObjectPredicate>? Clauses = null,
    string? CompareOp = null);

public static class ObjectPredicateEvaluator
{
    public const int MaxDepth = 3;
    public const int MaxClauses = 16;
    public const int MaxInValues = 64;

    private static readonly JsonElement NullElement = JsonSerializer.SerializeToElement<object?>(null);

    public static void Validate(ObjectPredicate predicate, IReadOnlySet<string>? allowedFields = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var clauseCount = 0;
        ValidateNode(predicate, depth: 1, ref clauseCount, allowedFields);
    }

    public static bool Evaluate(
        ObjectPredicate predicate,
        IReadOnlyDictionary<string, JsonElement> fields,
        DateTimeOffset? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(fields);
        var now = (utcNow ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var clauseCount = 0;
        ValidateNode(predicate, depth: 1, ref clauseCount, allowedFields: null);
        return EvaluateNode(predicate, fields, now);
    }

    private static void ValidateNode(
        ObjectPredicate node,
        int depth,
        ref int clauseCount,
        IReadOnlySet<string>? allowedFields)
    {
        if (depth > MaxDepth)
            throw new InvalidOperationException($"Predicate depth exceeds maximum of {MaxDepth}.");

        clauseCount++;
        if (clauseCount > MaxClauses)
            throw new InvalidOperationException($"Predicate clause count exceeds maximum of {MaxClauses}.");

        if (string.IsNullOrWhiteSpace(node.Op))
            throw new InvalidOperationException("Predicate op is required.");

        switch (node.Op)
        {
            case "all":
            case "any":
                if (node.Field is not null)
                    throw new InvalidOperationException($"Logical predicate '{node.Op}' cannot specify a field.");
                if (node.Clauses is null || node.Clauses.Count == 0)
                    throw new InvalidOperationException($"Logical predicate '{node.Op}' requires at least one clause.");
                foreach (var child in node.Clauses)
                {
                    if (child is null)
                        throw new InvalidOperationException($"Logical predicate '{node.Op}' cannot contain null clauses.");
                    ValidateNode(child, depth + 1, ref clauseCount, allowedFields);
                }
                break;

            case "eq":
            case "neq":
            case "gt":
            case "gte":
            case "lt":
            case "lte":
                ValidateLeafHeader(node, allowedFields);
                if (node.Value.ValueKind == JsonValueKind.Undefined)
                    throw new InvalidOperationException($"Predicate '{node.Op}' requires a value.");
                break;

            case "in":
                ValidateLeafHeader(node, allowedFields);
                if (node.Value.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("Predicate 'in' requires an array value.");
                if (node.Value.GetArrayLength() > MaxInValues)
                    throw new InvalidOperationException($"Predicate 'in' exceeds maximum of {MaxInValues} items.");
                break;

            case "isSet":
                ValidateLeafHeader(node, allowedFields);
                if (node.Value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException("Predicate 'isSet' accepts only an optional boolean value.");
                break;

            case "daysSince":
                ValidateLeafHeader(node, allowedFields);
                if (node.Value.ValueKind != JsonValueKind.Number || !node.Value.TryGetDouble(out var days) || !double.IsFinite(days))
                    throw new InvalidOperationException("Predicate 'daysSince' requires a finite numeric threshold.");
                if (node.CompareOp is not (null or "gt" or "gte" or "lt" or "lte" or "eq" or "neq"))
                    throw new InvalidOperationException($"Unsupported daysSince compareOp '{node.CompareOp}'.");
                break;

            default:
                throw new InvalidOperationException($"Unsupported predicate operator '{node.Op}'.");
        }
    }

    private static void ValidateLeafHeader(ObjectPredicate node, IReadOnlySet<string>? allowedFields)
    {
        if (string.IsNullOrWhiteSpace(node.Field))
            throw new InvalidOperationException($"Predicate '{node.Op}' requires a field.");
        if (node.Clauses is { Count: > 0 })
            throw new InvalidOperationException($"Leaf predicate '{node.Op}' cannot have child clauses.");
        if (allowedFields is not null && !allowedFields.Contains(node.Field))
            throw new InvalidOperationException($"Unknown predicate field '{node.Field}'.");
    }

    private static bool EvaluateNode(
        ObjectPredicate node,
        IReadOnlyDictionary<string, JsonElement> fields,
        DateTimeOffset utcNow)
    {
        switch (node.Op)
        {
            case "all":
                foreach (var child in node.Clauses!)
                {
                    if (!EvaluateNode(child, fields, utcNow))
                        return false;
                }
                return true;

            case "any":
                foreach (var child in node.Clauses!)
                {
                    if (EvaluateNode(child, fields, utcNow))
                        return true;
                }
                return false;

            case "isSet":
            {
                var actual = GetField(fields, node.Field!);
                var isSet = actual.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                    && (actual.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(actual.GetString()));
                var expected = node.Value.ValueKind == JsonValueKind.False ? false : true;
                return isSet == expected;
            }

            case "eq":
                return ValuesEqual(GetField(fields, node.Field!), node.Value);

            case "neq":
                return !ValuesEqual(GetField(fields, node.Field!), node.Value);

            case "gt":
            case "gte":
            case "lt":
            case "lte":
                return CompareValues(GetField(fields, node.Field!), node.Value, node.Op);

            case "in":
            {
                var actual = GetField(fields, node.Field!);
                foreach (var item in node.Value.EnumerateArray())
                {
                    if (ValuesEqual(actual, item))
                        return true;
                }
                return false;
            }

            case "daysSince":
            {
                var actual = GetField(fields, node.Field!);
                if (!TryParseUtcTimestamp(actual, out var recordedUtc))
                    return false;
                var elapsedDays = (utcNow - recordedUtc).TotalDays;
                var threshold = node.Value.GetDouble();
                var cmp = node.CompareOp ?? "gte";
                return CompareDoubles(elapsedDays, threshold, cmp);
            }

            default:
                return false;
        }
    }

    private static JsonElement GetField(IReadOnlyDictionary<string, JsonElement> fields, string field)
        => fields.TryGetValue(field, out var value) ? value : NullElement;

    public static bool ValuesEqual(JsonElement left, JsonElement right)
    {
        var leftNull = left.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
        var rightNull = right.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
        if (leftNull || rightNull)
            return leftNull == rightNull;

        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
        {
            if (left.TryGetDecimal(out var ld) && right.TryGetDecimal(out var rd))
                return ld == rd;
            if (left.TryGetDouble(out var lf) && right.TryGetDouble(out var rf))
                return lf.Equals(rf);
        }

        if (left.ValueKind == JsonValueKind.String && right.ValueKind == JsonValueKind.String)
            return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);

        if (left.ValueKind is JsonValueKind.True or JsonValueKind.False
            && right.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return left.GetBoolean() == right.GetBoolean();

        return JsonElement.DeepEquals(left, right);
    }

    private static bool CompareValues(JsonElement left, JsonElement right, string op)
    {
        if (left.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || right.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return false;

        int cmp;
        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
        {
            if (left.TryGetDecimal(out var ld) && right.TryGetDecimal(out var rd))
                cmp = ld.CompareTo(rd);
            else if (left.TryGetDouble(out var lf) && right.TryGetDouble(out var rf) && double.IsFinite(lf) && double.IsFinite(rf))
                cmp = lf.CompareTo(rf);
            else
                return false;
        }
        else if (left.ValueKind == JsonValueKind.String && right.ValueKind == JsonValueKind.String)
        {
            if (TryParseUtcTimestamp(left, out var lt) && TryParseUtcTimestamp(right, out var rt))
                cmp = lt.CompareTo(rt);
            else
                cmp = string.CompareOrdinal(left.GetString(), right.GetString());
        }
        else
        {
            return false;
        }

        return op switch
        {
            "gt" => cmp > 0,
            "gte" => cmp >= 0,
            "lt" => cmp < 0,
            "lte" => cmp <= 0,
            _ => false,
        };
    }

    private static bool CompareDoubles(double left, double right, string op) => op switch
    {
        "gt" => left > right,
        "gte" => left >= right,
        "lt" => left < right,
        "lte" => left <= right,
        "eq" => Math.Abs(left - right) < 1e-9,
        "neq" => Math.Abs(left - right) >= 1e-9,
        _ => false,
    };

    private static bool TryParseUtcTimestamp(JsonElement element, out DateTimeOffset utc)
    {
        utc = default;
        if (element.ValueKind != JsonValueKind.String)
            return false;
        var text = element.GetString();
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            utc = new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero);
            return true;
        }
        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out utc);
    }
}
