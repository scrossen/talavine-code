using SwarmCore.Coding.Extensions;

namespace SwarmCore.Coding.Actions;

/// <summary>
/// Parses <c>/crystal-id [key=value ...]</c> or positional arguments for zero-token slash invocation
/// shared by Desktop and CLI hosts.
/// </summary>
public static class CodingActionSlashParser
{
    public static bool TryMatch(
        string text,
        IReadOnlyList<CodingActionResolved> actions,
        out CodingActionResolved? matched,
        out Dictionary<string, string> arguments)
    {
        matched = null;
        arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!CustomCommandCatalog.TryParseInvocation(text, out var name, out var rawArgs))
            return false;

        // Project scope takes precedence over Global if both share an id.
        var candidate = actions.FirstOrDefault(a => a.SupportsSlash && a.Scope == CodingActionScope.Project && string.Equals(a.Id, name, StringComparison.OrdinalIgnoreCase))
            ?? actions.FirstOrDefault(a => a.SupportsSlash && a.Scope == CodingActionScope.Global && string.Equals(a.Id, name, StringComparison.OrdinalIgnoreCase));
        if (candidate is null) return false;

        matched = candidate;
        var tokens = CustomCommandExpander.SplitArguments(rawArgs);
        var positionalIndex = 0;
        var parameters = candidate.Definition.Parameters;

        foreach (var token in tokens)
        {
            var eq = token.IndexOf('=');
            if (eq > 0 && !token[..eq].Contains(' '))
            {
                var key = token[..eq].Trim().TrimStart('-');
                var val = token[(eq + 1)..];
                if (key.Length > 0)
                {
                    arguments[key] = val;
                    continue;
                }
            }

            if (positionalIndex < parameters.Count)
            {
                arguments[parameters[positionalIndex].Name] = token;
                positionalIndex++;
            }
            else
            {
                arguments[$"arg{positionalIndex + 1}"] = token;
                positionalIndex++;
            }
        }

        if (!string.IsNullOrWhiteSpace(rawArgs))
            arguments.TryAdd("input", rawArgs);

        return true;
    }
}
