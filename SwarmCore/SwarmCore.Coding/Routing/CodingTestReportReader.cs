using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SwarmCore.Coding.Ide;

namespace SwarmCore.Coding.Routing;

internal static partial class CodingTestReportReader
{
    internal const int MaxReportBytes = 4 * 1024 * 1024;
    private const int MaxNodes = 150_000;
    private const int MaxFailures = 25;
    private const int MaxTests = 100_000;
    private static readonly XNamespace TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    internal sealed record Report(CodingTestRunStatus Status, CodingTestCounts? Counts, TimeSpan? Duration,
        IReadOnlyList<CodingTestFailure> Failures);

    public static Report Read(byte[] bytes, CodingTestReportKind kind, string root, string workingDirectory, Func<string, string> scrub)
    {
        try
        {
            if (bytes.Length is 0 or > MaxReportBytes) return Invalid();
            using var source = new MemoryStream(bytes, writable: false);
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxReportBytes };
            using (var guard = XmlReader.Create(source, settings))
            {
                var nodes = 0;
                while (guard.Read()) if (guard.Depth > 64 || ++nodes > MaxNodes) return Invalid();
            }
            source.Position = 0;
            using var reader = XmlReader.Create(source, settings);
            var document = XDocument.Load(reader);
            if (document.Root is not { } element) return Invalid();
            var details = new Details(root, workingDirectory, scrub);
            return kind == CodingTestReportKind.Trx ? ReadTrx(element, details) : ReadJUnit(element, details);
        }
        catch (XmlException) { return Invalid(); }
        catch (Contradiction) { return new(CodingTestRunStatus.InconsistentReport, null, null, []); }
    }

    private sealed class Contradiction : Exception;
    private static Report Invalid() => new(CodingTestRunStatus.InvalidReport, null, null, []);

    private record struct Tally(int Total, int Passed, int Failed, int Errors, int Skipped)
    {
        public static Tally operator +(Tally left, Tally right) => new(left.Total + right.Total,
            left.Passed + right.Passed, left.Failed + right.Failed, left.Errors + right.Errors, left.Skipped + right.Skipped);

        public CodingTestCounts Counts => Total <= MaxTests ? new(Total, Total - Skipped, Passed, Failed, Errors, Skipped)
            : throw new Contradiction();
    }

    private static Report Complete(Tally tally, TimeSpan? duration, Details details, bool processFailed = false)
    {
        var status = processFailed ? CodingTestRunStatus.ProcessFailed
            : tally.Failed > 0 ? CodingTestRunStatus.FailedTests
            : tally.Errors > 0 ? CodingTestRunStatus.ProcessFailed
            : tally.Total == tally.Skipped ? CodingTestRunStatus.NoTests : CodingTestRunStatus.Passed;
        return new(status, tally.Counts, duration, details.Failures);
    }

    private static Report ReadTrx(XElement root, Details details)
    {
        if (root.Name != TrxNamespace + "TestRun") return Invalid();
        var summary = One(root, TrxNamespace + "ResultSummary");
        var counters = summary is null ? null : One(summary, TrxNamespace + "Counters");
        if (summary is null || counters is null || (string?)summary.Attribute("outcome") is not { } outcome) return Invalid();
        var results = One(root, TrxNamespace + "Results");
        var tally = default(Tally);
        var incomplete = false;
        var executionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in results?.Elements() ?? []) tally += CountTrxCase(result);
        foreach (var attr in counters.Attributes())
        {
            if (attr.IsNamespaceDeclaration) continue;
            var value = Integer(attr.Value);
            if (attr.Name.LocalName is "aborted" or "timeout" or "notRunnable" or "inconclusive" or "passedButRunAborted"
                or "disconnected" or "inProgress" or "pending" || attr.Name.LocalName is not
                ("total" or "executed" or "passed" or "failed" or "error" or "notExecuted" or "completed" or "warning")) incomplete |= value != 0;
        }
        if (incomplete || outcome is "Aborted" or "Timeout" or "Disconnected" or "NotRunnable" or "Error" or "PassedButRunAborted"
            || One(summary, TrxNamespace + "RunInfos")?.Elements(TrxNamespace + "RunInfo")
                .Any(info => (string?)info.Attribute("outcome") is "Error" or "Failed") == true)
            return new(CodingTestRunStatus.ProcessFailed, null, TrxDuration(root), details.Failures);

        var counts = tally.Counts;
        RequireCount(counters, "total", counts.Total);
        RequireCount(counters, "executed", counts.Executed);
        RequireCount(counters, "passed", counts.Passed);
        RequireCount(counters, "failed", counts.Failed);
        RequireCount(counters, "error", counts.Errors, optional: true);
        // VSTest leaves notExecuted at 0 and includes skips only in total minus executed.
        if (counters.Attribute("notExecuted") is { } skipped && Integer(skipped.Value) is var skipCount
            && skipCount != 0 && skipCount != counts.Skipped) throw new Contradiction();
        if (outcome == "Failed" && counts.Failed + counts.Errors == 0)
            return Complete(tally, TrxDuration(root), details, processFailed: true);
        if (outcome is not ("Completed" or "Passed" or "Failed") || outcome == "Passed" && counts.Failed + counts.Errors != 0)
            throw new Contradiction();
        return Complete(tally, TrxDuration(root), details);

        Tally CountTrxCase(XElement test)
        {
            if (test.Name != TrxNamespace + "UnitTestResult" || (string?)test.Attribute("outcome") is not { } resultOutcome)
                throw new Contradiction();
            if ((string?)test.Attribute("executionId") is { } id && (!Guid.TryParse(id, out _) || !executionIds.Add(id))) throw new Contradiction();
            if (One(test, TrxNamespace + "InnerResults") is { } nested)
            {
                var rows = default(Tally);
                foreach (var inner in nested.Elements()) rows += CountTrxCase(inner);
                if (resultOutcome is not ("Passed" or "Failed" or "NotExecuted" or "Skipped")) return Incomplete();
                if (incomplete) return rows;
                var matches = resultOutcome switch
                {
                    "Passed" => rows.Passed > 0 && rows.Failed + rows.Errors == 0,
                    "Failed" => rows.Failed + rows.Errors != 0,
                    _ => rows.Total > 0 && rows.Total == rows.Skipped,
                };
                if (!matches) throw new Contradiction();
                return rows;
            }
            var error = test.Element(TrxNamespace + "Output")?.Element(TrxNamespace + "ErrorInfo");
            var message = (string?)error?.Element(TrxNamespace + "Message");
            var stack = (string?)error?.Element(TrxNamespace + "StackTrace");
            var name = (string?)test.Attribute("testName");
            if (string.IsNullOrWhiteSpace(name)) throw new Contradiction();
            return resultOutcome switch
            {
                "Passed" => new(1, 1, 0, 0, 0),
                "NotExecuted" or "Skipped" => new(1, 0, 0, 0, 1),
                "Failed" => details.Add(name, CodingTestFailureKind.Failed, message, stack),
                "Error" => details.Add(name, CodingTestFailureKind.Error, message, stack),
                _ => Incomplete(),
            };
        }

        Tally Incomplete() { incomplete = true; return default; }
    }

    private static TimeSpan? TrxDuration(XElement root)
    {
        var times = One(root, TrxNamespace + "Times");
        if (times is null) return null;
        if (!DateTimeOffset.TryParse((string?)times.Attribute("start"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)
            || !DateTimeOffset.TryParse((string?)times.Attribute("finish"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var finish)
            || finish < start) throw new Contradiction();
        return finish - start;
    }

    private static Report ReadJUnit(XElement root, Details details)
    {
        if (root.Name != "testsuites" && root.Name != "testsuite") return Invalid();
        var nodeSummary = root.Name == "testsuites" ? ReadNodeSummary(root) : null;
        var node = nodeSummary is not null;
        var pytest = root.Name == "testsuites" && (string?)root.Attribute("name") == "pytest tests";
        var tally = VisitSuite(root);
        if (nodeSummary is not null)
        {
            if (nodeSummary.Cancelled != 0) details.ProcessFailed = true;
            else if (nodeSummary.Tests != tally.Total || nodeSummary.Passed != tally.Passed || nodeSummary.Failed != tally.Failed + tally.Errors
                || nodeSummary.Skipped + nodeSummary.Todo != tally.Skipped) throw new Contradiction();
        }
        var duration = JUnitDuration(root) ?? (nodeSummary is null ? null : TimeSpan.FromMilliseconds(nodeSummary.Milliseconds));
        if (duration is null && root.Name == "testsuites" && root.Elements("testsuite").SingleOrDefaultSafe() is { } suite) duration = JUnitDuration(suite);
        return Complete(tally, duration, details, details.ProcessFailed);

        Tally VisitSuite(XElement suite)
        {
            var counts = default(Tally);
            var children = 0;
            var childFailures = 0;
            var childSkips = 0;
            var legacyChildSkips = 0;
            var pytestFailures = new Dictionary<(string? Class, string? Name), int>();
            var pytestErrors = new Dictionary<(string? Class, string? Name), int>();
            foreach (var child in suite.Elements())
            {
                var isSuite = child.Name == "testsuite";
                Tally row;
                if (isSuite) row = VisitSuite(child);
                else if (child.Name == "testcase" && (suite.Name == "testsuite" || node)) row = VisitCase(child);
                else if (child.Name == "properties" || child.Name == "system-out" || child.Name == "system-err") continue;
                else throw new Contradiction();

                children++;
                var hasFailure = isSuite ? OptionalCount(child, "failures") is > 0 : child.Element("failure") is not null;
                if (hasFailure) childFailures++;
                var legacySkipped = isSuite ? hasFailure : child.Element("skipped") is not null;
                var skipped = isSuite ? OptionalCount(child, "skipped") is > 0 : legacySkipped;
                if (legacySkipped) legacyChildSkips++;
                if (skipped) childSkips++;
                if (pytest && !isSuite && (row.Failed == 1 ^ row.Errors == 1))
                {
                    var key = ((string?)child.Attribute("classname"), (string?)child.Attribute("name"));
                    var outcomes = row.Failed == 1 ? pytestFailures : pytestErrors;
                    outcomes[key] = outcomes.GetValueOrDefault(key) + 1;
                }
                counts += row;
            }
            var declared = OptionalCount(suite, "tests");
            if (pytest && declared is not null && declared < counts.Total)
            {
                // pytest can emit one failed call and a second teardown-error row for the same test.
                var duplicatePairs = pytestFailures.Sum(pair => Math.Min(pair.Value, pytestErrors.GetValueOrDefault(pair.Key)));
                if (counts.Total - declared != duplicatePairs) throw new Contradiction();
                counts = counts with { Total = counts.Total - duplicatePairs };
            }
            if (node)
            {
                RequireCount(suite, "tests", children, optional: suite == root);
                RequireCount(suite, "failures", childFailures, optional: suite == root);
                var reportedSkips = OptionalCount(suite, "skipped");
                if (reportedSkips is not null && reportedSkips != childSkips && reportedSkips != legacyChildSkips) throw new Contradiction();
                RequireCount(suite, "errors", 0, optional: suite == root);
            }
            else
            {
                RequireCount(suite, "tests", counts.Total, optional: true);
                RequireCount(suite, "failures", counts.Failed, optional: true);
                RequireCount(suite, "errors", counts.Errors, optional: true);
                RequireCount(suite, "skipped", counts.Skipped, optional: true);
            }
            if (OptionalCount(suite, "disabled") is > 0 || JUnitDuration(suite) is { Ticks: < 0 }) throw new Contradiction();
            return counts;
        }

        Tally VisitCase(XElement test)
        {
            if ((string?)test.Attribute("name") is not { Length: > 0 } name || JUnitDuration(test) is { Ticks: < 0 }
                || (string?)test.Attribute("status") is not (null or "run" or "passed")
                || (string?)test.Attribute("result") is not (null or "completed")) throw new Contradiction();
            foreach (var element in test.Elements())
                if (element.Name.Namespace != XNamespace.None || element.Name.LocalName is not ("failure" or "error" or "skipped" or "system-out" or "system-err" or "properties"))
                    throw new Contradiction();
            var error = One(test, "error");
            var failure = One(test, "failure");
            var skipped = test.Elements("skipped").ToArray();
            if (skipped.Length > 0)
            {
                if (error is not null || failure is not null && !(node && skipped.Any(item => (string?)item.Attribute("type") == "todo")))
                    throw new Contradiction();
                return new(1, 0, 0, 0, 1);
            }
            if (failure is null && error is null)
            {
                if (test.Attribute("failure") is not null) throw new Contradiction();
                return new(1, 1, 0, 0, 0);
            }
            var file = (string?)test.Attribute("file");
            var line = (string?)test.Attribute("line");
            if (failure is not null)
            {
                var type = (string?)failure.Attribute("type");
                if (node && type is "incomplete" or "cancelledByParent" or "testTimeoutFailure" or "hookFailed" or "uncaughtException" or "unhandledRejection")
                    details.ProcessFailed = true;
                details.Add(name, CodingTestFailureKind.Failed, (string?)failure.Attribute("message"), failure.Value, file, line, pytest);
            }
            if (error is not null) details.Add(name, CodingTestFailureKind.Error, (string?)error.Attribute("message"), error.Value, file, line, pytest);
            return new(1, 0, failure is null ? 0 : 1, error is null ? 0 : 1, 0);
        }
    }

    private sealed record NodeSummary(int Tests, int Passed, int Failed, int Cancelled, int Skipped, int Todo, double Milliseconds);

    private static NodeSummary? ReadNodeSummary(XElement root)
    {
        var comments = root.Nodes().OfType<XComment>().Select(comment => comment.Value.Trim().Split(' ', 2)).Where(parts => parts.Length == 2);
        string[] markers = ["tests", "suites", "pass", "fail", "cancelled", "skipped", "todo", "duration_ms"];
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parts in comments.Where(parts => markers.Contains(parts[0])))
            if (!values.TryAdd(parts[0], parts[1])) throw new Contradiction();
        if (values.Count == 0) return null;
        if (values.Count != markers.Length) throw new Contradiction();
        _ = Integer(values["suites"]);
        var milliseconds = Number(values["duration_ms"], 86400000d * 30);
        return new(Integer(values["tests"]), Integer(values["pass"]), Integer(values["fail"]), Integer(values["cancelled"]),
            Integer(values["skipped"]), Integer(values["todo"]), milliseconds);
    }

    private static TimeSpan? JUnitDuration(XElement element) => element.Attribute("time") is { } time
        ? TimeSpan.FromSeconds(Number(time.Value, 86400d * 30)) : null;

    private static double Number(string text, double maximum) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value) && value >= 0 && value <= maximum ? value : throw new Contradiction();

    private static int Integer(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        && value is >= 0 and <= MaxTests ? value : throw new Contradiction();

    private static int? OptionalCount(XElement element, string name) => element.Attribute(name) is { } attr ? Integer(attr.Value) : null;

    private static void RequireCount(XElement element, string name, int expected, bool optional = false)
    {
        var actual = OptionalCount(element, name);
        if (actual is null ? !optional : actual != expected) throw new Contradiction();
    }

    private static XElement? One(XElement element, XName name)
    {
        using var matching = element.Elements(name).GetEnumerator();
        if (!matching.MoveNext()) return null;
        var first = matching.Current;
        return matching.MoveNext() ? throw new Contradiction() : first;
    }

    private static XElement? SingleOrDefaultSafe(this IEnumerable<XElement> elements)
    {
        using var iterator = elements.GetEnumerator();
        if (!iterator.MoveNext()) return null;
        var first = iterator.Current;
        return iterator.MoveNext() ? null : first;
    }

    [GeneratedRegex(@"(?:\s+in\s+|\()?(?<path>(?:[A-Za-z]:)?[^:\r\n(]+\.[A-Za-z][A-Za-z0-9]{0,8}):(?:line\s+)?(?<line>\d+)(?::\d+)?(?:\)|:|$)", RegexOptions.CultureInvariant)]
    private static partial Regex StackLocation();

    private sealed class Details(string root, string workingDirectory, Func<string, string> scrub)
    {
        public List<CodingTestFailure> Failures { get; } = [];
        public bool ProcessFailed { get; set; }

        public Tally Add(string? name, CodingTestFailureKind kind, string? message, string? stack, string? file = null, string? line = null, bool zeroBased = false)
        {
            if (Failures.Count < MaxFailures)
            {
                var selectedFile = DisplayPath(file);
                var selectedLine = ParseLine(line, zeroBased);
                if (selectedFile is null || selectedLine is null)
                {
                    foreach (var text in (stack ?? "")[..Math.Min(stack?.Length ?? 0, 16_384)].Split('\n'))
                    {
                        var match = StackLocation().Match(text.Trim());
                        if (!match.Success || DisplayPath(match.Groups["path"].Value.Trim()) is not { } path) continue;
                        selectedFile = path;
                        selectedLine = ParseLine(match.Groups["line"].Value, false);
                        break;
                    }
                }
                Failures.Add(new(Clean(name ?? "Test", 250), kind, Clean(string.IsNullOrWhiteSpace(message) ? stack?.Trim() ?? "" : message, 1400),
                    selectedFile is null ? null : Clean(selectedFile, 600), selectedFile is null ? null : selectedLine));
            }
            return kind == CodingTestFailureKind.Failed ? new(1, 0, 1, 0, 0) : new(1, 0, 0, 1, 0);
        }

        private string Clean(string value, int max)
        {
            var safe = scrub(value);
            safe = new string(safe.Where(c => !char.IsControl(c) || c is '\n' or '\t').ToArray());
            return safe.Length <= max ? safe : safe[..max] + "…";
        }

        private string? DisplayPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Any(char.IsControl) || path.Contains("://", StringComparison.Ordinal)
                || path.Split(['/', '\\']).Contains("..", StringComparer.Ordinal)) return null;
            try
            {
                var full = Path.GetFullPath(path, workingDirectory);
                return EditorPathPolicy.IsUnder(full, root) ? EditorPathPolicy.Display(full, root) : null;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return null; }
        }

        private static int? ParseLine(string? value, bool zeroBased) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var line)
            && line >= (zeroBased ? 0 : 1) && line < int.MaxValue ? line + (zeroBased ? 1 : 0) : null;
    }
}
