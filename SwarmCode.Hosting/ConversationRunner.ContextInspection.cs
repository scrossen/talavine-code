using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Files;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Prompting;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    private sealed record ContextCheckout(string Root, string Identity, TaskWorktreeBinding? Worktree);
    private sealed record ContextSelection(ContextCheckout? Checkout, IReadOnlySet<string> Excluded, IReadOnlySet<string> Reviewed);
    private sealed record DraftReceipt(ContextDraftView View, string TextHash, ContextCheckout? Checkout, long Turn, long Stop);
    private DraftReceipt? _contextDraft;
    private long _contextVersion;
    private long _clearContextThroughTurn = -1;
    private IReadOnlyList<ContextAttemptView> _contextAttempts = [];

    public IReadOnlyList<ContextAttemptView> ContextAttempts { get { lock (_gate) return _contextAttempts; } }

    public async Task<ContextDraftView> ReadContextDraftAsync(string text, CancellationToken ct = default)
    {
        long version, turn, stop;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            version = ++_contextVersion;
            _contextDraft = null;
            turn = _turnSequence;
            stop = _stopGeneration;
        }
        using var scope = BindTaskOwner();
        var checkout = await ReadContextCheckoutAsync(ct).ConfigureAwait(false);
        var preview = await FileMentions.ExpandAsync(text, checkout?.Root, null, ct).ConfigureAwait(false);
        if (checkout is not null && await CheckContextCheckoutAsync(checkout, ct).ConfigureAwait(false) is { } hold)
            throw new InvalidOperationException(hold);
        var view = new ContextDraftView(Guid.NewGuid(), ConversationId, version, preview.Sources.ToImmutableArray());
        var receipt = new DraftReceipt(view, TextHash(text), checkout, turn, stop);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || version != _contextVersion || turn != _turnSequence || stop != _stopGeneration)
                throw new InvalidOperationException("The task or draft changed. Refresh the context.");
            _contextDraft = receipt;
            return view;
        }
    }

    public async Task<bool> TrySendWithContextAsync(ContextDraftView draft, IReadOnlyCollection<string> excludedKeys, string text,
        string? laneName, CodingPermissionMode permissionMode = CodingPermissionMode.Auto, bool? allowHandOff = null,
        string? modelOverride = null, IReadOnlyList<CodingAttachment>? attachments = null)
    {
        if (excludedKeys.Count > FileMentions.MaxMentions) return false;
        var excluded = excludedKeys.ToImmutableHashSet(StringComparer.Ordinal);
        var textHash = TextHash(text);
        var intake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_contextDraft is not { } saved || saved.View.Id != draft.Id || saved.View.Version != draft.Version
                || draft.TaskId != ConversationId || saved.TextHash != textHash || saved.Turn != _turnSequence
                || saved.Stop != _stopGeneration || _disposed || _clearing
                || !excluded.IsSubsetOf(saved.View.Sources.Where(s => s.Key is not null).Select(s => s.Key!))) return false;
            var reviewed = saved.View.Sources.Where(s => s.Key is not null).Select(s => s.Key!).ToImmutableHashSet(StringComparer.Ordinal);
            if (!TrySendCore(text, laneName, permissionMode, allowHandOff, modelOverride, false, attachments, null, null,
                    reportIntake: intake, contextSelection: new(saved.Checkout, excluded, reviewed))) return false;
            _contextDraft = null;
        }
        try { await intake.Task.ConfigureAwait(false); return true; }
        catch (IOException) { return false; }
    }

    private static string TextHash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private async Task<ContextCheckout?> ReadContextCheckoutAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var catalog = _services.GetService<WorkspaceSessionCatalog>();
        var task = catalog is null ? null : await catalog.ObserveAsync(ConversationId, ct).ConfigureAwait(false);
        if (catalog is not null && task is null) throw new InvalidOperationException("This task no longer exists.");
        var resolver = _services.GetService<ICodingWorkspaceResolver>();
        var workspace = resolver is null ? null : await resolver.ResolveAsync(ConversationId, ct).ConfigureAwait(false);
        if (resolver is not null && workspace is null) throw new InvalidOperationException("The task checkout is unavailable.");
        var assigned = _services.GetService<Improvement.SessionWorkspaceOverrides>()?.TryGet(ConversationId);
        var taskRoot = assigned?.FullRoot ?? task?.TaskWorktree?.Worktree.WorkingRoot ?? task?.WorkingRoot ?? task?.RepositoryRoot;
        if (task is not null && (workspace is null || taskRoot is null || !SameTaskPath(workspace.FullRoot, taskRoot)
            || workspace.TaskWorktree != (assigned is null ? task.TaskWorktree : assigned.TaskWorktree)))
            throw new InvalidOperationException("The resolver and task disagree about the current checkout.");
        var root = workspace?.FullRoot ?? (catalog is null && resolver is null ? _services.GetService<IOptions<CodingOptions>>()?.Value.RepositoryRoot : null);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return new(root, TaskCreationIdentity.Capture(root), workspace?.TaskWorktree);
    }

    private async Task<string?> CheckContextCheckoutAsync(ContextCheckout expected, CancellationToken ct)
    {
        try
        {
            lock (_gate) if (_disposed) return "The task is closed.";
            if (expected == await ReadContextCheckoutAsync(ct).ConfigureAwait(false)) return null;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { }
        return "The task checkout changed. Refresh the context and send again.";
    }

    private ContextAttemptObservation CreateContextObservation()
    {
        long turn;
        lock (_gate) turn = _turnSequence;
        return new(ConversationId, turn, view =>
        {
            lock (_gate)
            {
                if (_disposed || !_running || turn != _turnSequence || turn <= _clearContextThroughTurn) return;
                var others = _contextAttempts.Where(previous => previous.Id != view.Id).Take(7);
                _contextAttempts = others.Prepend(view).ToImmutableArray();
            }
            Changed?.Invoke();
        });
    }

    private void FinishContextAttemptUnlocked(string state)
    {
        if (_contextAttempts.FirstOrDefault() is not { } current || current.Turn != _turnSequence) return;
        _contextAttempts = _contextAttempts.Skip(1).Prepend(current with { State = state }).ToImmutableArray();
    }

    private void ClearContextHistoryUnlocked()
    {
        _contextDraft = null;
        _contextVersion++;
        _clearContextThroughTurn = _turnSequence;
        _contextAttempts = [];
    }
}
