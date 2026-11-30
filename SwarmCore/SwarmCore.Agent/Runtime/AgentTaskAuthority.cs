using System.Text;

namespace SwarmCore.Agent.Runtime;

/// <summary>The same complete operating authority must reach planning and acceptance; observations cannot invent policy.</summary>
public static class AgentTaskAuthority
{
    public const string InstructionPrecedence =
        "The current boss-assigned task is the most specific operating instruction. " +
        "When it directly conflicts with a standing role-manual rule, learned practice, recalled conversation, " +
        "or KG fact about prior policy, follow the current boss task for this objective and treat the older " +
        "instruction as superseded for this task. Do not silently remove a requested result to satisfy stale " +
        "context; mention the resolved conflict in the completion report. " +
        "The full current saved job definition governs standing operating procedures ahead of historical role-template text. " +
        "The current boss-assigned task remains the most specific instruction when it conflicts with that saved definition.";
    public const int DefaultMaximumCharacters = 64_000;

    public static bool TryFormat(string? subject, string? task, string? definition, string? roleManual,
        string? learnedPractices, string? allowedActions, int maximumCharacters, out string text)
    {
        if (maximumCharacters is < 4096 or > 256_000) throw new ArgumentOutOfRangeException(nameof(maximumCharacters));
        var sections = new (string Heading, string? Content)[] {
            ("Current assigned task subject", subject), ("Current assigned task", task),
            ("Instruction precedence", InstructionPrecedence), ("Current Saved Job Definition", definition),
            ("Historical Role Operating Manual (subordinate to current task and saved definition)", roleManual),
            ("Learned practices (subordinate to current task and saved definition)", learnedPractices),
            ("Current allowed actions", allowedActions),
        };
        var length = sections.Sum(s => (long)s.Heading.Length + (s.Content?.Length ?? 0) + 8);
        if (length > maximumCharacters) { text = ""; return false; }
        var result = new StringBuilder();
        foreach (var (heading, content) in sections)
            if (!string.IsNullOrWhiteSpace(content)) result.Append("## ").AppendLine(heading).AppendLine(content).AppendLine();
        text = result.ToString(); return true;
    }
}
