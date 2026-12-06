using System.Text.RegularExpressions;
using SwarmCore.Agent.Procedures;

namespace SwarmCore.Coding.Procedures;

/// <summary>A host-learned, anchored phrase. Only complete, single-token slots can vary.</summary>
internal static partial class CrystalPromptPattern
{
    [GeneratedRegex(@"[A-Za-z0-9_][A-Za-z0-9_-]*", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    internal static string? Infer(IReadOnlyList<CrystalVerifiedTrace> traces, Dictionary<string, string> signatures)
    {
        var patterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var observations = signatures.Select(entry => (Name: entry.Value,
            Values: entry.Key[(entry.Key.IndexOf('|') + 1)..].Split('\u001f'))).ToArray();
        for (var i = 0; i < traces.Count; i++)
        {
            var prompt = CrystalCommandRouter.NormalizeCommandAlias(traces[i].PromptText);
            if (prompt.Length is < 3 or > 160 || prompt.IndexOfAny(['{', '}']) >= 0) return null;
            var used = new HashSet<string>();
            var pattern = Word().Replace(prompt, match =>
            {
                var slots = observations.Where(o => o.Values[i].Equals(match.Value, StringComparison.Ordinal)).ToArray();
                if (slots.Length != 1) return match.Value;
                used.Add(slots[0].Name);
                return "{{" + slots[0].Name + "}}";
            });
            if (used.Count != observations.Length || !Word().IsMatch(Placeholder().Replace(pattern, ""))) return null;
            patterns.Add(pattern);
        }
        return patterns.Count == 1 ? patterns.Single() : null;
    }

    [GeneratedRegex(@"\{\{([a-zA-Z_][a-zA-Z0-9_]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    internal static Dictionary<string, string>? Match(string template, string prompt)
    {
        if (template.Length > 160 || prompt.Length > 256) return null;
        var parts = Placeholder().Matches(template);
        var regex = new System.Text.StringBuilder(@"\A");
        var offset = 0;
        foreach (Match part in parts)
        {
            regex.Append(Regex.Escape(template[offset..part.Index])).Append("([a-zA-Z0-9_][a-zA-Z0-9_-]{0,79})");
            offset = part.Index + part.Length;
        }
        regex.Append(Regex.Escape(template[offset..])).Append(@"\z");
        var match = Regex.Match(CrystalCommandRouter.NormalizeCommandAlias(prompt), regex.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (!match.Success) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < parts.Count; i++)
        {
            var key = parts[i].Groups[1].Value;
            var value = match.Groups[i + 1].Value;
            if (values.TryGetValue(key, out var prior) && prior != value) return null;
            values[key] = value;
        }
        return values;
    }

    // Only split on explicit instruction boundaries. A condition, negation or modifier stays in its clause.
    [GeneratedRegex(@"(?:;\s*(?:then\s+)?|\.\s+(?:then\s+)?|\s*,\s*then\s+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex ClauseBoundary();

    internal static string[] Clauses(string prompt) => ClauseBoundary().Split(prompt.Trim())
        .Select(c => c.Trim().TrimEnd('.')).Where(c => c.Length >= 3).ToArray();
}
