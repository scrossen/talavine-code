using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.Agent.Runtime;

/// <summary>Prior authentic instructions, retained alongside the owning instruction write.</summary>
public sealed record AgentInstructionRevision(string Text, string Sha256, DateTimeOffset ReplacedAtUtc);

public static class AgentInstructionRevisionPolicy
{
    public const int MaximumCharacters = 64_000;
    public const int RetainedVersions = 32;
    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static void Validate(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumCharacters)
            throw new ArgumentException($"Instructions must contain 1–{MaximumCharacters:N0} characters.");
    }
    public static IReadOnlyList<AgentInstructionRevision> Retain(IReadOnlyList<AgentInstructionRevision> history,
        string previous, DateTimeOffset replacedAtUtc)
        => history.Append(new(previous, Hash(previous), replacedAtUtc)).TakeLast(RetainedVersions).ToArray();
}
