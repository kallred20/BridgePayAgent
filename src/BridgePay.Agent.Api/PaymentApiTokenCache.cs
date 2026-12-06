using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace BridgePay.Agent.Api;

public sealed class PaymentApiTokenCache(IOptions<PaymentApiOptions> options, TimeProvider clock) : IDisposable
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _refreshLock = new(1);
    private Token? _current;

    internal async Task<Token> GetAsync(HttpClient client, Token? rejected, CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            if (_current is { } token &&
                !ReferenceEquals(token, rejected) &&
                clock.GetUtcNow() < token.RefreshAt)
            {
                return token;
            }

            _current = null;
            var credentials = options.Value;
            if (string.IsNullOrWhiteSpace(credentials.EcrUsername) ||
                string.IsNullOrEmpty(credentials.EcrPassword))
            {
                throw new InvalidOperationException("PaymentApi:EcrUsername and PaymentApi:EcrPassword are required.");
            }

            var requestedAt = clock.GetUtcNow();
            using var response = await client.PostAsJsonAsync("auth/token", new
            {
                username = credentials.EcrUsername,
                password = credentials.EcrPassword
            }, cancellationToken);
            response.EnsureSuccessStatusCode();

            TokenResponse? result;
            try
            {
                result = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken);
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Payment API returned an invalid token response.");
            }

            if (result is null || string.IsNullOrWhiteSpace(result.AccessToken) ||
                !string.Equals(result.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase) ||
                result.ExpiresIn <= 0)
            {
                throw new InvalidOperationException("Payment API returned an invalid token response.");
            }

            var lifetime = TimeSpan.FromSeconds(result.ExpiresIn);
            var expiresAt = requestedAt + lifetime;
            if (clock.GetUtcNow() >= expiresAt)
            {
                throw new InvalidOperationException("Payment API token expired before it could be used.");
            }

            var margin = TimeSpan.FromTicks(Math.Min(RefreshMargin.Ticks, lifetime.Ticks / 2));
            _current = new Token(result.AccessToken, expiresAt - margin);
            return _current;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void Dispose() => _refreshLock.Dispose();

    internal sealed class Token(string value, DateTimeOffset refreshAt)
    {
        public string Value { get; } = value;
        public DateTimeOffset RefreshAt { get; } = refreshAt;
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("token_type")] string? TokenType,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
