namespace Banking.Application.Feature2_ExternalTransfers;

public sealed record RailSubmissionResult(
    bool TimedOut,
    bool Accepted,
    bool ImmediatelySettled,
    string? RejectionReason);

public sealed record RailStatusInquiryResult(
    string Status, // "PENDING", "SETTLED", "REJECTED"
    string? FailureReason);

public interface IRailGatewayClient
{
    Task<RailSubmissionResult> SubmitPaymentAsync(
        string railName,
        string endToEndId,
        string beneficiaryIban,
        long amountMinorUnits,
        string currency,
        CancellationToken ct = default);

    Task<RailStatusInquiryResult> QueryStatusAsync(
        string railName,
        string endToEndId,
        CancellationToken ct = default);
}
