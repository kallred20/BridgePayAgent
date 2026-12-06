using System.Net;
using System.Text;
using System.Text.Json;
using BridgePay.Agent.Api;
using BridgePay.Agent.Contracts;
using BridgePay.Agent.PosLink;
using BridgePay.Agent.Terminals;
using BridgePay.Agent.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace BridgePay.Agent.Reporting.Tests;

public sealed class NightlyReportsTests
{
    [Theory]
    [InlineData("2026-01-05T05:29:59Z", "2026-01-05T05:30:00Z")]
    [InlineData("2026-07-05T04:29:59Z", "2026-07-05T04:30:00Z")]
    [InlineData("2026-03-08T05:30:01Z", "2026-03-09T04:30:00Z")]
    [InlineData("2026-11-01T04:30:01Z", "2026-11-02T05:30:00Z")]
    public void RunsAtHalfPastMidnightEastern(string currentTime, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), NightlyTerminalReports.NextRun(DateTimeOffset.Parse(currentTime)));

    [Fact]
    public async Task CollectsAcrossTerminalsAndRetriesSavedReportsAfterRestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var settings = Options.Create(new TerminalOptions
            {
                Terminals = [
                    new() { TerminalId = "terminal-1", IpAddress = "127.0.0.1", Port = 10009 },
                    new() { TerminalId = "terminal-2", IpAddress = "127.0.0.2", Port = 10009 }
                ]
            });
            var outbox = new TerminalReportOutbox(directory);
            var reader = new ReportReader(outbox);
            var api = new ReportApi { Fail = true };
            using var collector = new NightlyTerminalReports(settings, reader, api, outbox,
                OvernightClock(), NullLogger<NightlyTerminalReports>.Instance);

            await collector.CollectAsync(default);
            Assert.Equal(7, outbox.PendingFiles().Count());
            var staged = outbox.PendingFiles()
                .Select(path => Guid.ParseExact(Path.GetFileNameWithoutExtension(path), "N"))
                .ToHashSet();
            await collector.SendPendingAsync(default);
            Assert.Equal(7, outbox.PendingFiles().Count());
            Assert.Contains(Assert.Single(api.Attempts), staged);

            api.Fail = false;
            api.Attempts.Clear();
            using var restarted = new NightlyTerminalReports(settings, reader, api, new TerminalReportOutbox(directory),
                OvernightClock(), NullLogger<NightlyTerminalReports>.Instance);
            await restarted.SendPendingAsync(default);
            Assert.True(staged.SetEquals(api.Attempts));
            Assert.Empty(outbox.PendingFiles());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("2026-01-05T05:29:59Z", false)]
    [InlineData("2026-01-05T05:30:00Z", true)]
    [InlineData("2026-01-05T10:00:00Z", false)]
    [InlineData("2026-07-05T08:59:00Z", true)]
    [InlineData("2026-07-05T09:00:00Z", false)]
    [InlineData("2026-07-05T16:00:00Z", false)]
    public async Task UploadsOnlyDuringTheEasternWindow(string utcTime, bool shouldUpload)
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var outbox = new TerminalReportOutbox(directory);
            await outbox.SaveAsync(MakeReport("terminal-1", "batch_history"));
            var api = new ReportApi();
            using var collector = new NightlyTerminalReports(Options.Create(new TerminalOptions()),
                new ReportReader(outbox), api, outbox, new FixedClock(DateTimeOffset.Parse(utcTime)),
                NullLogger<NightlyTerminalReports>.Instance);

            await collector.SendPendingAsync(default);

            Assert.Equal(shouldUpload ? 1 : 0, api.Attempts.Count);
            Assert.Equal(shouldUpload ? 0 : 1, outbox.PendingFiles().Count());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static TimeProvider OvernightClock() => new FixedClock(DateTimeOffset.Parse("2026-01-05T06:00:00Z"));

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task PostsBearerTokenAndRetriesTheSameReportOnUnauthorized()
    {
        using var handler = new ReportHttpHandler();
        using var http = new HttpClient(handler);
        var settings = Options.Create(new PaymentApiOptions
        {
            BaseUrl = "https://gateway.example/",
            EcrUsername = "worker",
            EcrPassword = "test-password"
        });
        using var cache = new PaymentApiTokenCache(settings, TimeProvider.System);
        var client = new PaymentApiClient(http, settings, cache);
        var report = MakeReport("terminal-1", "batch_history");

        await client.PostReportAsync(report, default);

        Assert.Equal(new[] { "Bearer token-1", "Bearer token-2" }, handler.Headers);
        Assert.Equal(new[] { report.ReportId, report.ReportId }, handler.ReportIds);
    }

    private static TerminalReport MakeReport(string terminalId, string name) =>
        new(Guid.NewGuid(), terminalId, name, JsonSerializer.SerializeToElement(new { }));

    private sealed class ReportReader(TerminalReportOutbox outbox) : ITerminalReportReader
    {
        private readonly Dictionary<string, int> _failureCalls = new();

        public Task<TerminalReport> ReadBatchHistoryAsync(TerminalEndpoint terminal, CancellationToken token) =>
            terminal.TerminalId == "terminal-1"
                ? Task.FromException<TerminalReport>(new InvalidOperationException())
                : Task.FromResult(MakeReport(terminal.TerminalId, "batch_history"));

        public Task<TerminalReport> ReadBatchTotalsAsync(TerminalEndpoint terminal, CancellationToken token) =>
            Task.FromResult(MakeReport(terminal.TerminalId, "batch_totals"));

        public Task<TerminalReport?> ReadSettlementFailureAsync(TerminalEndpoint terminal, CancellationToken token)
        {
            var seen = _failureCalls.GetValueOrDefault(terminal.TerminalId);
            _failureCalls[terminal.TerminalId] = seen + 1;
            if (seen > 0)
            {
                var saved = outbox.PendingFiles()
                    .Select(path => JsonSerializer.Deserialize<TerminalReport>(File.ReadAllText(path)))
                    .Count(report => report?.ReportName == "settlement_failure" && report.TerminalId == terminal.TerminalId);
                if (saved != seen)
                {
                    throw new InvalidOperationException("Previous failure was not staged.");
                }
            }

            return Task.FromResult(seen < 2 ? MakeReport(terminal.TerminalId, "settlement_failure") : null);
        }
    }

    private sealed class ReportApi : IPaymentApiClient
    {
        public bool Fail { get; set; }
        public List<Guid> Attempts { get; } = [];

        public Task PostReportAsync(TerminalReport report, CancellationToken cancellationToken)
        {
            Attempts.Add(report.ReportId);
            return Fail ? Task.FromException(new HttpRequestException("offline")) : Task.CompletedTask;
        }

        public Task PostPaymentEventAsync(string paymentId, string status, string eventType,
            DateTimeOffset occurredAt, string? errorCode, string? errorMessage,
            string? ecrReferenceNumber, string? hostReferenceNumber, string? terminalReferenceNumber,
            string? last4, long? giftBalance, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ReportHttpHandler : HttpMessageHandler
    {
        private int _tokensIssued;
        public List<string?> Headers { get; } = [];
        public List<Guid> ReportIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/auth/token")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"access_token":"token-{{++_tokensIssued}}","token_type":"Bearer","expires_in":900}""",
                        Encoding.UTF8, "application/json")
                };
            }

            Assert.Equal("/reports", request.RequestUri.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            Headers.Add(request.Headers.Authorization?.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            ReportIds.Add(body.RootElement.GetProperty("report_id").GetGuid());
            return new HttpResponseMessage(ReportIds.Count == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        }
    }
}
