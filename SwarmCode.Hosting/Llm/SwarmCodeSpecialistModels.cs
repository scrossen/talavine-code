using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools;

namespace SwarmCode.Hosting.Llm;

/// <summary>
/// Resolves complementary specialist models (<c>vision</c> and local <c>fast_extract</c>)
/// purely from the cached configured coding lanes and capability metadata, excluding the
/// active turn's own model, reduced-refusal lanes, and non-local lanes when restricted to
/// local inference, without performing network probes.
/// </summary>
public sealed class SwarmCodeSpecialistModelResolver(
    ICodingLaneSource laneSource,
    ILlmCapabilitiesService capabilities) : ISpecialistModelResolver
{
    public ValueTask<IReadOnlyList<SpecialistModelDescriptor>> GetAvailableAsync(
        SpecialistModelQuery? query,
        CancellationToken ct = default)
    {
        var lanes = laneSource.GetLanes().Lanes;
        if (lanes.Count == 0)
            return ValueTask.FromResult<IReadOnlyList<SpecialistModelDescriptor>>([]);

        var activeProvider = query?.ActiveProvider;
        var activeModel = query?.ActiveModel;
        var hasActiveRoute = !string.IsNullOrWhiteSpace(activeProvider) && !string.IsNullOrWhiteSpace(activeModel);
        var localOnly = query?.LocalInferenceOnly == true;

        SpecialistModelDescriptor? vision = null;
        SpecialistModelDescriptor? fastExtract = null;

        foreach (var lane in lanes)
        {
            if (lane.IsNative || lane.ReducedRefusal) continue;
            if (string.IsNullOrWhiteSpace(lane.Provider) || string.IsNullOrWhiteSpace(lane.Model)) continue;
            if (hasActiveRoute
                && string.Equals(lane.Provider, activeProvider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(lane.Model, activeModel, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isLocal = lane.LocalInferenceRoute?.Matches(lane.Provider, lane.Model) == true
                || lane.ModelLocation == CodingModelLocation.ThisDevice
                || lane.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase);

            if (localOnly && !isLocal) continue;

            if (vision is null && capabilities.SupportsVision(lane.Provider, lane.Model))
            {
                vision = new SpecialistModelDescriptor(
                    Capability: SpecialistCapabilities.Vision,
                    Provider: lane.Provider,
                    Model: lane.Model,
                    Label: $"{lane.Name} ({lane.Provider}/{lane.Model})",
                    IsLocal: isLocal,
                    LocalInferenceRoute: lane.LocalInferenceRoute);
            }

            if (fastExtract is null && isLocal)
            {
                fastExtract = new SpecialistModelDescriptor(
                    Capability: SpecialistCapabilities.FastExtract,
                    Provider: lane.Provider,
                    Model: lane.Model,
                    Label: $"{lane.Name} ({lane.Provider}/{lane.Model})",
                    IsLocal: true,
                    LocalInferenceRoute: lane.LocalInferenceRoute);
            }

            if (vision is not null && fastExtract is not null) break;
        }

        if (vision is null && fastExtract is null)
            return ValueTask.FromResult<IReadOnlyList<SpecialistModelDescriptor>>([]);

        var result = new List<SpecialistModelDescriptor>(2);
        if (vision is not null) result.Add(vision);
        if (fastExtract is not null) result.Add(fastExtract);
        return ValueTask.FromResult<IReadOnlyList<SpecialistModelDescriptor>>(result);
    }
}

/// <summary>
/// Single-shot, toolless specialist model invocation routed through <see cref="ILlmRouter"/>.
/// Inherits any active <see cref="SwarmCore.Abstractions.Budgets.TaskModelBudgetScope"/> so
/// specialist calls remain metered under the task's budget.
/// </summary>
public sealed class RouterSpecialistModelInvoker(IServiceScopeFactory scopes) : ISpecialistModelInvoker
{
    public async Task<SpecialistModelResponse> InvokeAsync(
        SpecialistModelDescriptor descriptor,
        SpecialistModelCall call,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(call);

        using var scope = scopes.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<ILlmRouter>();

        var body = new StringBuilder();
        body.Append(call.Prompt);
        if (!string.IsNullOrWhiteSpace(call.TextInput))
        {
            body.AppendLine();
            body.AppendLine();
            body.AppendLine("--- Input Text ---");
            body.Append(call.TextInput);
        }

        var parts = new List<ChatContentPart>(2) { new TextPart(body.ToString()) };
        if (call.ImageBytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(call.ImageMediaType))
        {
            parts.Add(new ImagePart(Convert.ToBase64String(call.ImageBytes), call.ImageMediaType));
        }

        var response = await router.ChatWithToolsAsync(
            FunctionTypes.CodingAssistant,
            new ChatToolUseRequest
            {
                Options = new LlmRouterOptions
                {
                    SourceType = "specialist-model-tool",
                    OverrideProvider = descriptor.Provider,
                    OverrideModel = descriptor.Model,
                    OverrideProvenance = LlmOverrideProvenance.Policy,
                    LocalInferenceRoute = descriptor.LocalInferenceRoute,
                    MaxTokens = Math.Clamp(call.MaxTokens ?? 1024, 64, 4096),
                    Temperature = 0.1f,
                    RequestCancellationToken = ct,
                    Interactivity = LlmInteractivity.UserWaiting,
                },
                Messages = [new ChatMessage(ChatRole.User, parts)],
                Tools = [],
                DisableToolCalls = true,
            },
            ct).ConfigureAwait(false);

        return new SpecialistModelResponse(
            Text: response.Text ?? string.Empty,
            Provider: descriptor.Provider,
            Model: descriptor.Model,
            InputTokens: response.Usage?.InputTokens,
            OutputTokens: response.Usage?.OutputTokens);
    }
}
