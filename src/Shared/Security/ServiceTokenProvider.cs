using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Shop.Shared.Security;

/// <summary>Sursă de token-uri de acces pentru apelurile făcute de un serviciu.</summary>
public interface IAccessTokenSource
{
    Task<string> GetTokenAsync(CancellationToken cancellationToken = default);
}

public sealed class ServiceTokenOptions
{
    public string TokenEndpoint { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
}

/// <summary>
/// Obține un token de serviciu prin fluxul OAuth 2.0 „client credentials” (fără utilizator) și îl păstrează
/// până aproape de expirare. Token-ul este trimis apoi în antetul Authorization al apelurilor dintre servicii.
/// </summary>
public sealed class ServiceTokenProvider : IAccessTokenSource
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ServiceTokenOptions _options;
    private readonly ILogger<ServiceTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public ServiceTokenProvider(IHttpClientFactory httpClientFactory, IOptions<ServiceTokenOptions> options,
        ILogger<ServiceTokenProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        if (_token is not null && DateTimeOffset.UtcNow < _expiresAt)
        {
            return _token;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expiresAt)
            {
                return _token;
            }

            var client = _httpClientFactory.CreateClient(nameof(ServiceTokenProvider));
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _options.ClientId,
                ["client_secret"] = _options.ClientSecret,
            });
            using var response = await client.PostAsync(_options.TokenEndpoint, content, cancellationToken);
            response.EnsureSuccessStatusCode();

            var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken)
                        ?? throw new InvalidOperationException("Răspuns gol de la serverul de autorizare.");

            _token = token.AccessToken;
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(10, token.ExpiresIn - 30));
            _logger.LogInformation("Token de serviciu obținut pentru clientul {ClientId}", _options.ClientId);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
