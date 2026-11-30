using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SwarmCore.Scripting.Extensions;

public sealed record ExtensionPackage(string SdkVersion, string Id, int Version, string Label, string[] Roles, ExtensionTable[] Tables);
public sealed record ExtensionTable(string Id, string Label, ExtensionField[] Fields, ExtensionFunction[] Functions);
public sealed record ExtensionField(string Id, string Label, string Type, bool Required = false);
public sealed record ExtensionFunction(string Id, string Label, ExtensionAction[] Actions);
// A condition compares a field to a literal; assignments can set a literal or add a decimal.
public sealed record ExtensionAction(string Op, string Field, JsonElement Value, string? WhenField = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement WhenEquals = default);

/// <summary>Portable, finite SDK. Never compiles code or performs IO. Hosts own authority and commits.</summary>
public static class ExtensionSdk
{
    public const string Version = "1.0";
    public const int MaxBytes = 65536, MaxText = 2000, MaxPage = 50;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 16
    };
    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
    private static void Id(string? id) => Require(id is not null && Regex.IsMatch(id, @"\A[a-z][a-z0-9_-]{0,47}\z", RegexOptions.CultureInvariant), "Stable IDs must be lowercase identifiers, 1–48 characters.");
    private static void Label(string? label) => Require(!string.IsNullOrWhiteSpace(label) && label.Length <= 100, "Labels must contain 1–100 characters.");
    private static void Unique(IEnumerable<string> ids) => Require(ids.Distinct(StringComparer.Ordinal).Count() == ids.Count(), "Duplicate stable ID.");

    public static ExtensionPackage Parse(string json)
    {
        Require(json is not null && Encoding.UTF8.GetByteCount(json) <= MaxBytes, "Package exceeds 64 KiB.");
        try
        {
            using var doc = JsonDocument.Parse(json!, new JsonDocumentOptions { MaxDepth = 16 });
            RejectDuplicates(doc.RootElement);
            var package = JsonSerializer.Deserialize<ExtensionPackage>(json!, Json) ?? throw new InvalidOperationException("Package is empty.");
            Validate(package);
            Require(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(package, Json)) <= MaxBytes, "Normalized package exceeds 64 KiB. Reduce text or declarations.");
            return package;
        }
        catch (JsonException ex) { throw new InvalidOperationException("Invalid SDK JSON: " + ex.Message, ex); }
    }
    private static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject()) { Require(names.Add(p.Name), "Duplicate JSON property: " + p.Name); RejectDuplicates(p.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var v in value.EnumerateArray()) RejectDuplicates(v);
    }
    public static void Validate(ExtensionPackage p)
    {
        Require(p.SdkVersion == Version, "Unsupported SDK version. Supported: 1.0.");
        Id(p.Id); Label(p.Label); Require(p.Version > 0, "Version must be positive.");
        Require(p.Roles is { Length: > 0 and <= 10 }, "Declare 1–10 existing CRM roles.");
        foreach (var role in p.Roles) Require(role is not null && role.Length is > 0 and <= 48, "Invalid role.");
        Unique(p.Roles);
        Require(p.Tables is { Length: > 0 and <= 8 } && p.Tables.All(t => t is not null), "Declare 1–8 non-null tables."); Unique(p.Tables.Select(t => t.Id));
        foreach (var t in p.Tables)
        {
            Id(t.Id); Label(t.Label); Require(t.Fields is { Length: > 0 and <= 32 } && t.Fields.All(f => f is not null), "Declare 1–32 non-null fields per table."); Unique(t.Fields.Select(f => f.Id));
            Require(t.Fields.Count(f => f.Type == "contact" && f.Required) == 1 && t.Fields.Count(f => f.Type == "contact") == 1, "Each table needs exactly one required Contact reference.");
            foreach (var f in t.Fields) { Id(f.Id); Label(f.Label); Require(f.Type is "text" or "decimal" or "boolean" or "date" or "contact", "Unknown field type."); }
            Require(t.Functions is { Length: <= 16 } && t.Functions.All(f => f is not null), "At most 16 non-null functions per table."); Unique(t.Functions.Select(f => f.Id));
            foreach (var f in t.Functions)
            {
                Id(f.Id); Label(f.Label); Require(f.Actions is { Length: > 0 and <= 32 } && f.Actions.All(a => a is not null), "Declare 1–32 non-null actions per function.");
                foreach (var a in f.Actions)
                {
                    var target = t.Fields.SingleOrDefault(x => x.Id == a.Field);
                    Require(target is not null && target.Type != "contact", "Functions may only mutate declared non-Contact fields.");
                    Require(a.Op is "set" or "add", "Unknown action opcode.");
                    Require(a.Op != "add" || target!.Type == "decimal", "add requires a decimal field.");
                    CheckValue(target!, a.Value, a.Op == "add");
                    Require((a.WhenField is null) == (a.WhenEquals.ValueKind == JsonValueKind.Undefined), "Conditions need both whenField and whenEquals.");
                    if (a.WhenField is not null)
                    {
                        var condition = t.Fields.SingleOrDefault(x => x.Id == a.WhenField);
                        Require(condition is not null, "Unknown condition field."); CheckValue(condition!, a.WhenEquals);
                    }
                }
            }
        }
        // The stored representation must satisfy the same limit when a later host reads it.
        Require(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(p, Json)) <= MaxBytes,
            "Serialized package exceeds 64 KiB. Shorten labels or action values.");
    }
    public static void Compatible(ExtensionPackage old, ExtensionPackage next)
    {
        Validate(next); Require(next.Id == old.Id && next.Version > old.Version, "Upgrade must retain the package ID and increase version.");
        foreach (var table in old.Tables)
        {
            var t = next.Tables.SingleOrDefault(x => x.Id == table.Id); Require(t is not null, "Table removal is not supported.");
            foreach (var field in table.Fields)
            {
                var f = t!.Fields.SingleOrDefault(x => x.Id == field.Id);
                Require(f is not null && f.Type == field.Type && (!f.Required || field.Required), "Field removal, type changes and new required constraints are not supported.");
            }
            Require(t!.Fields.Where(f => table.Fields.All(x => x.Id != f.Id)).All(f => !f.Required), "New fields must be optional.");
            Require(table.Functions.All(f => t.Functions.Any(x => x.Id == f.Id)), "Function removal is not supported.");
        }
    }
    public static void CheckValue(ExtensionField f, JsonElement v, bool forceRequired = false)
    {
        if (v.ValueKind == JsonValueKind.Null) { Require(!f.Required && !forceRequired, f.Label + " is required."); return; }
        var valid = f.Type switch
        {
            "text" => v.ValueKind == JsonValueKind.String && v.GetString()!.Length <= MaxText && (!f.Required || !string.IsNullOrWhiteSpace(v.GetString())),
            "decimal" => v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n) && n is >= -1000000000000m and <= 1000000000000m,
            "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "date" => v.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(v.GetString(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _),
            "contact" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var id) && id > 0,
            _ => false
        };
        Require(valid, "Invalid value for " + f.Label + " (" + f.Type + ").");
    }
    public static void Values(ExtensionTable t, IReadOnlyDictionary<string, JsonElement> values)
    {
        Require(values.Count <= 32 && values.Keys.All(id => t.Fields.Any(f => f.Id == id)), "Unknown or excessive fields.");
        foreach (var f in t.Fields) CheckValue(f, values.GetValueOrDefault(f.Id, JsonSerializer.SerializeToElement<object?>(null)));
    }
    public static Dictionary<string, JsonElement> Execute(ExtensionTable table, string functionId, IReadOnlyDictionary<string, JsonElement> values)
    {
        Values(table, values);
        var function = table.Functions.SingleOrDefault(f => f.Id == functionId) ?? throw new InvalidOperationException("Unknown function.");
        var result = values.ToDictionary(x => x.Key, x => x.Value.Clone());
        foreach (var a in function.Actions)
        {
            if (a.WhenField is not null && !JsonElement.DeepEquals(result.GetValueOrDefault(a.WhenField, JsonSerializer.SerializeToElement<object?>(null)), a.WhenEquals)) continue;
            result[a.Field] = a.Op switch
            {
                "set" => a.Value.Clone(),
                "add" => JsonSerializer.SerializeToElement(checked((result.TryGetValue(a.Field, out var prior) && prior.ValueKind != JsonValueKind.Null ? prior.GetDecimal() : 0) + a.Value.GetDecimal())),
                _ => throw new InvalidOperationException("Unknown action opcode.")
            };
        }
        Values(table, result); return result;
    }
}
