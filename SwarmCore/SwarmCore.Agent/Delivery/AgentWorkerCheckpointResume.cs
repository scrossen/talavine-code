namespace SwarmCore.Agent.Delivery;

/// <summary>Exact host-owned continuation scope; carries no new task, model answer or action permission.</summary>
public sealed record AgentWorkerCheckpointResume(Guid EmployeeId, Guid GoalId, Guid ThreadId,
    string ContinuationSha256, string TaskSubjectSha256, string TaskBodySha256,
    string JobManualSha256, string ProfilePolicySha256, string ConversationId)
{
    public const string FileContract = "worker-checkpoint-files-v2";
    public const string AttemptSuffix = ".checkpoint-resume-files-v2";
}
