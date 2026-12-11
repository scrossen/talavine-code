using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace SwarmCore.Diagnostics.Coordination;

/// <summary>
/// Process-local mutual exclusion for "who is investigating what". Any
/// autonomous loop (storm repair, anomaly reflection, curiosity) claims a
/// resource key with a TTL before spending tokens on it; overlapping callers
/// get <c>false</c> and skip. Hosts that already have a coordinator can
/// implement this on top of it; others use <see cref="InvestigationClaimCoordinator"/>.
/// </summary>
public interface IInvestigationClaims
{
    /// <summary>
    /// Claim exclusive investigation of <paramref name="resourceKey"/> for
    /// <paramref name="ttl"/>. Callers must <see cref="Release"/> when done or
    /// let the TTL expire if they crash out.
    /// </summary>
    bool TryClaim(string resourceKey, string claimant, TimeSpan ttl);

    /// <summary>Release a claim. No-op unless <paramref name="claimant"/> holds it.</summary>
    void Release(string resourceKey, string claimant);
}

public sealed record InvestigationClaim(string ResourceKey, string Claimant, DateTime ClaimedAtUtc, DateTime ExpiresAtUtc);

/// <summary>Default in-memory <see cref="IInvestigationClaims"/>.</summary>
public sealed class InvestigationClaimCoordinator : IInvestigationClaims
{
    private readonly ConcurrentDictionary<string, InvestigationClaim> _claims =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<InvestigationClaimCoordinator> _logger;
    private readonly Func<DateTime> _utcNow;

    public InvestigationClaimCoordinator(ILogger<InvestigationClaimCoordinator> logger)
        : this(logger, static () => DateTime.UtcNow)
    {
    }

    public InvestigationClaimCoordinator(ILogger<InvestigationClaimCoordinator> logger, Func<DateTime> utcNow)
    {
        _logger = logger;
        _utcNow = utcNow;
    }

    public IReadOnlyList<InvestigationClaim> ActiveClaims
    {
        get
        {
            var now = _utcNow();
            return _claims.Values
                .Where(claim => claim.ExpiresAtUtc > now)
                .OrderByDescending(claim => claim.ClaimedAtUtc)
                .ToList();
        }
    }

    public bool TryClaim(string resourceKey, string claimant, TimeSpan ttl)
    {
        var now = _utcNow();
        var newClaim = new InvestigationClaim(resourceKey, claimant, now, now + ttl);

        if (_claims.TryGetValue(resourceKey, out var existing) && existing.ExpiresAtUtc <= now)
        {
            _claims.TryRemove(new KeyValuePair<string, InvestigationClaim>(resourceKey, existing));
        }

        if (_claims.TryAdd(resourceKey, newClaim))
        {
            _logger.LogDebug(
                "Investigation claim granted {Key} to {Claimant} until {Expires}",
                resourceKey, claimant, newClaim.ExpiresAtUtc);
            return true;
        }

        _logger.LogDebug(
            "Investigation claim refused {Key} to {Claimant} (held by {Holder})",
            resourceKey, claimant, _claims.TryGetValue(resourceKey, out var holder) ? holder.Claimant : "?");
        return false;
    }

    public void Release(string resourceKey, string claimant)
    {
        if (_claims.TryGetValue(resourceKey, out var existing)
            && string.Equals(existing.Claimant, claimant, StringComparison.OrdinalIgnoreCase))
        {
            _claims.TryRemove(new KeyValuePair<string, InvestigationClaim>(resourceKey, existing));
        }
    }
}
