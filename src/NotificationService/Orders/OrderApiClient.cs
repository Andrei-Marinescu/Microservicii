using System.Net;
using System.Net.Http.Headers;
using Shop.Shared.Messaging;
using Shop.Shared.Security;

namespace NotificationService.Orders;

/// <summary>Datele unei comenzi de care are nevoie serviciul de notificări (cititor tolerant: doar aceste câmpuri).</summary>
public sealed record OrderSummary(
    Guid Id,
    string Status,
    string CustomerEmail,
    string? CustomerPhone,
    long AmountCents,
    string Currency);

public interface IOrderApiClient
{
    Task<OrderSummary?> GetOrderAsync(Guid orderId, CancellationToken cancellationToken);
}

/// <summary>
/// Client REST pentru Order Service. Este consumatorul din contractul Pact „NotificationService → OrderService”.
/// Fiecare cerere poartă un token de serviciu (client credentials) cu rolul „order-reader”.
/// </summary>
public sealed class OrderApiClient : IOrderApiClient
{
    private readonly HttpClient _http;
    private readonly IAccessTokenSource _tokens;

    public OrderApiClient(HttpClient http, IAccessTokenSource tokens)
    {
        _http = http;
        _tokens = tokens;
    }

    public async Task<OrderSummary?> GetOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/orders/{orderId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _tokens.GetTokenAsync(cancellationToken));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<OrderSummary>(JsonDefaults.Options, cancellationToken);
    }
}
