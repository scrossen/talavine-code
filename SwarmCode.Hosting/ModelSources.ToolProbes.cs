using System.Text.Json;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting;

public sealed partial class ModelSourcesStore
{
    private const int MaxToolProbeReceipts = 64;
    private const int MaxToolProbeFileBytes = 256 * 1024;
    private string ToolProbePath => path + ".probes";

    public async Task<OllamaModelTest> TestArtifactAsync(ModelSourcesDocument baseline, string endpoint, string model,
        string expectedDigest, OllamaSetupClient client, CancellationToken ct = default)
        => (await TestArtifactAndSaveAsync(baseline, endpoint, model, expectedDigest, client, ct).ConfigureAwait(false)).Result.AsModelTest();

    public async Task<OllamaToolProbeEvidence> TestArtifactAndSaveAsync(ModelSourcesDocument baseline, string endpoint, string model,
        string expectedDigest, OllamaSetupClient client, CancellationToken ct = default)
    {
        var key = OllamaToolProbeKey.Create(endpoint, model, expectedDigest);
        using var fence = await DispatchFenceAsync(endpoint, model, writer: false, ct).ConfigureAwait(false);
        Guid epoch;
        long sequence;
        using (var lease = await LeaseAsync(ct).ConfigureAwait(false))
        {
            CheckToolProbeSource(Read(), baseline, key);
            // The first explicit probe gives legacy or implicit sources an identity through their checked writer.
            if (baseline.Generation == Guid.Empty)
            {
                await WriteCurrentAsync(baseline, baseline, ct).ConfigureAwait(false);
                baseline = Read();
            }

            var ledger = ReadToolProbeLedger() ?? new(Guid.NewGuid(), 0, 0, []);
            epoch = ledger.Epoch;
            sequence = checked(ledger.Sequence + 1);
            await SaveToolProbeLedgerAsync(ledger with { Sequence = sequence }, ct).ConfigureAwait(false);
        }

        // The same tag lease covers the client’s final digest/locality observation and the checked commit.
        var result = await client.ProbeExactAsync(endpoint, model, expectedDigest,
            () => CheckToolProbeSource(Read(), baseline, key), ct).ConfigureAwait(false);
        using (var lease = await LeaseAsync(ct).ConfigureAwait(false))
        {
            var current = Read();
            CheckToolProbeSource(current, baseline, key);
            var ledger = ReadToolProbeLedger();
            if (ledger is null || ledger.Epoch != epoch || ledger.Sequence < sequence || sequence <= ledger.DiscardedThrough
                || ledger.Receipts.Any(item => item.Evidence.Key == key && item.Sequence > sequence))
                throw new InvalidOperationException("Tool test evidence changed during the request. Check the current saved result.");

            var evidence = new OllamaToolProbeEvidence(key, result);
            var receipts = ledger.Receipts.Where(item => item.Evidence.Key != key)
                .Append(new(sequence, current.Generation, ToolProbeSourceId(current, key), evidence))
                .OrderByDescending(item => item.Sequence).ToArray();
            if (receipts.Length > MaxToolProbeReceipts && sequence <= receipts[MaxToolProbeReceipts].Sequence)
                throw new InvalidOperationException("Newer tool tests filled the evidence history before this test finished.");
            var discarded = receipts.Length > MaxToolProbeReceipts
                ? Math.Max(ledger.DiscardedThrough, receipts[MaxToolProbeReceipts].Sequence) : ledger.DiscardedThrough;
            ct.ThrowIfCancellationRequested();
            await SaveToolProbeLedgerAsync(ledger with
            {
                DiscardedThrough = discarded,
                Receipts = receipts.Take(MaxToolProbeReceipts).ToArray(),
            }, ct).ConfigureAwait(false);
            return evidence;
        }
    }

    /// <summary>Saved evidence scoped to the displayed model source generation. Never contacts Ollama.</summary>
    public IReadOnlyList<OllamaToolProbeEvidence> ReadToolProbeEvidence(ModelSourcesDocument source)
    {
        if (source.Generation == Guid.Empty) return [];
        try
        {
            if (Read().Identity != source.Identity) return [];
            return ReadToolProbeLedger()?.Receipts.Where(receipt => receipt.SourceGeneration == source.Generation
                && receipt.SourceId == ToolProbeSourceId(source, receipt.Evidence.Key)
                && receipt.Evidence.Key.Revision == OllamaToolProbeKey.CurrentRevision)
                .Select(receipt => receipt.Evidence).ToArray() ?? [];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private static void CheckToolProbeSource(ModelSourcesDocument current, ModelSourcesDocument baseline, OllamaToolProbeKey key)
    {
        RequireBaseline(current, baseline);
        var row = current.ManagedArtifacts.SingleOrDefault(artifact => artifact.Matches(key.Endpoint, key.Model));
        if (row is not null && (row.State == ManagedOllamaState.Pulling || !ManagedOllamaArtifact.SameDigest(row.InstalledDigest, key.Digest)))
            throw new InvalidOperationException("Refresh the downloaded model before testing its exact installed version.");
    }

    private static string? ToolProbeSourceId(ModelSourcesDocument source, OllamaToolProbeKey key) =>
        source.Sources.FirstOrDefault(item => item.Kind == "Ollama" && ManagedOllamaArtifact.EndpointKey(item.Endpoint) == key.Endpoint)?.Id;

    private Task SaveToolProbeLedgerAsync(ToolProbeLedger ledger, CancellationToken ct)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(ledger, Json).Length > MaxToolProbeFileBytes)
            throw new InvalidOperationException("The tool test evidence is too large to save.");
        return AtomicWriteAsync(ToolProbePath, ledger, ct);
    }

    private ToolProbeLedger? ReadToolProbeLedger()
    {
        try
        {
            using var stream = new FileStream(ToolProbePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxToolProbeFileBytes) throw new InvalidDataException("The saved tool test evidence is too large.");
            if (JsonSerializer.Deserialize<ToolProbeLedger>(stream, Json) is not { Receipts: not null } ledger
                || ledger.Epoch == Guid.Empty || ledger.Sequence < ledger.DiscardedThrough || ledger.DiscardedThrough < 0
                || ledger.Receipts.Length > MaxToolProbeReceipts
                || ledger.Receipts.Any(item => item is not { Evidence.Key: not null, Evidence.Result: not null }
                    || item.Sequence <= ledger.DiscardedThrough || item.Sequence > ledger.Sequence || item.SourceGeneration == Guid.Empty
                    || !Enum.IsDefined(item.Evidence.Result.Verdict))
                || ledger.Receipts.Select(item => item.Evidence.Key).Distinct().Count() != ledger.Receipts.Length)
                throw new InvalidDataException("The saved tool test evidence could not be read.");
            return ledger;
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private sealed record ToolProbeLedger(Guid Epoch, long Sequence, long DiscardedThrough, ToolProbeReceipt[] Receipts);
    private sealed record ToolProbeReceipt(long Sequence, Guid SourceGeneration, string? SourceId, OllamaToolProbeEvidence Evidence);
}
