using System.Security.Cryptography;
using System.Text;
using SwarmCore.LlmRouting.Providers;

namespace SwarmCore.LlmRouting.Services;

/// <summary>A separate owning workload, with no legacy/text-child sweep or general inference entry point.</summary>
public static class CodexImageOwnedProcessRunners
{
    public static ISubscriptionCliProcessRunner CreateForProfile(string profileRoot)
    {
        if (!Path.IsPathFullyQualified(profileRoot)) throw new ArgumentException("An absolute owning profile is required.");
        var key = "subscription-cli-images-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(profileRoot))));
        return new ClosedRunner(new DefaultSubscriptionCliProcessRunner
        {
            ContainmentWorkloadKeySelector = _ => key,
            LegacyContainmentWorkloadKey = null
        });
    }

    private sealed class ClosedRunner(ISubscriptionCliProcessRunner inner) : ISubscriptionCliProcessRunner
    {
        public Task<SubscriptionCliProcessResult> RunAsync(SubscriptionCliProcessRequest request, CancellationToken ct = default)
        {
            if (request.Operation is not (SubscriptionCliProcessOperation.AccountMetadata or SubscriptionCliProcessOperation.AccountEnrollment
                    or SubscriptionCliProcessOperation.ImageJob) || request.ImageHostProtocol is null)
                throw new UnauthorizedAccessException("This runner accepts only a closed owning image or account protocol.");
            SubscriptionCliImageHostProtocol.RequireRequest(request);
            return inner.RunAsync(request, ct);
        }
    }
}
