using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Spend preferences within the already qualified set. A cheap route never
/// substitutes for missing function evidence, context, privacy or capability.
/// Explicit user weights and model choices retain precedence.
/// </summary>
public static class ModelScoutTaskPurposePolicy
{
    public const string Version = "task-purpose-v1";

    public static LlmTaskPurpose Resolve(ModelScoutRecommendationRequest request)
    {
        if (request.Weights is not null) return LlmTaskPurpose.Unspecified;
        if (request.Demand?.Purpose is > LlmTaskPurpose.Unspecified)
            return request.Demand.Purpose;
        // A function name alone cannot demote consequential evidence analysis.
        if (request.Demand?.Complexity is > LlmTaskComplexity.Routine)
            return LlmTaskPurpose.Unspecified;
        return request.FunctionType == FunctionTypes.Summarization
            ? LlmTaskPurpose.Summarization : LlmTaskPurpose.Unspecified;
    }

    public static int QualityOrder(LlmTaskPurpose purpose, ModelScoutCandidate candidate)
    {
        var quality = candidate.RoutingPrior?.Quality ?? ModelScoutRelativeQualityPrior.Unknown;
        return purpose switch
        {
            // A reviewed family prior describes task fit; unknown models do
            // not acquire an invented tier from their name or price.
            LlmTaskPurpose.Assembly => quality >= ModelScoutRelativeQualityPrior.Standard ? 0 : 1,
            LlmTaskPurpose.Reasoning => quality == ModelScoutRelativeQualityPrior.High ? 0 : 1,
            _ => 0,
        };
    }
}
