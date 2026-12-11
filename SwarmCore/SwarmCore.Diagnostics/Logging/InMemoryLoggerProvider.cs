using Microsoft.Extensions.Logging;
using SwarmCore.Diagnostics.LogStorms;

namespace SwarmCore.Diagnostics.Logging;

/// <summary>
/// <see cref="ILoggerProvider"/> that forwards every log message into
/// <see cref="InMemoryLogSink"/> so the status bar / viewer dialog can
/// show users what the app is doing. The sink's <c>MinimumLevel</c>
/// gates entries at runtime.
/// <para>
/// When an <see cref="ILogStormDetector"/> is supplied, every Warning+ event
/// is also counted by it, and repeats belonging to an active storm are
/// dropped from the sink (one annotated heartbeat per interval survives) so
/// a runaway retry loop cannot flood the activity log. The file log is not
/// gated here and stays complete for after-the-fact forensics.
/// </para>
/// </summary>
public sealed class InMemoryLoggerProvider : ILoggerProvider
{
    private readonly InMemoryLogSink _sink;
    private readonly ILogStormDetector? _stormDetector;

    public InMemoryLoggerProvider(InMemoryLogSink sink, ILogStormDetector? stormDetector = null)
    {
        _sink = sink;
        _stormDetector = stormDetector;
    }

    public ILogger CreateLogger(string categoryName) => new SinkLogger(categoryName, _sink, _stormDetector);

    public void Dispose() { }

    private sealed class SinkLogger : ILogger
    {
        private const string HttpClientCategoryPrefix = "System.Net.Http.HttpClient";
        private readonly string _category;
        private readonly InMemoryLogSink _sink;
        private readonly ILogStormDetector? _stormDetector;

        public SinkLogger(string category, InMemoryLogSink sink, ILogStormDetector? stormDetector)
        {
            _category = category;
            _sink = sink;
            _stormDetector = stormDetector;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= EffectiveMinimumLevel
            && (!_category.StartsWith(HttpClientCategoryPrefix, StringComparison.Ordinal)
                || logLevel >= LogLevel.Warning);

        // The storm detector must see Warning+ even when the user raised the
        // viewer's minimum level above Warning; the sink re-applies its own
        // gate in Add, so nothing extra is shown.
        private LogLevel EffectiveMinimumLevel =>
            _stormDetector is null
                ? _sink.MinimumLevel
                : (LogLevel)Math.Min((int)_sink.MinimumLevel, (int)_stormDetector.Options.MinimumLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            string message;
            try { message = formatter(state, exception) ?? string.Empty; }
            catch { return; }

            var exceptionText = exception?.ToString();

            if (_stormDetector is not null)
            {
                LogStormObservation observation;
                try
                {
                    observation = _stormDetector.Observe(logLevel, _category, message, exceptionText);
                }
                catch
                {
                    observation = LogStormObservation.PassThrough;
                }

                if (observation.Suppress) return;
                if (observation.Annotation is not null)
                {
                    message += observation.Annotation;
                }
            }

            _sink.Add(new LogEntry(
                Timestamp: DateTime.Now,
                Level: logLevel,
                Category: _category,
                Message: message,
                ExceptionText: exceptionText));
        }
    }
}
