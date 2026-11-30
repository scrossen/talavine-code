namespace SwarmCore.Coding.Files;

/// <summary>App-lifetime identity. A host supplies its workspace epoch; a runtime-only reload retains it.</summary>
public sealed record ComposerDraftKey(string RepositoryRoot, Guid WorkspaceScope, string ConversationId);
public sealed record ComposerDraftSnapshot(string Text, IReadOnlyList<CodingAttachment> Files, long TextRevision, long FilesRevision);

/// <summary>
/// Bounded, process-local unsent drafts, not transcripts. Editors own individual fields at checked
/// revisions. Opening a replacement editor revokes the old writer; disposal never saves a snapshot.
/// A send receipt may outlive an editor, but can restore only its unchanged provisional clear.
/// </summary>
public sealed class SessionComposerDraftStore(int capacity = 32, TimeSpan? retention = null, TimeProvider? clock = null) : IDisposable
{
    internal sealed class Entry(ComposerDraftKey key, DateTimeOffset now, string text)
    {
        public ComposerDraftKey Key = key;
        public string Text = text;
        public CodingAttachment[] Files = [];
        public long TextRevision, FilesRevision;
        public Guid? Writer;
        public DateTimeOffset Touched = now;
    }
    private sealed class Resource(string conversation, CodingAttachment file, Action release)
    {
        public string Conversation = conversation;
        public CodingAttachment File = file;
        public Action Release = release;
        public int Holds = 1; // import reservation, released by its importer in finally
        public bool Transferred;
    }
    private readonly object _gate = new();
    private readonly Dictionary<ComposerDraftKey, Entry> _entries = [];
    private readonly Dictionary<string, Resource> _resources = new(StringComparer.Ordinal);
    private readonly HashSet<Send> _sends = [];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TimeSpan _retention = retention ?? TimeSpan.FromHours(24);
    private bool _disposed;
    public event Action<ComposerDraftKey>? Changed;
    public int Count { get { lock (_gate) return _entries.Count; } }
    public bool Contains(ComposerDraftKey key) { lock (_gate) return _entries.ContainsKey(key); }
    private ComposerDraftSnapshot Snapshot(Entry entry) => new(entry.Text, Array.AsReadOnly(entry.Files), entry.TextRevision, entry.FilesRevision);
    private bool Current(Entry entry) => !_disposed && _entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(entry, current);

    public Editor Open(ComposerDraftKey key, string initialText = "")
    {
        Sweep();
        var releases = new List<Action>();
        Editor editor;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(key, out var entry))
            {
                while (_entries.Count >= Math.Max(1, capacity))
                {
                    var oldest = _entries.Values.Where(e => e.Writer is null).MinBy(e => e.Touched)
                        ?? throw new InvalidOperationException("Too many active draft editors. Close another chat before opening this one.");
                    Drop(oldest, releases);
                }
                _entries[key] = entry = new(key, _clock.GetUtcNow(), initialText);
            }
            entry.Touched = _clock.GetUtcNow();
            entry.Writer = Guid.NewGuid();
            editor = new(this, entry, entry.Writer.Value, Snapshot(entry));
        }
        RunReleases(releases);
        return editor;
    }

    /// <summary>Only the host that created a private imported copy supplies its release callback.</summary>
    public IDisposable RegisterAttachment(string conversationId, CodingAttachment file, Action release)
    {
        Resource resource;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_resources.ContainsKey(file.Id)) throw new InvalidOperationException("Attachment import identity already registered.");
            _resources.Add(file.Id, resource = new(conversationId, file, release));
        }
        return new ReleaseOnce(() => ReleaseResource(resource));
    }
    private void Hold(Entry entry, CodingAttachment file)
    {
        if (_resources.TryGetValue(file.Id, out var resource) && resource.Conversation == entry.Key.ConversationId && resource.File == file)
            resource.Holds++;
    }
    private void ReleaseFile(Entry entry, CodingAttachment file, List<Action> releases)
    {
        if (_resources.TryGetValue(file.Id, out var resource) && resource.Conversation == entry.Key.ConversationId && resource.File == file)
            ReleaseResourceLocked(resource, releases);
    }
    private void ReleaseResource(Resource resource)
    {
        var releases = new List<Action>();
        lock (_gate) ReleaseResourceLocked(resource, releases);
        RunReleases(releases);
    }
    private void ReleaseResourceLocked(Resource resource, List<Action> releases)
    {
        if (!_resources.TryGetValue(resource.File.Id, out var current) || !ReferenceEquals(current, resource)) return;
        if (--resource.Holds != 0) return;
        _resources.Remove(resource.File.Id);
        if (!resource.Transferred) releases.Add(resource.Release);
    }
    private void Transfer(Entry entry, IEnumerable<CodingAttachment> files)
    {
        foreach (var file in files)
            if (_resources.TryGetValue(file.Id, out var resource) && resource.Conversation == entry.Key.ConversationId && resource.File == file)
                resource.Transferred = true; // transcript/goal/session now owns the immutable copy
    }
    private void Drop(Entry entry, List<Action> releases)
    {
        _entries.Remove(entry.Key);
        foreach (var file in entry.Files) ReleaseFile(entry, file, releases);
    }
    public void Sweep()
    {
        var releases = new List<Action>();
        lock (_gate)
            foreach (var entry in _entries.Values.Where(e => e.Writer is null && _clock.GetUtcNow() - e.Touched >= _retention).ToArray())
                Drop(entry, releases);
        RunReleases(releases);
    }
    public void RemoveConversation(string conversationId)
    {
        var releases = new List<Action>();
        lock (_gate)
            foreach (var entry in _entries.Values.Where(e => e.Key.ConversationId == conversationId).ToArray()) Drop(entry, releases);
        RunReleases(releases);
    }
    public void Clear()
    {
        var releases = new List<Action>();
        lock (_gate) foreach (var entry in _entries.Values.ToArray()) Drop(entry, releases);
        RunReleases(releases);
    }
    public void Dispose()
    {
        var releases = new List<Action>();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            // Outstanding calls may already have committed. Adopt their exact files into
            // the existing session lifetime before releasing draft references. Late call
            // completions become no-ops and cannot enqueue cleanup after host shutdown.
            foreach (var send in _sends.ToArray()) send.AdoptUncertainLocked(releases);
            foreach (var entry in _entries.Values.ToArray()) Drop(entry, releases);
        }
        RunReleases(releases);
    }
    private static void RunReleases(IEnumerable<Action> releases)
    {
        List<Exception>? failures = null;
        foreach (var release in releases)
            try { release(); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        if (failures is not null) throw new AggregateException("Draft resource release failed.", failures);
    }
    private sealed class ReleaseOnce(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    public sealed class Editor : IDisposable
    {
        private readonly SessionComposerDraftStore _owner;
        private readonly Entry _entry;
        private readonly Guid _writer;
        private long _textRevision, _filesRevision;
        private bool _closed;
        internal Editor(SessionComposerDraftStore owner, Entry entry, Guid writer, ComposerDraftSnapshot snapshot)
        { _owner = owner; _entry = entry; _writer = writer; _textRevision = snapshot.TextRevision; _filesRevision = snapshot.FilesRevision; }
        public ComposerDraftKey Key => _entry.Key;
        private bool Writable => !_closed && _owner.Current(_entry) && _entry.Writer == _writer;
        public ComposerDraftSnapshot? Read()
        {
            lock (_owner._gate)
            {
                if (!Writable) return null;
                var snapshot = _owner.Snapshot(_entry);
                _textRevision = snapshot.TextRevision; _filesRevision = snapshot.FilesRevision;
                return snapshot;
            }
        }
        public bool SetText(string text)
        {
            lock (_owner._gate)
            {
                if (!Writable || _entry.TextRevision != _textRevision) return false;
                _entry.Text = text; _textRevision = ++_entry.TextRevision; _entry.Touched = _owner._clock.GetUtcNow();
            }
            _owner.Changed?.Invoke(Key);
            return true;
        }
        public bool SetFiles(IReadOnlyList<CodingAttachment> files, long? expectedRevision = null)
        {
            var releases = new List<Action>();
            lock (_owner._gate)
            {
                if (!Writable || _entry.FilesRevision != (expectedRevision ?? _filesRevision)) return false;
                var next = files.DistinctBy(f => f.Id).ToArray();
                foreach (var file in next) _owner.Hold(_entry, file);
                foreach (var file in _entry.Files) _owner.ReleaseFile(_entry, file, releases);
                _entry.Files = next; _filesRevision = ++_entry.FilesRevision; _entry.Touched = _owner._clock.GetUtcNow();
            }
            RunReleases(releases);
            _owner.Changed?.Invoke(Key);
            return true;
        }
        public void TransferFiles(IReadOnlyList<CodingAttachment> files)
        { lock (_owner._gate) if (Writable) _owner.Transfer(_entry, files); }
        public Send? CaptureSend(string restoreText, IReadOnlyList<CodingAttachment> files)
        {
            lock (_owner._gate)
            {
                if (!Writable) return null;
                foreach (var file in files) _owner.Hold(_entry, file);
                var send = new Send(_owner, _entry, _writer, restoreText, files.ToArray());
                _owner._sends.Add(send);
                return send;
            }
        }
        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (_closed) return;
                _closed = true;
                if (_entry.Writer == _writer) { _entry.Writer = null; _entry.Touched = _owner._clock.GetUtcNow(); }
            }
        }
    }

    public sealed class Send : IDisposable
    {
        private readonly SessionComposerDraftStore _owner;
        private readonly Entry _entry;
        private readonly Guid _writer;
        private readonly string _restoreText, _capturedText;
        private readonly CodingAttachment[] _files;
        private readonly long _captureRevision;
        private long? _clearRevision;
        private bool _completed, _pending;
        internal Send(SessionComposerDraftStore owner, Entry entry, Guid writer, string restoreText, CodingAttachment[] files)
        {
            _owner = owner; _entry = entry; _writer = writer; _restoreText = restoreText; _files = files;
            _captureRevision = entry.TextRevision; _capturedText = entry.Text;
        }
        /// <summary>Only this operation can mint a provisional-clear receipt.</summary>
        public bool TryClearText()
        {
            lock (_owner._gate)
            {
                if (_completed || !_owner.Current(_entry) || _entry.Writer != _writer
                    || _entry.TextRevision != _captureRevision || _clearRevision is not null) return false;
                _entry.Text = ""; _clearRevision = ++_entry.TextRevision;
                _entry.Touched = _owner._clock.GetUtcNow();
            }
            _owner.Changed?.Invoke(_entry.Key);
            return true;
        }
        /// <summary>The mailbox keeps this exact send until its idempotent command is reconciled.</summary>
        public void KeepPending() { lock (_owner._gate) if (!_completed) _pending = true; }
        public void Complete(bool accepted, bool retireFiles = true)
        {
            var releases = new List<Action>();
            lock (_owner._gate)
            {
                if (_completed) return;
                _completed = true; _pending = false; _owner._sends.Remove(this);
                if (accepted && retireFiles) _owner.Transfer(_entry, _files);
                if (_owner.Current(_entry))
                {
                    if (!accepted && _clearRevision is { } clear && _entry.Text.Length == 0 && _entry.TextRevision == clear)
                    { _entry.Text = _restoreText; _entry.TextRevision++; }
                    if (accepted)
                    {
                        // Retire either our actual provisional clear or our captured, never
                        // precleared text. Newer edits, including identical text/empty, win.
                        var expected = _clearRevision ?? _captureRevision;
                        if (_entry.TextRevision == expected && _entry.Text == (_clearRevision is null ? _capturedText : ""))
                        { _entry.Text = ""; _entry.TextRevision++; }
                        if (retireFiles)
                        {
                            var submitted = _files.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
                            foreach (var file in _entry.Files.Where(f => submitted.Contains(f.Id))) _owner.ReleaseFile(_entry, file, releases);
                            _entry.Files = _entry.Files.Where(f => !submitted.Contains(f.Id)).ToArray();
                            _entry.FilesRevision++;
                        }
                    }
                    _entry.Touched = _owner._clock.GetUtcNow();
                }
                foreach (var file in _files) _owner.ReleaseFile(_entry, file, releases);
            }
            try { RunReleases(releases); }
            finally { _owner.Changed?.Invoke(_entry.Key); }
        }
        internal void AdoptUncertainLocked(List<Action> releases)
        {
            if (_completed) return;
            _completed = true; _pending = false; _owner._sends.Remove(this);
            _owner.Transfer(_entry, _files);
            foreach (var file in _files) _owner.ReleaseFile(_entry, file, releases);
        }
        // Unknown completion retains session-owned files, never resends or invents rejection.
        // A pending mailbox owns the receipt past the component's using/finally scope.
        public void Dispose()
        {
            var releases = new List<Action>();
            lock (_owner._gate)
            {
                if (_completed || _pending) return;
                AdoptUncertainLocked(releases);
            }
            RunReleases(releases);
        }
    }
}
