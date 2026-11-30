using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Goals;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Hosting.Tests;

public sealed class ApprovedPlanRequestPolicyTests : TempDirTest
{
    private sealed class Workspace(string root) : ICodingWorkspaceResolver
    {
        public Task<CodingWorkspace?> ResolveAsync(string id, CancellationToken ct = default)
            => Task.FromResult<CodingWorkspace?>(new() { RepositoryRoot = root, AcceptanceChecks = [] });
    }
    private sealed class Context : ICodingGoalRequestEnricher, ICodingGoalFallbackPolicy
    {
        public Task<CodingTurnRequest> EnrichAsync(CodingTurnRequest request, CancellationToken ct)
            => Task.FromResult(request with { UserMessage = request.UserMessage + "\nSubordinate plan context", AllowHandOff = true });
        public Task<CodingGoalFallbackPreferences?> ResolveFallbackAsync(CodingTurnRequest request, CancellationToken ct)
            => Task.FromResult<CodingGoalFallbackPreferences?>(new(false, true));
    }
    [Fact] public async Task Plan_context_cannot_change_authentic_goal_and_fallback_uses_its_own_contract()
    {
        var services = new ServiceCollection(); services.AddSingleton<ICodingGoalRequestEnricher>(new Context());
        services.AddSingleton<ICodingGoalFallbackPolicy>(new Context());
        using var provider = services.BuildServiceProvider();
        var policy = new SwarmCodeGoalRequestPolicy(provider, new ConfigurationBuilder().Build(), new Workspace(Tmp), new AppPreferencesStore(Paths));
        var actual = await policy.PrepareAsync(new() { UserMessage = "Original outcome", ConversationId = "plan-test" });
        Assert.Equal("Original outcome", actual.AuthenticatedOriginalUserMessage);
        Assert.Contains("Subordinate plan context", actual.UserMessage);
        Assert.False(actual.AllowHandOff); Assert.True(actual.PreferLocalFallbacks);
        var again = await policy.PrepareAsync(actual);
        Assert.Equal("Original outcome", again.AuthenticatedOriginalUserMessage);
    }
}
