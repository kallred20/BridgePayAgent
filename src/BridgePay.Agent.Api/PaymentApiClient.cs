using BridgePay.Agent.Contracts;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace BridgePay.Agent.Api;

public sealed class PaymentApiClient : IPaymentApiClient
{
    private readonly HttpClient _httpClient;
    private readonly PaymentApiTokenCache _tokens;

    public PaymentApiClient(HttpClient httpClient, IOptions<PaymentApiOptions> options, PaymentApiTokenCache tokens)
    {
        _httpClient = httpClient;
        _tokens = tokens;

        var baseUrl = options.Value.BaseUrl?.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("PaymentApi:BaseUrl is required.");
        }

        var address = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        if (address.Scheme != Uri.UriSchemeHttps &&
            !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
        {
            throw new InvalidOperationException("PaymentApi:BaseUrl must use HTTPS outside loopback.");
        }

        _httpClient.BaseAddress = address;
    }

    public async Task PostReportAsync(TerminalReport report, CancellationToken cancellationToken)
    {
        using var response = await PostAuthenticatedAsync("reports", report, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task PostPaymentEventAsync(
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
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(paymentId))
        {
            throw new ArgumentException("Payment ID is required.", nameof(paymentId));
        }

        var response = await PostPaymentEventAsync(
            paymentId,
            new PaymentEventWithLast4Request(
                status,
                eventType,
                occurredAt,
                errorCode,
                errorMessage,
                ecrReferenceNumber,
                hostReferenceNumber,
                terminalReferenceNumber,
                last4,
                giftBalance),
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity && !string.IsNullOrWhiteSpace(last4))
        {
            response.Dispose();
            response = await PostPaymentEventAsync(
                paymentId,
                new PaymentEventRequest(
                    status,
                    eventType,
                    occurredAt,
                    errorCode,
                    errorMessage,
                    ecrReferenceNumber,
                    hostReferenceNumber,
                    terminalReferenceNumber,
                    giftBalance),
                cancellationToken);
        }

        using (response)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    private Task<HttpResponseMessage> PostPaymentEventAsync(
        string paymentId, object payload, CancellationToken cancellationToken) =>
        PostAuthenticatedAsync($"payments/{Uri.EscapeDataString(paymentId)}/events", payload, cancellationToken);

    private async Task<HttpResponseMessage> PostAuthenticatedAsync(
        string path, object payload, CancellationToken cancellationToken)
    {
        var token = await _tokens.GetAsync(_httpClient, null, cancellationToken);
        var response = await SendAuthenticatedAsync(path, payload, token, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        token = await _tokens.GetAsync(_httpClient, token, cancellationToken);
        return await SendAuthenticatedAsync(path, payload, token, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(
        string path,
        object payload,
        PaymentApiTokenCache.Token token,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        request.Content = JsonContent.Create(payload);
        return await _httpClient.SendAsync(request, cancellationToken);
    }

    private sealed record PaymentEventRequest(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("event_type")] string EventType,
        [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt,
        [property: JsonPropertyName("error_code")] string? ErrorCode,
        [property: JsonPropertyName("error_message")] string? ErrorMessage,
        [property: JsonPropertyName("ecr_reference_number")] string? EcrReferenceNumber,
        [property: JsonPropertyName("host_reference_number")] string? HostReferenceNumber,
        [property: JsonPropertyName("terminal_reference_number")] string? TerminalReferenceNumber,
        [property: JsonPropertyName("balance_cents")] long? GiftBalance);

    private sealed record PaymentEventWithLast4Request(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("event_type")] string EventType,
        [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt,
        [property: JsonPropertyName("error_code")] string? ErrorCode,
        [property: JsonPropertyName("error_message")] string? ErrorMessage,
        [property: JsonPropertyName("ecr_reference_number")] string? EcrReferenceNumber,
        [property: JsonPropertyName("host_reference_number")] string? HostReferenceNumber,
        [property: JsonPropertyName("terminal_reference_number")] string? TerminalReferenceNumber,
        [property: JsonPropertyName("last4")] string? Last4,
        [property: JsonPropertyName("balance_cents")] long? GiftBalance);
}
