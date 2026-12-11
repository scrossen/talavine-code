using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting;

public partial class LlmRouter
{
    private const string ModelRefusalReason = "model_refusal";
    private static string ModelRecoveryMessage(LlmFailureCategory category) =>
        (category == LlmFailureCategory.ContentPolicy ? "This model declined the request. " : "This AI connection couldn’t finish the response. ")
        + "I’m trying another eligible model and keeping completed work.";

    // Only a provider response is inspected. User/source/tool text is never a
    // refusal signal. Quoted examples and structured artifacts remain content.
    private static string? ClassifyModelRefusalRule(string? text, LlmRouterOptions? options)
    {
        if (options?.RecoverModelRefusals == false || string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('>') || trimmed.StartsWith('"') || trimmed.StartsWith('\'')
            || trimmed.StartsWith("```", StringComparison.Ordinal)) return null;
        return ModelRefusalDetector.ClassifyRefusalRule(text);
    }

    private static bool IsModelRefusalText(string? text, LlmRouterOptions? options)
        => ClassifyModelRefusalRule(text, options) is not null;

    private static ChatToolUseResponse NormalizeModelRefusal(ChatToolUseResponse response, LlmRouterOptions? options)
        => response is not null && response.FailureCategory is null && response.StopReason == ChatStopReason.EndTurn
           && response.ToolCalls.Count == 0 && ClassifyModelRefusalRule(response.Text, options) is { } rule
            ? response with { FailureCategory = LlmFailureCategory.ContentPolicy,
                ErrorMessage = $"The model declined this request ({rule}).", StopReason = ChatStopReason.Error }
            : response!;

    private static bool IsRecoverableModelResponse(ChatToolUseResponse response, ChatToolUseRequest request)
        => request.ToolExecutionProtocol == ToolExecutionProtocol.Conventional
           && request.SteeringSession?.Transport is null
           && !request.IsContextCompaction
           && !response.UsedNativeComputer
           && response.ContextBinding is null
           && response.NativeOutput is null
           && response.ToolExecutionProtocol == ToolExecutionProtocol.Conventional
           && !request.Messages.SelectMany(message => message.Parts).Any(part =>
               part is ResponsesCompactionPart or ResponsesOutputPart or ResponsesConfigurationUpdatePart)
           && response.FailureCategory is { } category && IsSurvivalFailoverCategory(category)
           && (category != LlmFailureCategory.ContentPolicy || request.Options?.RecoverModelRefusals != false)
           && response.ToolCalls.Count == 0;

    private async Task<ModelResponseFailureException> RecordModelResponseFailureAsync(
        LlmModelSelection selection, ChatToolUseResponse response)
    {
        var category = response.FailureCategory!.Value;
        var failure = new ModelResponseFailureException(category);
        await RecordSurvivalCooldownAsync(selection, category, response.ErrorMessage ?? failure.Message).ConfigureAwait(false);
        return failure;
    }

}

// Created only after the failed response's real token usage was recorded.
internal sealed class ModelResponseFailureException : InvalidOperationException
{
    public LlmFailureCategory Category { get; }
    public ModelResponseFailureException(LlmFailureCategory category = LlmFailureCategory.ContentPolicy)
        : base($"Model response failed: {category}.") => Category = category;
}
