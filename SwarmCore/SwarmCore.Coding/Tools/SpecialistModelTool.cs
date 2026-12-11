using System.ComponentModel;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Tools;

public static class SpecialistCapabilities
{
    public const string Vision = "vision";
    public const string FastExtract = "fast_extract";
}

public sealed record SpecialistModelDescriptor(
    string Capability,
    string Provider,
    string Model,
    string Label,
    bool IsLocal,
    SwarmCore.Abstractions.LlmRouting.LocalInferenceRoute? LocalInferenceRoute = null);

public sealed record SpecialistModelQuery(
    string? ActiveProvider = null,
    string? ActiveModel = null,
    bool LocalInferenceOnly = false);

public sealed record SpecialistModelCall(
    string Capability,
    string Prompt,
    byte[]? ImageBytes = null,
    string? ImageMediaType = null,
    string? TextInput = null,
    int? MaxTokens = null);

public sealed record SpecialistModelResponse(
    string Text,
    string Provider,
    string Model,
    int? InputTokens = null,
    int? OutputTokens = null);

public interface ISpecialistModelResolver
{
    ValueTask<IReadOnlyList<SpecialistModelDescriptor>> GetAvailableAsync(
        SpecialistModelQuery? query,
        CancellationToken ct = default);
}

public sealed class NoSpecialistModelResolver : ISpecialistModelResolver
{
    public ValueTask<IReadOnlyList<SpecialistModelDescriptor>> GetAvailableAsync(
        SpecialistModelQuery? query,
        CancellationToken ct = default)
        => ValueTask.FromResult<IReadOnlyList<SpecialistModelDescriptor>>([]);
}

public interface ISpecialistModelInvoker
{
    Task<SpecialistModelResponse> InvokeAsync(
        SpecialistModelDescriptor descriptor,
        SpecialistModelCall call,
        CancellationToken ct = default);
}

/// <summary>
/// Read-only tool delegating focused vision inspection or bounded local extraction to a
/// host-selected complementary specialist model. Hidden from turns when no specialist exists.
/// </summary>
public sealed class SpecialistModelTool(
    ISandboxPathResolver sandbox,
    ISpecialistModelResolver resolver,
    ISpecialistModelInvoker? invoker = null,
    ICurrentTurnContextAccessor? turnContext = null)
{
    public const string ToolId = "models.call_specialist";
    public const int MaxPromptChars = 8192;
    public const int MaxTextInputChars = 32_768;
    public const long MaxImageBytes = 10L * 1024 * 1024;

    private static readonly IReadOnlyDictionary<string, string> ImageMediaTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".webp"] = "image/webp",
            [".gif"] = "image/gif",
        };

    public sealed class Input
    {
        [Description("Specialist capability to invoke: 'vision' (inspect an image file in the workspace) or 'fast_extract' (bounded extraction over text).")]
        public required string Capability { get; set; }

        [Description("Focused question or extraction instruction for the specialist model (1-8192 characters).")]
        public required string Prompt { get; set; }

        [Description("Workspace-relative path to an image (.png, .jpg, .jpeg, .webp, .gif, <= 10 MB). Required for 'vision'; disallowed for 'fast_extract'.")]
        public string? ImagePath { get; set; }

        [Description("Bounded text input to analyze (1-32768 characters). Required for 'fast_extract'.")]
        public string? TextInput { get; set; }

        [Description("Optional output token cap (64-4096).")]
        public int? MaxTokens { get; set; }
    }

    public sealed record Output(
        bool Ok,
        string? Error = null,
        string? Text = null,
        string? Provider = null,
        string? Model = null,
        string? Capability = null,
        string? Label = null);

    private ToolDescriptor? _descriptor;

    public ToolDescriptor Descriptor => _descriptor ??= ToolDescriptor.Create<Input, Output>(
        ToolId,
        "coding",
        "Delegate a focused single-shot 'vision' (workspace image inspection) or 'fast_extract' (bounded text extraction) sub-task to a complementary specialist model.",
        ToolCostClass.External,
        ToolSideEffect.ReadOnly,
        ExecuteAsync,
        keywords: ["specialist", "vision", "image", "extract", "model"]);

    public async Task<Output> ExecuteAsync(Input input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var capability = NormalizeCapability(input.Capability);
        if (capability is null)
            return Fail($"Unsupported capability '{input.Capability}'. Use '{SpecialistCapabilities.Vision}' or '{SpecialistCapabilities.FastExtract}'.");

        if (string.IsNullOrWhiteSpace(input.Prompt))
            return Fail("Prompt is required.");
        if (input.Prompt.Length > MaxPromptChars)
            return Fail($"Prompt exceeds maximum length of {MaxPromptChars} characters.");

        var current = turnContext?.Current;
        var query = current is null
            ? null
            : new SpecialistModelQuery(current.Provider, current.Model, current.LocalInferenceOnly);
        var available = await resolver.GetAvailableAsync(query, ct).ConfigureAwait(false);
        var descriptor = available.FirstOrDefault(d =>
            string.Equals(d.Capability, capability, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null || invoker is null)
            return Fail($"No specialist model is currently available for capability '{capability}'.");

        if (string.Equals(capability, SpecialistCapabilities.Vision, StringComparison.Ordinal))
            return await ExecuteVisionAsync(descriptor, invoker, input, ct).ConfigureAwait(false);

        return await ExecuteFastExtractAsync(descriptor, invoker, input, ct).ConfigureAwait(false);
    }

    private async Task<Output> ExecuteVisionAsync(
        SpecialistModelDescriptor descriptor,
        ISpecialistModelInvoker modelInvoker,
        Input input,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.ImagePath))
            return Fail("ImagePath is required for the 'vision' capability.");

        string absolute;
        try
        {
            absolute = sandbox.Resolve(input.ImagePath, MissionEffect.Inspect);
            await MissionPrimitiveFence.ValidateAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or ArgumentException or PathTooLongException)
        {
            return Fail("ImagePath is outside the allowed workspace sandbox or blocked by mission policy.");
        }

        var ext = Path.GetExtension(absolute);
        if (string.IsNullOrEmpty(ext) || !ImageMediaTypes.TryGetValue(ext, out var mediaType))
            return Fail("Unsupported image extension. Supported extensions: .png, .jpg, .jpeg, .webp, .gif.");

        FileStream opened;
        try
        {
            opened = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Fail("Image file was not found in the workspace.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return Fail("Image file could not be opened for inspection.");
        }

        await using var stream = opened;
        var length = stream.Length;
        if (length <= 0)
            return Fail("Image file is empty.");
        if (length > MaxImageBytes)
            return Fail($"Image file exceeds maximum size of {MaxImageBytes / (1024 * 1024)} MB.");

        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);

        var call = new SpecialistModelCall(
            Capability: SpecialistCapabilities.Vision,
            Prompt: input.Prompt.Trim(),
            ImageBytes: bytes,
            ImageMediaType: mediaType,
            TextInput: string.IsNullOrWhiteSpace(input.TextInput) ? null : input.TextInput,
            MaxTokens: input.MaxTokens);

        var response = await modelInvoker.InvokeAsync(descriptor, call, ct).ConfigureAwait(false);
        return new Output(
            Ok: true,
            Text: response.Text,
            Provider: response.Provider,
            Model: response.Model,
            Capability: descriptor.Capability,
            Label: descriptor.Label);
    }

    private async Task<Output> ExecuteFastExtractAsync(
        SpecialistModelDescriptor descriptor,
        ISpecialistModelInvoker modelInvoker,
        Input input,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(input.ImagePath))
            return Fail("ImagePath cannot be provided with the 'fast_extract' capability.");
        if (string.IsNullOrWhiteSpace(input.TextInput))
            return Fail("TextInput is required for the 'fast_extract' capability.");
        if (input.TextInput.Length > MaxTextInputChars)
            return Fail($"TextInput exceeds maximum length of {MaxTextInputChars} characters.");

        var call = new SpecialistModelCall(
            Capability: SpecialistCapabilities.FastExtract,
            Prompt: input.Prompt.Trim(),
            TextInput: input.TextInput,
            MaxTokens: input.MaxTokens);

        var response = await modelInvoker.InvokeAsync(descriptor, call, ct).ConfigureAwait(false);
        return new Output(
            Ok: true,
            Text: response.Text,
            Provider: response.Provider,
            Model: response.Model,
            Capability: descriptor.Capability,
            Label: descriptor.Label);
    }

    private static string? NormalizeCapability(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, SpecialistCapabilities.Vision, StringComparison.OrdinalIgnoreCase))
            return SpecialistCapabilities.Vision;
        if (string.Equals(trimmed, SpecialistCapabilities.FastExtract, StringComparison.OrdinalIgnoreCase))
            return SpecialistCapabilities.FastExtract;
        return null;
    }

    private static Output Fail(string error) => new(Ok: false, Error: error);
}

/// <summary>
/// Hides <see cref="SpecialistModelTool.ToolId"/> from any turn where no complementary
/// specialist model is available, preserving zero prompt overhead by default.
/// </summary>
public sealed class SpecialistModelToolFilter(ISpecialistModelResolver resolver) : IAgentTurnToolFilter
{
    public async ValueTask<IReadOnlyList<ToolDescriptor>> FilterAsync(
        AgentTurnRequest request,
        AgentProfileSnapshot profile,
        IReadOnlyList<ToolDescriptor> tools,
        CancellationToken ct = default)
    {
        var hasSpecialist = false;
        foreach (var tool in tools)
        {
            if (string.Equals(tool.ToolId, SpecialistModelTool.ToolId, StringComparison.OrdinalIgnoreCase))
            {
                hasSpecialist = true;
                break;
            }
        }
        if (!hasSpecialist) return tools;

        var query = new SpecialistModelQuery(
            ActiveProvider: string.IsNullOrWhiteSpace(request.ProviderOverride) ? profile.Provider : request.ProviderOverride,
            ActiveModel: string.IsNullOrWhiteSpace(request.ModelOverride) ? profile.Model : request.ModelOverride,
            LocalInferenceOnly: request.LocalInferenceRoute is not null);
        var available = await resolver.GetAvailableAsync(query, ct).ConfigureAwait(false);
        if (available.Count > 0) return tools;

        return tools
            .Where(t => !string.Equals(t.ToolId, SpecialistModelTool.ToolId, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}
