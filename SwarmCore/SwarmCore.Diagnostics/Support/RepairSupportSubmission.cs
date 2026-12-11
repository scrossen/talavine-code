using System.Text.Json.Serialization;

namespace SwarmCore.Diagnostics.Support;

[JsonConverter(typeof(JsonStringEnumConverter<SupportSubmissionState>))]
public enum SupportSubmissionState { Prepared, Submitting, Submitted, DeliveryUnknown, Blocked }

public sealed record RepairSupportReport(
    string IncidentKey, string Title, string Diagnosis, string Reproduction, string RepairEvidence);

public sealed record SupportSubmissionReceipt(
    string IncidentKey, SupportSubmissionState State, string Destination, string Summary, string? ExternalId = null);

/// <summary>Host persistence must atomically reserve each incident before any transmission.</summary>
public interface IRepairSupportReceiptStore
{
    Task<SupportSubmissionReceipt?> ReadAsync(string incidentKey, CancellationToken ct);
    Task<bool> TryReserveAsync(SupportSubmissionReceipt receipt, CancellationToken ct);
    Task SaveAsync(SupportSubmissionReceipt receipt, CancellationToken ct);

    /// <summary>
    /// Removes the reservation after the destination definitely refused the report before
    /// accepting anything, so the same incident can be submitted again.
    /// </summary>
    Task ReleaseAsync(string incidentKey, CancellationToken ct);
}

public interface IRepairSupportTransport
{
    Task<SupportSubmissionReceipt?> ValidateAsync(RepairSupportReport report, CancellationToken ct)
        => Task.FromResult<SupportSubmissionReceipt?>(null);

    /// <summary>
    /// Returns <see cref="SupportSubmissionState.Blocked"/> only when the destination definitely
    /// refused the report before accepting it (for example a 4xx form response); ambiguous
    /// outcomes are <see cref="SupportSubmissionState.DeliveryUnknown"/>.
    /// </summary>
    Task<SupportSubmissionReceipt> SubmitAsync(RepairSupportReport report, CancellationToken ct);
}

/// <summary>
/// At most one transport attempt per incident. A crash or uncertain acceptance requires
/// reconciliation with support, never an automatic retry through another channel.
/// Transport acceptance is not proof that the software defect has been repaired.
/// </summary>
public sealed class RepairSupportSubmission(IRepairSupportReceiptStore store, IRepairSupportTransport transport)
{
    public async Task<SupportSubmissionReceipt> SubmitAsync(
        RepairSupportReport report, bool automaticSendAllowed, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(report.IncidentKey);
        if (!automaticSendAllowed)
            return new(report.IncidentKey, SupportSubmissionState.Blocked, "",
                "Automatic support reports are off. Nothing was sent; the prepared report remains available locally.");

        var existing = await store.ReadAsync(report.IncidentKey, ct).ConfigureAwait(false);
        if (existing is not null) return Existing(existing);

        // Known configuration failures have made no transport attempt. Leave the
        // identity available so the same incident can be submitted after setup.
        var preflight = await transport.ValidateAsync(report, ct).ConfigureAwait(false);
        if (preflight is not null) return preflight;

        ct.ThrowIfCancellationRequested();
        var reservation = new SupportSubmissionReceipt(report.IncidentKey, SupportSubmissionState.Submitting, "",
            "Submission reserved. If interrupted, reconcile with support before retrying.");
        if (!await store.TryReserveAsync(reservation, ct).ConfigureAwait(false))
            return Existing(await store.ReadAsync(report.IncidentKey, ct).ConfigureAwait(false) ?? reservation);

        SupportSubmissionReceipt receipt;
        try
        {
            receipt = await transport.SubmitAsync(report, ct).ConfigureAwait(false);
            if (receipt.IncidentKey != report.IncidentKey)
                throw new InvalidOperationException("Transport returned a different incident identity.");
        }
        catch (Exception)
        {
            // Includes cancellation: the remote side might have accepted the submission.
            // Never expose raw transport exceptions (credentials or private endpoints).
            receipt = new(report.IncidentKey, SupportSubmissionState.DeliveryUnknown, "",
                "Delivery could not be confirmed. Check support for this incident before sending again.");
        }

        if (receipt.State == SupportSubmissionState.Blocked)
        {
            // A definite refusal accepted nothing; keep the incident sendable once fixed.
            await store.ReleaseAsync(report.IncidentKey, CancellationToken.None).ConfigureAwait(false);
            return receipt;
        }

        // Persist even when caller cancellation interrupted transport. A failed save leaves
        // the original reservation in place, preventing duplicates after process restart.
        await store.SaveAsync(receipt, CancellationToken.None).ConfigureAwait(false);
        return receipt;
    }

    private static SupportSubmissionReceipt Existing(SupportSubmissionReceipt receipt) =>
        receipt.State == SupportSubmissionState.Submitting
            ? receipt with { State = SupportSubmissionState.DeliveryUnknown,
                Summary = "An earlier submission is in progress or was interrupted. No duplicate was sent; reconcile with support." }
            : receipt;
}
