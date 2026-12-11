using System.Security.Cryptography;
using System.Text;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.ToolUse;

/// <summary>
/// Derives a bounded, wire-safe prompt-cache / session-affinity key from
/// <see cref="LlmRouterOptions.PromptCacheKey"/> or <see cref="LlmRouterOptions.SessionId"/>.
/// OpenAI's <c>prompt_cache_key</c> is capped at 64 characters; long or unsafe values
/// are deterministically hashed so raw identifiers never leak or fail validation.
/// </summary>
internal static class PromptCacheKeyPolicy
{
    public const int MaxDirectKeyLength = 64;

    public static bool TryResolve(LlmRouterOptions? options, out string cacheKey)
    {
        var raw = !string.IsNullOrWhiteSpace(options?.PromptCacheKey)
            ? options.PromptCacheKey
            : options?.SessionId;
        if (string.IsNullOrWhiteSpace(raw))
        {
            cacheKey = string.Empty;
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length is >= 1 and <= MaxDirectKeyLength && IsSafeAsciiKey(trimmed))
        {
            cacheKey = trimmed;
            return true;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        cacheKey = "tv_" + Convert.ToHexStringLower(hash)[..32];
        return true;
    }

    private static bool IsSafeAsciiKey(string value)
    {
        foreach (var ch in value)
        {
            var isAlphaNum = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9');
            if (!isAlphaNum && ch is not ('.' or '_' or ':' or '-'))
            {
                return false;
            }
        }
        return true;
    }
}
