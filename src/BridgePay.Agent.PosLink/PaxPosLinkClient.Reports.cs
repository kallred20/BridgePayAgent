using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using BridgePay.Agent.Contracts;
using BridgePay.Agent.Terminals;
using POSLinkAdmin;
using POSLinkCore.CommunicationSetting;
using POSLinkSemiIntegration;

namespace BridgePay.Agent.PosLink;

public sealed partial class PaxPosLinkClient
{
    private static readonly JsonSerializerOptions ReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public Task<TerminalReport> ReadBatchHistoryAsync(TerminalEndpoint endpoint, CancellationToken cancellationToken) =>
        WithTerminalLockAsync(endpoint, () =>
        {
            var result = GetReportTerminal(endpoint).Report.GetBatchHistoryList(out var response);
            CheckReport("batch_history", result, response?.ResponseCode);
            var batches = response!.BatchHistoryList?.Select(batch => new
            {
                batch.BatchNumber,
                batch.SettlementDate
            }).ToArray();
            return MakeReport(endpoint, "batch_history", new { Batches = batches ?? [] });
        }, cancellationToken);

    public Task<TerminalReport> ReadBatchTotalsAsync(TerminalEndpoint endpoint, CancellationToken cancellationToken) =>
        WithTerminalLockAsync(endpoint, () =>
        {
            var result = GetReportTerminal(endpoint).Report.HistoryReport(out var response);
            CheckReport("batch_totals", result, response?.ResponseCode);
            var count = response!.EdcTotalCount;
            var amount = response.EdcTotalAmount;
            return MakeReport(endpoint, "batch_totals", new
            {
                response.BatchNumber,
                Timestamp = response.TimeStamp,
                CreditCount = ParseAmountCents(count?.CreditCount),
                DebitCount = ParseAmountCents(count?.DebitCount),
                EbtCount = ParseAmountCents(count?.EbtCount),
                GiftCount = ParseAmountCents(count?.GiftCount),
                LoyaltyCount = ParseAmountCents(count?.LoyaltyCount),
                CashCount = ParseAmountCents(count?.CashCount),
                CreditAmount = ParseAmountCents(amount?.CreditAmount),
                DebitAmount = ParseAmountCents(amount?.DebitAmount),
                EbtAmount = ParseAmountCents(amount?.EbtAmount),
                GiftAmount = ParseAmountCents(amount?.GiftAmount),
                LoyaltyAmount = ParseAmountCents(amount?.LoyaltyAmount),
                CashAmount = ParseAmountCents(amount?.CashAmount)
            });
        }, cancellationToken);

    public Task<TerminalReport?> ReadSettlementFailureAsync(TerminalEndpoint endpoint, CancellationToken cancellationToken) =>
        WithTerminalLockAsync<TerminalReport?>(endpoint, () =>
        {
            var result = GetReportTerminal(endpoint).Report.LocalFailedReport(out var response);
            // An empty failed-report database is a normal end to the one-record-at-a-time query.
            var message = response?.ResponseMessage?.Trim().TrimEnd('.');
            if (result.GetErrorCode() == ExecutionResult.Code.Ok &&
                (string.Equals(message, "No transaction in database", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(message, "No transaction can select", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            CheckReport("settlement_failure", result, response?.ResponseCode);
            var trace = response!.TraceInformation;
            var host = response.HostInformation;
            var reportTime = trace?.TimeStamp;
            return MakeReport(endpoint, "settlement_failure", new
            {
                BatchNumber = OptionalText(host?.BatchNumber),
                EcrReferenceNumber = OptionalText(trace?.EcrReferenceNumber),
                HostReferenceNumber = OptionalText(host?.HostReferenceNumber),
                TerminalReferenceNumber = OptionalText(trace?.ReferenceNumber),
                HostResponseCode = OptionalText(host?.HostResponseCode),
                Timestamp = DateTime.TryParseExact(reportTime, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _) ? reportTime : null,
                Amount = ParseAmountCents(response.AmountInformation?.ApprovedAmount)
            });
        }, cancellationToken);

    private static Terminal GetReportTerminal(TerminalEndpoint endpoint) =>
        POSLinkSemi.GetPOSLinkSemi().GetTerminal(new TcpSetting
        {
            Ip = endpoint.IpAddress,
            Port = endpoint.Port,
            Timeout = TimeoutMs
        });

    private static void CheckReport(string reportName, ExecutionResult result, string? responseCode)
    {
        if (result.GetErrorCode() != ExecutionResult.Code.Ok || responseCode is not ("000000" or "0"))
        {
            throw new InvalidOperationException($"PAX did not return a successful {reportName} response.");
        }
    }

    private static string? OptionalText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static TerminalReport MakeReport<T>(TerminalEndpoint endpoint, string name, T payload) =>
        new(Guid.NewGuid(), endpoint.TerminalId, name, JsonSerializer.SerializeToElement(payload, ReportJson));
}
