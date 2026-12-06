using System.Text.Json;
using System.Text.Json.Serialization;

namespace BridgePay.Agent.Contracts;

public sealed record TerminalReport(
    [property: JsonPropertyName("report_id")] Guid ReportId,
    [property: JsonPropertyName("terminal_id")] string TerminalId,
    [property: JsonPropertyName("report_name")] string ReportName,
    [property: JsonPropertyName("payload")] JsonElement Payload);
