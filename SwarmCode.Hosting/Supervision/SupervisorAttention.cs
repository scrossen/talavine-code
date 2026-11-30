using System.Security.Cryptography;
using System.Text;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting.Supervision;

/// <summary>One durable notification per unchanged issue. A failed delivery remains retryable.</summary>
public sealed class SupervisorAttention(SupervisionStore store, Func<string, CancellationToken, Task> notify,
    Func<CancellationToken, Task>? clear = null, TimeProvider? time = null)
{
    private string? Message(SupervisionState state) => GoalSupervisionHealth.Attention(state, (time ?? TimeProvider.System).GetUtcNow());
    public async Task CheckAsync(CancellationToken ct = default)
    {
        var state = await store.ReadAsync(ct).ConfigureAwait(false);
        var message = Message(state);
        if (message is null)
        {
            if (state.AttentionNotifiedKey is not null)
            {
                if (clear is not null) await clear(ct).ConfigureAwait(false);
                await store.UpdateAsync(s => Message(s) is null ? s with { AttentionNotifiedKey = null } : null, ct).ConfigureAwait(false);
            }
            return;
        }
        var key = Key(state, message);
        if (state.AttentionNotifiedKey == key) return;
        await notify(message, ct).ConfigureAwait(false);
        await store.UpdateAsync(s => Message(s) is { } current && Key(s, current) == key
            ? s with { AttentionNotifiedKey = key } : null, ct).ConfigureAwait(false);
    }

    private static string Key(SupervisionState state, string message) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join(",", state.Goals.Select(g => g.Id).Order()) + "\n" + message)));
}
