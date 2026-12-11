using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SwarmCore.Diagnostics.Support;

namespace SwarmCode.Hosting.Improvement;

/// <summary>
/// Anonymous, redacted crash and <c>/bug</c> spooler + vendor CRM dispatcher for Talavine Code.
/// Enabled by default (opt-out via <see cref="AppPreferences.AutomaticCrashReportingEnabled"/>).
/// </summary>
public sealed class SwarmCodeVendorBugReporter
{
    private static readonly Lazy<HttpClient> SharedHttpClient = new(() =>
        new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30)
        });

    private readonly SwarmCodeDataPaths _paths;
    private readonly AppPreferencesStore _preferences;
    private readonly IConfiguration _configuration;
    private readonly string _appVersion;
    private readonly HttpClient _httpClient;
    private readonly ILogger? _logger;

    public SwarmCodeVendorBugReporter(
        SwarmCodeDataPaths paths,
        AppPreferencesStore preferences,
        IConfiguration configuration,
        string? appVersion = null,
        HttpClient? httpClient = null,
        ILogger? logger = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _appVersion = CrashSpoolReporter.NormalizeAppVersion(
            appVersion ?? typeof(SwarmCodeVendorBugReporter).Assembly.GetName().Version?.ToString());
        _httpClient = httpClient ?? SharedHttpClient.Value;
        _logger = logger;
    }

    public static string GetSpoolDirectory(SwarmCodeDataPaths paths)
        => Path.Combine(paths.LogsDirectory, "vendor-crash-spool");

    public void SpoolException(Exception exception, string context)
    {
        if (exception is null) return;
        CrashSpoolReporter.SpoolException(GetSpoolDirectory(_paths), exception, context);
    }

    public void SpoolUserBug(string description)
    {
        if (string.IsNullOrWhiteSpace(description)) return;
        var trimmed = description.Trim();
        var title = trimmed.Length <= 120 ? $"Talavine Code bug: {trimmed}" : $"Talavine Code bug: {trimmed[..120]}";
        CrashSpoolReporter.SpoolBugReport(GetSpoolDirectory(_paths), title, trimmed, "user-bug-command");
    }

    public async Task<CrashSpoolDispatchResult> DispatchPendingAsync(CancellationToken ct = default)
    {
        var prefs = _preferences.ReadForTaskControl();
        var formUrl = prefs.VendorSupportFormUrl;
        if (string.IsNullOrWhiteSpace(formUrl))
            formUrl = _configuration["RepairSupport:CrmFormUrl"];
        if (string.IsNullOrWhiteSpace(formUrl))
            formUrl = Environment.GetEnvironmentVariable("TALAVINE_SUPPORT_FORM_URL");

        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst() ? "mac" : "linux";
        var platform = $"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

        try
        {
            var result = await CrashSpoolReporter.DispatchPendingAsync(
                new CrashSpoolDispatchOptions(
                    SpoolDirectory: GetSpoolDirectory(_paths),
                    Product: "TalavineCode",
                    AppVersion: _appVersion,
                    Platform: platform,
                    FormUrl: formUrl,
                    Enabled: prefs.AutomaticCrashReportingEnabled),
                _httpClient,
                ct).ConfigureAwait(false);

            if (result.Submitted > 0)
                _logger?.LogInformation("Submitted {Count} anonymous Talavine Code bug/crash ticket(s).", result.Submitted);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Talavine Code vendor bug dispatch skipped cleanly.");
            return new(0, 0, 0, 0);
        }
    }
}
