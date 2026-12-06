using System.Net;
using BridgePay.Agent.Api;
using BridgePay.Agent.Contracts;
using BridgePay.Agent.PosLink;
using BridgePay.Agent.Terminals;
using Microsoft.Extensions.Options;

namespace BridgePay.Agent.Worker;

public sealed class NightlyTerminalReports(
    IOptions<TerminalOptions> settings,
    ITerminalReportReader reader,
    IPaymentApiClient api,
    TerminalReportOutbox outbox,
    TimeProvider clock,
    ILogger<NightlyTerminalReports> logger) : BackgroundService
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    private const int FailureReportLimit = 1000;

    public static DateTimeOffset NextRun(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, Eastern);
        var scheduled = local.Date.AddMinutes(30);
        if (scheduled < local.DateTime)
        {
            scheduled = scheduled.AddDays(1);
        }

        return TimeZoneInfo.ConvertTimeToUtc(scheduled, Eastern);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextRun = NextRun(clock.GetUtcNow());
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = clock.GetUtcNow();
            if (now >= nextRun)
            {
                try
                {
                    await CollectAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError("Nightly terminal report collection failed: {ErrorType}", ex.GetType().Name);
                }

                nextRun = NextRun(clock.GetUtcNow().AddTicks(1));
            }

            await SendPendingAsync(stoppingToken);
            var remaining = nextRun - clock.GetUtcNow();
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining < RetryInterval ? remaining : RetryInterval, clock, stoppingToken);
            }
        }
    }

    public async Task CollectAsync(CancellationToken cancellationToken)
    {
        foreach (var terminal in settings.Value.Terminals)
        {
            await CollectReportAsync(terminal, "batch_history", reader.ReadBatchHistoryAsync, cancellationToken);
            await CollectReportAsync(terminal, "batch_totals", reader.ReadBatchTotalsAsync, cancellationToken);
            try
            {
                // Retrieving a failure can consume it on the terminal, so stage each record before reading another.
                outbox.CheckWritable();
                for (var count = 0; count < FailureReportLimit; count++)
                {
                    var report = await reader.ReadSettlementFailureAsync(terminal, cancellationToken);
                    if (report is null)
                    {
                        break;
                    }

                    await outbox.SaveAsync(report);
                    if (count == FailureReportLimit - 1)
                    {
                        logger.LogWarning("Settlement failure report limit reached for terminal {TerminalId}", terminal.TerminalId);
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not collect settlement_failure from terminal {TerminalId}: {ErrorType}",
                    terminal.TerminalId, ex.GetType().Name);
            }
        }
    }

    private async Task CollectReportAsync(
        TerminalEndpoint terminal,
        string reportName,
        Func<TerminalEndpoint, CancellationToken, Task<TerminalReport>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            await outbox.SaveAsync(await read(terminal, cancellationToken));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Could not collect {ReportName} from terminal {TerminalId}: {ErrorType}",
                reportName, terminal.TerminalId, ex.GetType().Name);
        }
    }

    public async Task SendPendingAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var path in outbox.PendingFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var report = await outbox.ReadAsync(path, cancellationToken);
                    await api.PostReportAsync(report, cancellationToken);
                    outbox.Complete(path);
                }
                catch (HttpRequestException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("Report upload failed for {ReportFile}, HTTP status {StatusCode}",
                        Path.GetFileName(path), ex.StatusCode);
                    if (ex.StatusCode is null or HttpStatusCode.TooManyRequests ||
                        (int)ex.StatusCode >= 500)
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("Report upload timed out for {ReportFile}", Path.GetFileName(path));
                    return;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("Could not upload pending report {ReportFile}: {ErrorType}",
                        Path.GetFileName(path), ex.GetType().Name);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Could not inspect the terminal report outbox: {ErrorType}", ex.GetType().Name);
        }
    }
}
