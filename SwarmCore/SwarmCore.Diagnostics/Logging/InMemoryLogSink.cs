using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace SwarmCore.Diagnostics.Logging;

public sealed record LogEntry(
    DateTime Timestamp,
    LogLevel Level,
    string Category,
    string Message,
    string? ExceptionText)
{
    public string ShortCategory
    {
        get
        {
            var lastDot = Category.LastIndexOf('.');
            return lastDot >= 0 && lastDot < Category.Length - 1
                ? Category[(lastDot + 1)..]
                : Category;
        }
    }
}

/// <summary>
/// In-memory ring-buffer sink for ILogger output. Populated by
/// <see cref="InMemoryLoggerProvider"/>; consumed by the log status bar
/// and log viewer dialog so users can see what the app is doing.
/// </summary>
public sealed class InMemoryLogSink
{
    private const int Capacity = 1000;
    private readonly LinkedList<LogEntry> _entries = new();
    private readonly object _gate = new();

    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;

    public LogEntry? Latest { get; private set; }

    /// <summary>Fires when a new entry is accepted. Handlers run on the logging thread — marshal to UI via InvokeAsync.</summary>
    public event Action<LogEntry>? EntryAdded;

    public void Add(LogEntry entry)
    {
        if (entry.Level < MinimumLevel) return;

        lock (_gate)
        {
            _entries.AddLast(entry);
            while (_entries.Count > Capacity)
            {
                _entries.RemoveFirst();
            }
            Latest = entry;
        }

        try { EntryAdded?.Invoke(entry); }
        catch { /* UI subscriber errors must not take down the logger */ }
    }

    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_gate)
        {
            return _entries.ToArray();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            Latest = null;
        }
    }
}
