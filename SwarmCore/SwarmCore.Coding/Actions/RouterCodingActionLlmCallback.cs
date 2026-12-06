using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Coding.Actions;

/// <summary>
/// Host-neutral <see cref="ICodingActionLlmCallback"/> over <see cref="ILlmRouter"/> so any SwarmCore
/// host (Talavine Assistant, Workers, Goals, Code) supports <c>ctx.AskAiAsync(...)</c> inside Actions.
/// </summary>
public sealed class RouterCodingActionLlmCallback(IServiceScopeFactory scopeFactory) : ICodingActionLlmCallback
{
    public async Task<string> CompleteAsync(CodingActionLlmRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var scope = scopeFactory.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<ILlmRouter>();

        var fullPrompt = string.IsNullOrWhiteSpace(request.Input)
            ? request.Prompt
            : request.Prompt.TrimEnd() + "\n\n---\n" + request.Input;

        var hasOverride = !string.IsNullOrWhiteSpace(request.ActionOverride?.Provider)
                          || !string.IsNullOrWhiteSpace(request.ActionOverride?.Model);
        var provider = !string.IsNullOrWhiteSpace(request.ActionOverride?.Provider)
            ? request.ActionOverride.Provider.Trim()
            : null;
        var model = !string.IsNullOrWhiteSpace(request.ActionOverride?.Model)
            ? request.ActionOverride.Model.Trim()
            : (!string.IsNullOrWhiteSpace(request.SessionModel) ? request.SessionModel.Trim() : null);

        var options = new LlmRouterOptions
        {
            SourceType = "coding-action-micro-llm",
            OverrideProvider = provider,
            OverrideModel = model,
            OverrideProvenance = hasOverride ? LlmOverrideProvenance.User : LlmOverrideProvenance.Unspecified,
            MaxTokens = Math.Clamp(request.MaxTokens, 32, 8192),
            Temperature = 0.2f,
            RequestCancellationToken = ct,
            Interactivity = LlmInteractivity.UserWaiting,
        };

        var chatRequest = new ChatToolUseRequest
        {
            Options = options,
            Messages = [ChatMessage.Text(ChatRole.User, fullPrompt)],
            Tools = [],
            DisableToolCalls = true,
        };

        try
        {
            var response = await router.ChatWithToolsAsync(FunctionTypes.AgentChat, chatRequest, ct).ConfigureAwait(false);
            return response.Text ?? "";
        }
        catch (Exception) when (!hasOverride && (!string.IsNullOrWhiteSpace(provider) || !string.IsNullOrWhiteSpace(model)))
        {
            var fallback = await router.ChatWithToolsAsync(
                FunctionTypes.AgentChat,
                new ChatToolUseRequest
                {
                    Options = new LlmRouterOptions
                    {
                        SourceType = "coding-action-micro-llm",
                        MaxTokens = Math.Clamp(request.MaxTokens, 32, 8192),
                        Temperature = 0.2f,
                        RequestCancellationToken = ct,
                        Interactivity = LlmInteractivity.UserWaiting,
                    },
                    Messages = [ChatMessage.Text(ChatRole.User, fullPrompt)],
                    Tools = [],
                    DisableToolCalls = true,
                },
                ct).ConfigureAwait(false);
            return fallback.Text ?? "";
        }
    }
}
