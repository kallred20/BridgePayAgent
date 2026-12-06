using BridgePay.Agent.Contracts;
using BridgePay.Agent.Terminals;

namespace BridgePay.Agent.PosLink;

public interface ITerminalReportReader
{
    Task<TerminalReport> ReadBatchHistoryAsync(TerminalEndpoint terminal, CancellationToken cancellationToken);
    Task<TerminalReport> ReadBatchTotalsAsync(TerminalEndpoint terminal, CancellationToken cancellationToken);
    Task<TerminalReport?> ReadSettlementFailureAsync(TerminalEndpoint terminal, CancellationToken cancellationToken);
}
