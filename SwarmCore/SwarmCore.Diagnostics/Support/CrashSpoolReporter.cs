using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Crm;

namespace SwarmCore.Diagnostics.Support;

public sealed record CrashSpoolDispatchOptions(
    string SpoolDirectory,
    string Product,
    string AppVersion,
    string Platform,
    string? FormUrl,
    bool Enabled = true,
    int MaxReportsPerLaunch = 5);

public sealed record CrashSpoolDispatchResult(
    int Attempted,
    int Submitted,
    int SkippedAlreadySent,
    int Failed);

/// <summary>
/// Shared, anonymous, aggressively redacted crash/bug spooler and HTTPS CRM ticket dispatcher.
/// Writes bounded crash/bug files locally on failure and submits them on the next healthy launch.
/// </summary>
public static class CrashSpoolReporter
{
    private const int MaxSpoolFiles = 50;
    private const int MaxSentFingerprints = 500;
    private const int MaxResponseBytes = 32 * 1024;
    private const string SentFingerprintsFile = "sent-fingerprints.json";
    private const string CapabilitiesFile = "capabilities.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim DispatchGate = new(1, 1);

    private sealed record SpooledItem(
        string Kind,
        string Fingerprint,
        string Title,
        string Summary,
        string Details,
        DateTime OccurredUtc,
        string? Source = null);

    public static bool TryValidateVendorFormUrl(string? url, out Uri? endpoint)
    {
        endpoint = null;
        if (string.IsNullOrWhiteSpace(url)) return false;
        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps || parsed.Port != 443
            || parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0
            || !(parsed.Host.Equals("talavine.com", StringComparison.OrdinalIgnoreCase)
                || parsed.Host.EndsWith(".talavine.com", StringComparison.OrdinalIgnoreCase))
            || !Regex.IsMatch(parsed.AbsolutePath, @"\A/api/public/forms/[A-Za-z0-9_-]{20,80}\z", RegexOptions.CultureInvariant))
            return false;
        endpoint = parsed;
        return true;
    }

    public static string NormalizeAppVersion(string? rawVersion)
    {
        if (!string.IsNullOrWhiteSpace(rawVersion))
        {
            var trimmed = rawVersion.Trim();
            if (Version.TryParse(trimmed, out _)) return trimmed;
            var dashOrPlus = trimmed.IndexOfAny(['-', '+']);
            if (dashOrPlus > 0)
            {
                var core = trimmed[..dashOrPlus];
                if (Version.TryParse(core, out _)) return core;
            }
        }
        return "1.0.0";
    }

    public static void SpoolException(string spoolDirectory, Exception exception, string context)
    {
        if (string.IsNullOrWhiteSpace(spoolDirectory) || exception is null) return;
        try
        {
            var type = exception.GetType().FullName ?? exception.GetType().Name;
            var message = RepairSupportRedactor.RedactCrashText(exception.Message, 1500);
            var stack = RepairSupportRedactor.RedactCrashText(exception.StackTrace ?? exception.ToString(), 3500);
            var topFrame = FirstStackLine(stack);
            var fingerprint = HashHex($"{type}|{topFrame}");

            var item = new SpooledItem(
                Kind: "crash",
                Fingerprint: fingerprint,
                Title: RepairSupportRedactor.RedactCrashText($"Crash: {type}", 200),
                Summary: $"{type}: {message}",
                Details: $"Context: {RepairSupportRedactor.RedactCrashText(context, 200)}\n{stack}",
                OccurredUtc: DateTime.UtcNow,
                Source: context);

            WriteSpoolFile(spoolDirectory, "pending-crash-", item);
        }
        catch
        {
            // Crash spooling must never throw into an unhandled exception handler.
        }
    }

    public static void SpoolBugReport(string spoolDirectory, string title, string description, string source)
    {
        if (string.IsNullOrWhiteSpace(spoolDirectory) || string.IsNullOrWhiteSpace(description)) return;
        try
        {
            var safeTitle = RepairSupportRedactor.RedactCrashText(string.IsNullOrWhiteSpace(title) ? "User bug report" : title, 200);
            var safeDesc = RepairSupportRedactor.RedactCrashText(description, 3500);
            var fingerprint = HashHex($"bug|{source}|{safeTitle}|{safeDesc}");

            var item = new SpooledItem(
                Kind: "bug",
                Fingerprint: fingerprint,
                Title: safeTitle,
                Summary: safeDesc,
                Details: $"Source: {RepairSupportRedactor.RedactCrashText(source, 120)}\n{safeDesc}",
                OccurredUtc: DateTime.UtcNow,
                Source: source);

            WriteSpoolFile(spoolDirectory, "pending-bug-", item);
        }
        catch
        {
            // Bug spooling must never break interactive UI.
        }
    }

    public static async Task<CrashSpoolDispatchResult> DispatchPendingAsync(
        CrashSpoolDispatchOptions options,
        HttpClient httpClient,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);

        if (string.IsNullOrWhiteSpace(options.SpoolDirectory))
            return new(0, 0, 0, 0);

        await DispatchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PruneSpool(options.SpoolDirectory);
            if (!options.Enabled || !TryValidateVendorFormUrl(options.FormUrl, out var formUri) || formUri is null)
                return new(0, 0, 0, 0);

            if (!Directory.Exists(options.SpoolDirectory))
                return new(0, 0, 0, 0);

            var sentPath = Path.Combine(options.SpoolDirectory, SentFingerprintsFile);
            var capabilitiesPath = Path.Combine(options.SpoolDirectory, CapabilitiesFile);
            var sent = LoadSent(sentPath);
            var capabilities = LoadCapabilities(capabilitiesPath);

            var files = Directory.EnumerateFiles(options.SpoolDirectory, "pending-crash-*.json")
                .Concat(Directory.EnumerateFiles(options.SpoolDirectory, "pending-bug-*.json"))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(Math.Max(1, options.MaxReportsPerLaunch))
                .ToList();

            if (files.Count == 0)
                return new(0, 0, 0, 0);

            var version = NormalizeAppVersion(options.AppVersion);
            var product = string.IsNullOrWhiteSpace(options.Product) ? "Talavine" : options.Product.Trim();
            var platform = string.IsNullOrWhiteSpace(options.Platform) ? "unknown" : options.Platform.Trim();
            var endpoint = new Uri(formUri.AbsoluteUri.TrimEnd('/') + "/improvements");

            int attempted = 0, submitted = 0, skipped = 0, failed = 0;

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                SpooledItem? item;
                try
                {
                    item = JsonSerializer.Deserialize<SpooledItem>(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false), Json);
                }
                catch (JsonException)
                {
                    TryDelete(file);
                    continue;
                }
                catch (IOException)
                {
                    continue;
                }

                if (item is null || string.IsNullOrWhiteSpace(item.Fingerprint))
                {
                    TryDelete(file);
                    continue;
                }

                var fullFingerprint = HashHex($"{product}:{version}:{item.Fingerprint}");
                if (sent.Contains(fullFingerprint))
                {
                    TryDelete(file);
                    skipped++;
                    continue;
                }

                attempted++;
                if (!capabilities.TryGetValue(fullFingerprint, out var capability) || capability.Length != 64)
                {
                    capability = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    capabilities[fullFingerprint] = capability;
                    SaveCapabilities(capabilitiesPath, capabilities);
                }

                var isBug = string.Equals(item.Kind, "bug", StringComparison.OrdinalIgnoreCase);
                var report = new ImprovementReport(
                    Title: Bound(RepairSupportRedactor.RedactCrashText(item.Title, 200), 200),
                    Fingerprint: fullFingerprint,
                    ExpectedBehavior: isBug
                        ? "The application should complete the user's workflow cleanly without defect."
                        : "The application should handle the operation without an unhandled or native crash.",
                    ActualBehavior: Bound(RepairSupportRedactor.RedactCrashText(item.Summary, 4000), 4000),
                    Reproduction: Bound(RepairSupportRedactor.RedactCrashText($"Occurred UTC: {item.OccurredUtc:O}\n{item.Details}", 4000), 4000),
                    AcceptanceTest: isBug
                        ? "Add a regression test covering the reported behavior and verify it passes."
                        : "Add a regression test reproducing the exception/fault path and verify it completes cleanly without throwing.",
                    Product: Bound(product, 80),
                    AppVersion: version,
                    ReplyEmail: null,
                    Platform: Bound(platform, 80));

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", capability);
                    request.Content = JsonContent.Create(report, options: Json);

                    using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        failed++;
                        continue;
                    }

                    await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var bytes = new byte[MaxResponseBytes + 1];
                    var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                    if (count > MaxResponseBytes)
                    {
                        failed++;
                        continue;
                    }

                    var ticket = JsonSerializer.Deserialize<ImprovementTicket>(bytes.AsSpan(0, count), Json);
                    if (ticket is null || ticket.TicketId <= 0)
                    {
                        failed++;
                        continue;
                    }

                    sent.Add(fullFingerprint);
                    SaveSent(sentPath, sent);
                    TryDelete(file);
                    submitted++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    failed++;
                }
            }

            return new CrashSpoolDispatchResult(attempted, submitted, skipped, failed);
        }
        finally
        {
            DispatchGate.Release();
        }
    }

    private static void WriteSpoolFile(string directory, string prefix, SpooledItem item)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{prefix}{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(item, Json));
        PruneSpool(directory);
    }

    private static void PruneSpool(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var stale = Directory.EnumerateFiles(directory, "pending-crash-*.json")
                .Concat(Directory.EnumerateFiles(directory, "pending-bug-*.json"))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(MaxSpoolFiles)
                .ToList();
            foreach (var file in stale) TryDelete(file);
        }
        catch { /* best effort */ }
    }

    private static string FirstStackLine(string? stack)
    {
        if (string.IsNullOrWhiteSpace(stack)) return "no-stack";
        foreach (var raw in stack.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 0) return line;
        }
        return "no-stack";
    }

    private static string HashHex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static string Bound(string value, int max)
        => string.IsNullOrWhiteSpace(value) ? "Unspecified" : (value.Length <= max ? value : value[..max]);

    private static HashSet<string> LoadSent(string path)
    {
        try
        {
            if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path), Json) ?? [];
            return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private static void SaveSent(string path, HashSet<string> sent)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bounded = sent.TakeLast(MaxSentFingerprints).ToList();
            AtomicWrite(path, JsonSerializer.Serialize(bounded, Json));
        }
        catch { /* best effort */ }
    }

    private static Dictionary<string, string> LoadCapabilities(string path)
    {
        try
        {
            if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path), Json)
                ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private static void SaveCapabilities(string path, Dictionary<string, string> capabilities)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bounded = capabilities.TakeLast(MaxSentFingerprints).ToDictionary(k => k.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);
            AtomicWrite(path, JsonSerializer.Serialize(bounded, Json));
        }
        catch { /* best effort */ }
    }

    private static void AtomicWrite(string path, string content)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort */ }
    }
}
