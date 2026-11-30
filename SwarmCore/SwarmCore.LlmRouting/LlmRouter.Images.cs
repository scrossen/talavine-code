using System.Diagnostics;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting;

public partial class LlmRouter
{
    public async Task<LlmImageGenerationResult> GenerateImageAsync(
        LlmImageGenerationRequest request, LlmRouterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        HoldUnverifiedInferenceTransport(options);
        request.Validate();
        // Image output is a distinct paid capability. A text route or automatic fallback
        // must never silently acquire it. Hosts supply the existing scoped owner's pin.
        if (options?.OverrideProvenance is not (LlmOverrideProvenance.User or LlmOverrideProvenance.Profile)
            || string.IsNullOrWhiteSpace(options.OverrideProvider) || string.IsNullOrWhiteSpace(options.OverrideModel))
            throw new InvalidOperationException("Image generation requires an exact user or profile route.");
        var exact = CloneRouterOptions(options);
        exact.DisableFallback = true;
        var completionPersisted = false;
        var hostObserver = exact.UsageCompletionObserver;
        // Unlike disposable text telemetry, a paid artifact needs an awaited receipt
        // before publication. TrackUsage deliberately logs ordinary telemetry failures;
        // this wrapper checks that boundary without changing the text call contract.
        exact.UsageCompletionObserver = async completion =>
        {
            if (!completion.WasDurablyRecorded) throw new InvalidOperationException("Image usage could not be durably recorded.");
            if (hostObserver is not null) await hostObserver(completion).ConfigureAwait(false);
            completionPersisted = true;
        };
        exact.RequestCancellationToken.ThrowIfCancellationRequested();
        await using var physicalInvocation = new PhysicalInvocation();
        var selection = await SelectOptimalModelInternalAsync(FunctionTypes.ImageGeneration, request.Prompt, exact).ConfigureAwait(false);
        if (!string.Equals(selection.Provider, exact.OverrideProvider, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(selection.Model, exact.OverrideModel, StringComparison.Ordinal))
            throw new InvalidOperationException("Image routing did not retain the exact admitted route.");
        if (_providerRegistry.GetProvider(selection.Provider) is not ILlmImageGenerationProvider provider)
            throw new NotSupportedException("The selected provider has no image generation contract.");
        var settings = BuildExecutionSettings(exact, selection);
        await AdoptImagePreReservationAsync(request, selection).ConfigureAwait(false);
        await NotifyProviderExecutionStartingAsync(exact, consumeProviderInvocation: false).ConfigureAwait(false);
        await AppendExecutionStartedAuditAsync(FunctionTypes.ImageGeneration, selection, exact,
            fallbackUsed: false, physicalSettings: settings).ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        var terminalWritten = false;
        try
        {
            // The pre-audit notification above can reject a host deadline before
            // creating a start receipt. The audit then creates any ordinary
            // physical reservation; mark it dispatched at this final boundary.
            // The start callback is once-only, and adopted leases stay host-owned.
            await NotifyProviderExecutionStartingAsync(exact).ConfigureAwait(false);
            var response = await provider.GenerateImageAsync(request, selection.Model, settings).ConfigureAwait(false);
            var valid = response.Usage.WasSuccessful && response.Image is not null;
            // The usage record contains bounded metadata only, never the image/base64.
            response.Usage.Content = valid ? "Native raster image generated." : "Image generation did not return a valid native raster.";
            terminalWritten = true; // A persistence/observer failure must not append a second receipt.
            await TrackUsageAsync(FunctionTypes.ImageGeneration, selection, request.Prompt, response.Usage,
                watch.ElapsedMilliseconds, exact, successfulOverride: valid).ConfigureAwait(false);
            if (!completionPersisted)
                throw new InvalidOperationException("Image execution finished without an accepted durable usage receipt; reconciliation is required before publication.");
            if (!valid) throw new LlmResponseContractException(FunctionTypes.ImageGeneration, selection.Provider, selection.Model);
            return new(selection.Provider, selection.Model, response.Image!, response.Usage.ProviderReportedCostUsd,
                response.Usage.InputTokens, response.Usage.OutputTokens, response.Usage.UsageMeasurementComplete);
        }
        catch (OperationCanceledException) when (exact.RequestCancellationToken.IsCancellationRequested)
        {
            if (!terminalWritten) await TrackCancellationAsync(FunctionTypes.ImageGeneration, selection, watch.ElapsedMilliseconds, exact).ConfigureAwait(false);
            throw;
        }
        catch (Exception error)
        {
            if (!terminalWritten) await TrackErrorAsync(FunctionTypes.ImageGeneration, selection, request.Prompt,
                watch.ElapsedMilliseconds, exact, error.GetType().Name).ConfigureAwait(false);
            // Inference may have completed even when transport/output validation failed.
            // No repair, fallback, or automatic replay is safe at this boundary.
            throw;
        }
    }
}
