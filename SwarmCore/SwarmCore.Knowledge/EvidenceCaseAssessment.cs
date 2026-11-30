namespace SwarmCore.Knowledge;

public sealed record CaseFindingAssessment(int? FindingId, string Role, string Reason);
public sealed record CaseAssessmentBatch(string ReviewVersion, CaseFindingAssessment[] Assessments);

/// <summary>A drafting assessment records what the writer considered. It can never certify a source or a filing.</summary>
public sealed class EvidenceCaseAssessment(int findingCount, string reviewVersion)
{
    public const int BatchSize = 40;
    public static readonly string[] Roles = ["support", "contrary", "context", "open", "immaterial"];
    private readonly Dictionary<int, HashSet<string>> _rolesByFinding = [];
    public int AssessedCount => _rolesByFinding.Count;
    public bool IsAssessed(int id) => _rolesByFinding.ContainsKey(id);
    public IEnumerable<int> Open => _rolesByFinding.Where(pair => pair.Value.Contains("open")).Select(pair => pair.Key);
    public IEnumerable<int> Mixed => _rolesByFinding.Where(pair => pair.Value.Count > 1).Select(pair => pair.Key);

    public bool TryInclude(CaseAssessmentBatch? batch)
    {
        if (batch?.ReviewVersion != reviewVersion || batch?.Assessments is not { Length: > 0 and <= BatchSize } rows)
            return false;
        var ids = new HashSet<int>();
        foreach (var row in rows)
        {
            if (row?.FindingId is not int id || id < 0 || id >= findingCount || !ids.Add(id)
                || !Roles.Contains(row.Role, StringComparer.Ordinal) || string.IsNullOrWhiteSpace(row.Reason))
                return false;
        }
        foreach (var row in rows)
        {
            var id = row.FindingId!.Value;
            if (!_rolesByFinding.TryGetValue(id, out var roles)) _rolesByFinding[id] = roles = [];
            roles.Add(row.Role);
        }
        return true;
    }
}
