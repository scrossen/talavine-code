using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>The application supplies persistence, an owned job directory and its current connected-account binding.</summary>
public interface ICodexSubscriptionImageHomeSource
{
    Task<ICodexSubscriptionImageHomeLease> AcquireAsync(SubscriptionImageJobRequest request, CancellationToken cancellationToken);
}

/// <summary>Paths never enter model input/results. The source rechecks its profile/settings/account receipt on every fence.</summary>
public interface ICodexSubscriptionImageHomeLease : IAsyncDisposable
{
    string ExecutablePath { get; }
    string ControlledHome { get; }
    string WorkingDirectory { get; }
    CodexImageAccountIdentity Account { get; }
    string AccountScopeHash { get; }
    string ProofDirectory { get; }
    void RequireCurrent();
}
