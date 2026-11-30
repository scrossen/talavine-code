using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;

namespace SwarmCore.Agent.AppControl;

/// <summary>What a standing scope lets a connected agent do with the recipients it names.</summary>
public enum ConnectedAgentSendMode
{
    /// <summary>Prepare drafts only; every send still asks the owner.</summary>
    Draft = 0,
    /// <summary>Send without asking, within the daily limit, until the scope expires or is revoked.</summary>
    Send = 1,
}

/// <summary>
/// Standing authority an owner granted from one approval card: this connected agent (<see cref="GrantId"/>) may send
/// from <see cref="AccountId"/> to <see cref="Recipients"/> (addresses, or "@domain" entries) in <see cref="Mode"/>,
/// at most <see cref="DailyLimit"/> times per UTC day, until <see cref="ExpiresUtc"/>. Every value is derived from the
/// exact send the owner approved; none is a model input.
/// </summary>
public sealed record ConnectedAgentSendScope(
    Guid Id,
    Guid GrantId,
    Guid AccountId,
    IReadOnlyList<string> Recipients,
    ConnectedAgentSendMode Mode,
    int DailyLimit,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ExpiresUtc,
    string ScopeHash,
    string GrantedBy,
    DateTimeOffset? RevokedUtc = null)
{
    public const int DefaultAuthorityDays = 30;
    public const int DefaultDailyLimit = 20;

    public bool IsActive(DateTimeOffset now) => RevokedUtc is null && ExpiresUtc > now;

    /// <summary>True when every recipient is one of the scope's addresses or inside one of its "@domain" entries.</summary>
    public bool Covers(Guid accountId, IEnumerable<string> recipients)
    {
        if (accountId != AccountId) return false;
        var any = false;
        foreach (var raw in recipients)
        {
            any = true;
            var address = AppControlSendEnvelope.NormalizeAddress(raw);
            if (address.Length == 0) return false;
            var at = address.LastIndexOf('@');
            var domain = at >= 0 ? address[at..] : null;
            if (!Recipients.Any(entry => entry == address || (domain is not null && entry.StartsWith('@') && entry == domain))) return false;
        }
        return any;
    }

    /// <summary>The scope one approved send implies: that account, exactly those recipients, Send mode, 30 days.</summary>
    public static ConnectedAgentSendScope Derive(Guid grantId, Guid accountId, IEnumerable<string> recipients, string grantedBy, DateTimeOffset now,
        int authorityDays = DefaultAuthorityDays, int dailyLimit = DefaultDailyLimit, ConnectedAgentSendMode mode = ConnectedAgentSendMode.Send)
    {
        if (grantId == Guid.Empty) throw new ArgumentException("A grant is required.", nameof(grantId));
        if (accountId == Guid.Empty) throw new ArgumentException("An account is required.", nameof(accountId));
        if (authorityDays is < 1 or > 365) throw new ArgumentOutOfRangeException(nameof(authorityDays));
        if (dailyLimit < 1) throw new ArgumentOutOfRangeException(nameof(dailyLimit));
        var normalized = recipients.Select(AppControlSendEnvelope.NormalizeAddress).Where(r => r.Length > 0)
            .Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToArray();
        if (normalized.Length == 0) throw new ArgumentException("At least one recipient is required.", nameof(recipients));
        if (string.IsNullOrWhiteSpace(grantedBy)) throw new ArgumentException("The granting approval is required.", nameof(grantedBy));
        return new(Guid.NewGuid(), grantId, accountId, normalized, mode, dailyLimit, now, now.AddDays(authorityDays),
            Hash(grantId, accountId, normalized, mode), grantedBy.Trim());
    }

    public static string Hash(Guid grantId, Guid accountId, IEnumerable<string> recipients, ConnectedAgentSendMode mode)
    {
        var text = $"{grantId:D}|{accountId:D}|{mode}|{string.Join(",", recipients.Select(AppControlSendEnvelope.NormalizeAddress).OrderBy(r => r, StringComparer.Ordinal))}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}

/// <summary>Host persistence for standing send scopes and their per-day use counts.</summary>
public interface IConnectedAgentSendScopeStore
{
    /// <summary>Every scope for the grant (all grants when null), including expired and revoked ones; callers filter.</summary>
    Task<IReadOnlyList<ConnectedAgentSendScope>> ListAsync(Guid? grantId, CancellationToken ct = default);

    /// <summary>Adds a scope. An active scope with the same <see cref="ConnectedAgentSendScope.ScopeHash"/> is returned instead of duplicated.</summary>
    Task<ConnectedAgentSendScope> SaveAsync(ConnectedAgentSendScope scope, CancellationToken ct = default);

    /// <summary>Marks the scope revoked; false when it does not exist or was already revoked.</summary>
    Task<bool> RevokeAsync(Guid scopeId, DateTimeOffset revokedUtc, CancellationToken ct = default);

    /// <summary>Sends recorded under the scope at or after <paramref name="sinceUtc"/>.</summary>
    Task<int> CountUsesAsync(Guid scopeId, DateTimeOffset sinceUtc, CancellationToken ct = default);

    /// <summary>Records one send under the scope; the same operation recorded twice counts once.</summary>
    Task RecordUseAsync(Guid scopeId, Guid operationId, DateTimeOffset usedUtc, CancellationToken ct = default);

    /// <summary>The scope an operation already ran under, or null; a retry of that operation replays instead of asking.</summary>
    Task<Guid?> FindUseScopeAsync(Guid operationId, CancellationToken ct = default);
}

/// <summary>
/// A standing decision for one concrete call. Null from the authorizer means no standing authority applies and the
/// owner is asked; <see cref="Allowed"/> false means a scope exists but does not cover this call (the reason is shown
/// on the approval card); true runs the call under <see cref="Authority"/> without asking.
/// </summary>
public sealed record ConnectedAgentStandingDecision(bool Allowed, string Authority, string Reason, Guid? ScopeId = null, Guid? AccountId = null);

/// <summary>Host-verified standing authority for a connected agent's guarded call; never a model input.</summary>
public interface IConnectedAgentStandingAuthorizer
{
    Task<ConnectedAgentStandingDecision?> AuthorizeAsync(ToolDescriptor tool, JsonObject input, Guid grantId, CancellationToken ct = default);

    /// <summary>Called after an allowed call was applied, so the daily budget counts it.</summary>
    Task RecordUseAsync(ConnectedAgentStandingDecision decision, Guid operationId, CancellationToken ct = default);

    /// <summary>
    /// The decision an operation already ran under, or null. A retry of an applied operation must replay its stored
    /// result under the same authority, even after the scope's budget ran out or it was revoked, instead of asking again.
    /// </summary>
    Task<ConnectedAgentStandingDecision?> FindAppliedAsync(Guid operationId, CancellationToken ct = default);
}

/// <summary>Allows an external send only inside an unexpired, unrevoked Send-mode scope with remaining daily budget.</summary>
public sealed class ConnectedAgentSendScopeAuthorizer(IConnectedAgentSendScopeStore store, TimeProvider? time = null) : IConnectedAgentStandingAuthorizer
{
    public const string AuthorityPrefix = "connected-agent-scope:";
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public static string Authority(Guid scopeId) => AuthorityPrefix + scopeId.ToString("D");

    public async Task<ConnectedAgentStandingDecision?> AuthorizeAsync(ToolDescriptor tool, JsonObject input, Guid grantId, CancellationToken ct = default)
    {
        if (tool.SideEffect != ToolSideEffect.ExternalSend) return null;
        // Only bare addresses are matched against a scope: the mail transport parses display-name forms with its own
        // rules, so anything richer goes to the owner as a card.
        var envelope = AppControlSendEnvelope.TryRead(input);
        if (envelope is null) return null;
        var now = _time.GetUtcNow();
        var scopes = (await store.ListAsync(grantId, ct).ConfigureAwait(false))
            .Where(s => s.GrantId == grantId && s.IsActive(now) && s.AccountId == envelope.AccountId).ToList();
        if (scopes.Count == 0) return null;
        var covering = scopes.Where(s => s.Mode == ConnectedAgentSendMode.Send && s.Covers(envelope.AccountId, envelope.Recipients)).ToList();
        if (covering.Count == 0)
        {
            var outside = envelope.Recipients.Where(r => !scopes.Any(s => s.Covers(envelope.AccountId, [r]))).ToList();
            var shown = string.Join(", ", outside.Take(5)) + (outside.Count > 5 ? $" and {outside.Count - 5} more" : "");
            return new(false, "", outside.Count > 0
                ? $"You allowed sends from this account, but {shown} {(outside.Count == 1 ? "is" : "are")} not covered, so this one asks."
                : "Your permission for these recipients covers drafts only, not sending, so this one asks.");
        }
        var startOfDay = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        foreach (var scope in covering.OrderBy(s => s.ExpiresUtc))
        {
            var used = await store.CountUsesAsync(scope.Id, startOfDay, ct).ConfigureAwait(false);
            if (used < scope.DailyLimit)
                return new(true, Authority(scope.Id), $"Within the standing scope the owner granted on {scope.CreatedUtc:yyyy-MM-dd} ({used + 1} of {scope.DailyLimit} today).",
                    scope.Id, scope.AccountId);
        }
        return new(false, "", $"Today's limit of {covering.Max(s => s.DailyLimit)} sends under your permission is used up, so this one asks.");
    }

    public Task RecordUseAsync(ConnectedAgentStandingDecision decision, Guid operationId, CancellationToken ct = default)
        => decision is { Allowed: true, ScopeId: { } scopeId } ? store.RecordUseAsync(scopeId, operationId, _time.GetUtcNow(), ct) : Task.CompletedTask;

    public async Task<ConnectedAgentStandingDecision?> FindAppliedAsync(Guid operationId, CancellationToken ct = default)
    {
        if (await store.FindUseScopeAsync(operationId, ct).ConfigureAwait(false) is not { } scopeId) return null;
        var scope = (await store.ListAsync(null, ct).ConfigureAwait(false)).FirstOrDefault(s => s.Id == scopeId);
        return new(true, Authority(scopeId), "This operation already ran under a standing scope; its stored result is replayed.", scopeId, scope?.AccountId);
    }
}

/// <summary>Process-local store for tests and hosts without persistence.</summary>
public sealed class InMemoryConnectedAgentSendScopeStore : IConnectedAgentSendScopeStore
{
    private readonly ConcurrentDictionary<Guid, ConnectedAgentSendScope> _scopes = new();
    private readonly ConcurrentDictionary<(Guid Scope, Guid Operation), DateTimeOffset> _uses = new();

    public Task<IReadOnlyList<ConnectedAgentSendScope>> ListAsync(Guid? grantId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ConnectedAgentSendScope>>(_scopes.Values.Where(s => grantId is null || s.GrantId == grantId).OrderBy(s => s.CreatedUtc).ToArray());

    public Task<ConnectedAgentSendScope> SaveAsync(ConnectedAgentSendScope scope, CancellationToken ct = default)
    {
        var existing = _scopes.Values.FirstOrDefault(s => s.ScopeHash == scope.ScopeHash && s.IsActive(scope.CreatedUtc));
        if (existing is not null) return Task.FromResult(existing);
        _scopes[scope.Id] = scope;
        return Task.FromResult(scope);
    }

    public Task<bool> RevokeAsync(Guid scopeId, DateTimeOffset revokedUtc, CancellationToken ct = default)
    {
        if (!_scopes.TryGetValue(scopeId, out var scope) || scope.RevokedUtc is not null) return Task.FromResult(false);
        _scopes[scopeId] = scope with { RevokedUtc = revokedUtc };
        return Task.FromResult(true);
    }

    public Task<int> CountUsesAsync(Guid scopeId, DateTimeOffset sinceUtc, CancellationToken ct = default)
        => Task.FromResult(_uses.Count(u => u.Key.Scope == scopeId && u.Value >= sinceUtc));

    public Task RecordUseAsync(Guid scopeId, Guid operationId, DateTimeOffset usedUtc, CancellationToken ct = default)
    {
        _uses.TryAdd((scopeId, operationId), usedUtc);
        return Task.CompletedTask;
    }

    public Task<Guid?> FindUseScopeAsync(Guid operationId, CancellationToken ct = default)
        => Task.FromResult(_uses.Keys.Where(k => k.Operation == operationId).Select(k => (Guid?)k.Scope).FirstOrDefault());
}
