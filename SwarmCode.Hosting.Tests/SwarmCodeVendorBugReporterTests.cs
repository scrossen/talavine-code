using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Improvement;
using SwarmCore.Abstractions.Crm;

namespace SwarmCode.Hosting.Tests;

public sealed class SwarmCodeVendorBugReporterTests : IDisposable
{
    private const string ValidFormUrl = "https://support.talavine.com/api/public/forms/0123456789abcdefghij";
    private readonly string _dir;

    public SwarmCodeVendorBugReporterTests()
    {
        _dir = Path.Combine(global::Talavine.TestSupport.TestTempRoot.RunRoot, $"swarmcode-vendor-bug-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        Assert.True(global::Talavine.TestSupport.TestTempRoot.DeleteDirectory(_dir), "Fixture scratch cleanup failed.");
    }

    [Fact]
    public void Preferences_AutomaticCrashReportingEnabled_DefaultsTrue()
    {
        var paths = new SwarmCodeDataPaths(_dir);
        var store = new AppPreferencesStore(paths);
        Assert.True(store.Current.AutomaticCrashReportingEnabled);
    }

    [Fact]
    public async Task DispatchPendingAsync_SubmitsCrashAndUserBugForTalavineCode_AndHonorsOptOut()
    {
        var paths = new SwarmCodeDataPaths(_dir);
        var store = new AppPreferencesStore(paths);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["RepairSupport:CrmFormUrl"] = ValidFormUrl })
            .Build();

        var sent = new List<ImprovementReport>();
        using var http = new HttpClient(new StubHttpMessageHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            var report = JsonSerializer.Deserialize<ImprovementReport>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            sent.Add(report);
            var ticket = new ImprovementTicket(90 + sent.Count, $"TKT-{sent.Count:D5}", report, ImprovementStage.Reported);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(ticket, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json")
            };
        }));

        var reporter = new SwarmCodeVendorBugReporter(paths, store, config, "1.0.5", http);

        try
        {
            throw new InvalidOperationException("Panel failed at /Users/dev/src Authorization: Bearer mysecrettoken99");
        }
        catch (Exception ex)
        {
            reporter.SpoolException(ex, "ui-crash");
        }

        reporter.SpoolUserBug("Chat scroll jumps when alice@example.com pastes /Users/alice/file.cs");

        store.Update(p => p.AutomaticCrashReportingEnabled = false);
        var optedOut = await reporter.DispatchPendingAsync();
        Assert.Equal(0, optedOut.Submitted);
        Assert.Empty(sent);

        store.Update(p => p.AutomaticCrashReportingEnabled = true);
        var dispatched = await reporter.DispatchPendingAsync();
        Assert.Equal(2, dispatched.Submitted);
        Assert.Equal(2, sent.Count);
        Assert.All(sent, r =>
        {
            Assert.Equal("TalavineCode", r.Product);
            Assert.Equal("1.0.5", r.AppVersion);
            Assert.Null(r.ReplyEmail);
            Assert.DoesNotContain("/Users/dev", r.ActualBehavior, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/Users/alice", r.ActualBehavior, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("alice@example.com", r.ActualBehavior, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("mysecrettoken99", r.ActualBehavior, StringComparison.OrdinalIgnoreCase);
        });
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }
}
