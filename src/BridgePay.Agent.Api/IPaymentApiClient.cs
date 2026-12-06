using BridgePay.Agent.Contracts;

namespace BridgePay.Agent.Api;

public interface IPaymentApiClient
{
    Task PostReportAsync(TerminalReport report, CancellationToken cancellationToken);

    Task PostPaymentEventAsync(
        string paymentId,
        string status,
        string eventType,
        DateTimeOffset occurredAt,
        string? errorCode,
        string? errorMessage,
        string? ecrReferenceNumber,
        string? hostReferenceNumber,
        string? terminalReferenceNumber,
        string? last4,
        long? giftBalance,
        CancellationToken cancellationToken);
}
 
