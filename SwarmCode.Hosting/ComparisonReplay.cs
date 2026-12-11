using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Review;

namespace SwarmCode.Hosting;

public sealed record SavedComparison(ModelPanelReviewResult Result, string? Key, string? Path, string? SaveError)
{
    public string Details => Key is not null
        ? $"Full answers: {Path}\nReplay: /compare --replay {Key}\n\n{Result.Summary}"
        : SaveError is not null ? $"Could not save the full answers: {SaveError}\n\n{Result.Summary}" : Result.Summary;
}

public static class ComparisonReplay
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static bool TryGetKey(string? arguments, out string key)
    {
        var parts = (arguments ?? "").Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        key = parts.Length == 2 ? parts[1] : "";
        return parts.Length > 0 && parts[0] == "--replay";
    }

    public static async Task<SavedComparison> RunAsync(ModelPanelReviewService service, SwarmCodeDataPaths paths,
        ModelPanelReviewRequest request, CancellationToken ct = default)
    {
        var result = await service.ReviewAsync(request, ct).ConfigureAwait(false);
        return await SaveAsync(paths, request, result, ct).ConfigureAwait(false);
    }

    internal static async Task<SavedComparison> SaveAsync(SwarmCodeDataPaths paths, ModelPanelReviewRequest request,
        ModelPanelReviewResult result, CancellationToken ct = default)
    {
        if (result.Answers.Count == 0) return new(result, null, null, null);
        try
        {
            var key = $"{request.ConversationId ?? "~"}/{Guid.NewGuid():N}";
            using var write = request.ConversationId is { } id ? new FileTaskOwnership(paths).Write(id) : null;
            var file = FileFor(paths, key);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var stage = file + ".tmp";
            try
            {
                await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                {
                    await JsonSerializer.SerializeAsync(output, new { schemaVersion = 1, request, result }, Json, ct).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                File.Move(stage, file);
                return new(result, key, file, null);
            }
            finally { File.Delete(stage); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(result, null, null, ex.Message);
        }
    }

    public static Task<string> ReadAsync(SwarmCodeDataPaths paths, string key, CancellationToken ct = default)
        => File.ReadAllTextAsync(FileFor(paths, key), ct);

    private static string FileFor(SwarmCodeDataPaths paths, string key)
    {
        var parts = key.Split('/');
        if (parts.Length != 2 || (parts[0] != "~" && !StorageIds.IsValid(parts[0])) || !Guid.TryParseExact(parts[1], "N", out var id))
            throw new ArgumentException("Use the replay ID printed by /compare.");
        if (parts[0] != "~" && WorkspaceSessionCatalog.IsDeleted(paths, parts[0]))
            throw new FileNotFoundException("The comparison's session was deleted.");
        var folder = parts[0] == "~" ? Path.Combine(paths.RootDirectory, "comparisons")
            : Path.Combine(paths.SessionsDirectory, "attachments", parts[0], "comparisons");
        var file = Path.Combine(folder, $"{id:N}.json");
        if (!string.Equals(file, PhysicalPathIdentity.Resolve(file), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("The comparison path must stay inside the profile.");
        return file;
    }
}

public sealed partial class ConversationRunner
{
    public async Task<SavedComparison> CompareAsync(ModelPanelReviewRequest request, CancellationToken ct = default)
    {
        using var owner = BindTaskOwner();
        var saved = await ComparisonReplay.RunAsync(_services.GetRequiredService<ModelPanelReviewService>(),
            _services.GetRequiredService<SwarmCodeDataPaths>(), request with { ConversationId = ConversationId }, ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed) return saved;
            AddNoticeUnlocked(saved.SaveError is not null || !saved.Result.Success ? NoticeKind.Error : NoticeKind.Info,
                saved.Result.Headline, saved.Details);
        }
        Changed?.Invoke();
        return saved;
    }
}
