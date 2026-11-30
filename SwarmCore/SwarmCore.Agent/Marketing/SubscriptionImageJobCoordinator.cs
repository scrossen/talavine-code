using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Agent.Marketing;

public sealed record SubscriptionImageJobPolicy(Guid ScopeId, Guid RunId, string Provider, string Model,
    string AccountScopeHash, int MaximumJobs, DateTimeOffset DeadlineUtc,
    int MaximumOriginalBytes = 12 * 1024 * 1024);

public sealed record SubscriptionImageJobRecord(Guid ScopeId, Guid RunId, Guid OperationId,
    string KeyHash, string Fingerprint, string Provider, string Model, string AccountScopeHash,
    DateTimeOffset DeadlineUtc, DateTimeOffset CreatedUtc)
{
    public long Revision { get; init; } = 1;
    public string State { get; init; } = "Intent";
    public string? ThreadId { get; init; }
    public string? ClientInputId { get; init; }
    public string? TurnId { get; init; }
    public string? ItemId { get; init; }
    public string? ImageSha256 { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Bytes { get; init; }
    public DateTimeOffset? CompletedUtc { get; init; }
    public string? ObservedBackend { get; init; }
    public string? ProviderProofId { get; init; }
    public string? ProviderProofSha256 { get; init; }
}

/// <summary>The owning host supplies exclusive scope persistence, immutable originals and checked writes.</summary>
public interface ISubscriptionImageJobStore
{
    Task<ISubscriptionImageJobLease> AcquireAsync(Guid scopeId, CancellationToken ct);
}
public interface ISubscriptionImageJobLease : IAsyncDisposable
{
    Task<IReadOnlyList<SubscriptionImageJobRecord>> ReadAsync(CancellationToken ct);
    Task WriteAsync(SubscriptionImageJobRecord record, long expectedRevision, CancellationToken ct);
    Task WriteOriginalAsync(Guid operationId, LlmGeneratedImage image, CancellationToken ct);
    Task<LlmGeneratedImage> ReadOriginalAsync(SubscriptionImageJobRecord record, CancellationToken ct);
}
public sealed record SubscriptionImageJobArtifact(SubscriptionImageJobRecord Receipt,
    [property: System.Text.Json.Serialization.JsonIgnore] LlmGeneratedImage Image, bool Reused);

/// <summary>Durable single-job execution. An unfinished intent blocks new-key replay across the scope.</summary>
public sealed class SubscriptionImageJobCoordinator(ISubscriptionImageJobStore store,
    ISubscriptionImageJobProvider provider, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<SubscriptionImageJobArtifact> GenerateAsync(SubscriptionImageJobPolicy policy,
        string operationKey, string prompt, string requestedAspectRatio,
        Func<CancellationToken, Task> requireCurrentAuthority, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requireCurrentAuthority);
        Validate(policy, operationKey, prompt, requestedAspectRatio);
        if (policy.DeadlineUtc > _clock.GetUtcNow().AddMinutes(10))
            throw new ArgumentException("An image job must finish within ten minutes.");
        await Current(ct).ConfigureAwait(false);
        await using var lease = await store.AcquireAsync(policy.ScopeId, ct).ConfigureAwait(false);
        await Current(ct).ConfigureAwait(false);
        var rows = await lease.ReadAsync(ct).ConfigureAwait(false);
        if (rows.Count > 128 || rows.Any(x => x.ScopeId != policy.ScopeId || x.Revision < 1)
            || rows.Select(x => x.OperationId).Distinct().Count() != rows.Count)
            throw new InvalidDataException("The saved image job inventory needs checking.");
        var keyHash = Hash(policy.RunId.ToString("N") + ":" + operationKey);
        var fingerprint = Hash(JsonSerializer.Serialize(new { policy.ScopeId, policy.RunId, policy.Provider,
            policy.Model, policy.AccountScopeHash, prompt, requestedAspectRatio }));
        if (rows.Any(x => x.KeyHash == keyHash && x.Fingerprint != fingerprint))
            throw new InvalidOperationException("This image key already belongs to different work.");
        var previous = rows.SingleOrDefault(x => x.Fingerprint == fingerprint);
        if (previous is not null)
        {
            if (previous.State != "Completed") throw Held();
            var original = await lease.ReadOriginalAsync(previous, ct).ConfigureAwait(false);
            RequireImage(original, policy.MaximumOriginalBytes);
            if (original.Sha256 != previous.ImageSha256 || original.Width != previous.Width
                || original.Height != previous.Height || original.Bytes.Length != previous.Bytes)
                throw new InvalidDataException("The saved original no longer matches its receipt.");
            await Current(ct).ConfigureAwait(false);
            return new(previous, original, true);
        }
        if (rows.Any(x => x.State != "Completed")) throw Held();
        if (rows.Count >= 128 || rows.Count(x => x.RunId == policy.RunId) >= policy.MaximumJobs)
            throw new InvalidOperationException("This run's subscription image job allowance is used.");
        var row = new SubscriptionImageJobRecord(policy.ScopeId, policy.RunId, Guid.NewGuid(), keyHash,
            fingerprint, policy.Provider, policy.Model, policy.AccountScopeHash, policy.DeadlineUtc, _clock.GetUtcNow());
        await Current(ct).ConfigureAwait(false);
        await lease.WriteAsync(row, 0, ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(policy.DeadlineUtc - _clock.GetUtcNow());
        var token = deadline.Token;
        var execution = new SubscriptionImageJobExecution(Current,
            async (threadId, cancellation) =>
            {
                RequireId(threadId); await Current(cancellation).ConfigureAwait(false);
                if (row.State != "Intent") throw Held();
                await Update(row with { State = "ThreadRecorded", ThreadId = threadId }, cancellation).ConfigureAwait(false);
            },
            async (threadId, clientInputId, cancellation) =>
            {
                RequireId(threadId); RequireId(clientInputId); await Current(cancellation).ConfigureAwait(false);
                if (row.State != "ThreadRecorded" || row.ThreadId != threadId) throw Held();
                await Update(row with { State = "TurnDispatchIntent", ClientInputId = clientInputId }, cancellation).ConfigureAwait(false);
            }, bytes =>
            {
                if (bytes.Length > policy.MaximumOriginalBytes) throw new InvalidDataException("The generated original is too large.");
                var image = NativeRasterImagePolicy.InspectPng(bytes);
                MarketingMediaValidation.ValidateArtworkPng(bytes, image.Width, image.Height);
                return image;
            });
        // Any exception retains the original intent. No alternate key, fallback or automatic retry can dispatch again.
        var result = await provider.GenerateAsync(new(row.OperationId, policy.Provider, policy.Model,
            policy.AccountScopeHash, prompt, requestedAspectRatio, 1, policy.MaximumOriginalBytes, policy.DeadlineUtc), execution, token).ConfigureAwait(false);
        await Current(token).ConfigureAwait(false);
        if (row.State != "TurnDispatchIntent" || result.ThreadId != row.ThreadId
            || result.Provider != policy.Provider || result.Model != policy.Model || result.AccountScopeHash != policy.AccountScopeHash)
            throw new InvalidDataException("The generated image belongs to a different job or account.");
        RequireId(result.TurnId); RequireId(result.ItemId); RequireImage(result.Image, policy.MaximumOriginalBytes);
        RequireId(result.ProviderProofId!);
        if (result.ProviderProofSha256 is not { Length: 64 } || result.ProviderProofSha256.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("The native image job has no durable provider proof.");
        await lease.WriteOriginalAsync(row.OperationId, result.Image, token).ConfigureAwait(false);
        await Current(token).ConfigureAwait(false);
        await Update(row with { State = "Completed", TurnId = result.TurnId, ItemId = result.ItemId,
            ImageSha256 = result.Image.Sha256.ToLowerInvariant(), Width = result.Image.Width, Height = result.Image.Height,
            Bytes = result.Image.Bytes.Length, CompletedUtc = _clock.GetUtcNow(), ObservedBackend = result.ObservedBackend,
            ProviderProofId = result.ProviderProofId, ProviderProofSha256 = result.ProviderProofSha256.ToLowerInvariant() }, token).ConfigureAwait(false);
        var saved = await lease.ReadOriginalAsync(row, token).ConfigureAwait(false);
        await Current(token).ConfigureAwait(false);
        return new(row, saved, false);

        async Task Current(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_clock.GetUtcNow() >= policy.DeadlineUtc) throw new OperationCanceledException("The image job deadline passed.", cancellation);
            await requireCurrentAuthority(cancellation).ConfigureAwait(false);
        }
        async Task Update(SubscriptionImageJobRecord next, CancellationToken cancellation)
        {
            next = next with { Revision = checked(row.Revision + 1) };
            await lease.WriteAsync(next, row.Revision, cancellation).ConfigureAwait(false); row = next;
        }
    }

    private static void Validate(SubscriptionImageJobPolicy p, string key, string prompt, string ratio)
    {
        if (p.ScopeId == Guid.Empty || p.RunId == Guid.Empty || string.IsNullOrWhiteSpace(p.Provider)
            || p.Provider.Length > 120 || string.IsNullOrWhiteSpace(p.Model) || p.Model.Length > 300
            || p.AccountScopeHash is not { Length: 64 } || p.AccountScopeHash.Any(c => !Uri.IsHexDigit(c))
            || p.MaximumJobs is < 1 or > 8 || p.MaximumOriginalBytes is < 32 or > 12 * 1024 * 1024
            || string.IsNullOrWhiteSpace(key) || key.Length > 80 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
            || string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32_000
            || ratio is not ("1:1" or "16:9" or "9:16" or "4:3" or "3:4" or "3:2" or "2:3" or "4:5"))
            throw new ArgumentException("Choose a bounded image request within the saved subscription allowance.");
    }
    private static void RequireImage(LlmGeneratedImage image, int maximum)
    {
        if (image.Bytes.Length > maximum) throw new InvalidDataException("The image exceeds the current byte allowance.");
        var decoded = NativeRasterImagePolicy.InspectPng(image.Bytes);
        MarketingMediaValidation.ValidateArtworkPng(image.Bytes, image.Width, image.Height);
        if (image.MimeType != decoded.MimeType || image.Width != decoded.Width || image.Height != decoded.Height
            || !string.Equals(image.Sha256, decoded.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The original pixels do not match their image metadata.");
    }
    private static void RequireId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 180 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new InvalidDataException("The native image job identity is invalid.");
    }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static InvalidOperationException Held() => new("An image job is unfinished. Check its original receipt; another key cannot repeat it.");
}
