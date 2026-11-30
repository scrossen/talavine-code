namespace SwarmCore.Agent.AppControl;

/// <summary>An owning host's saved admission of an assistant request. Admission is not task completion.</summary>
public sealed record RetainedAssistantOperation(Guid Id, string AuthorityId, string ObjectiveText,
    DateTimeOffset CreatedAtUtc, int Status);

public static class RetainedAssistantOperationPolicy
{
    public static RetainedAssistantOperation? Match(IReadOnlyList<RetainedAssistantOperation> records,
        string authorityId, string request, DateTimeOffset started, DateTimeOffset completed)
    {
        if (records.Count != 1 || string.IsNullOrWhiteSpace(request) || completed < started) return null;
        var item = records[0];
        return item.Id != Guid.Empty && item.AuthorityId == authorityId && item.ObjectiveText == request
            && item.CreatedAtUtc >= started && item.CreatedAtUtc <= completed ? item : null;
    }
}
