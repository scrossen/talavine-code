using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Goals;

public sealed partial class FileCodingGoalStore
{
    public Task RetainLocalInferenceOnlyAsync(Guid id, CancellationToken ct = default)
        => Access((doc, _) =>
        {
            var index = doc.Rows.FindIndex(row => row.Id == id);
            if (index < 0) throw new InvalidOperationException("The goal was deleted.");
            var current = doc.Rows[index];
            var payload = ReadPayloadObject(current);
            if (payload[nameof(CodingGoalPayload.LocalInferenceOnly)]?.GetValue<bool>() != true)
            {
                payload[nameof(CodingGoalPayload.LocalInferenceOnly)] = true;
                doc.Rows[index] = current with { ExecutorPayloadJson = payload.ToJsonString(), Version = checked(current.Version + 1) };
            }
            return Task.FromResult(true);
        }, true, ct, replaceRows: false);
}
