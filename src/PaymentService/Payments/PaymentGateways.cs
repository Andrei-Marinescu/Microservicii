using Shop.Shared.Messaging;
using Stripe;

namespace PaymentService.Payments;

public sealed record PaymentAttempt(string PaymentId, string Provider, PaymentState State);

/// <summary>Procesatorul de plăți extern, ascuns în spatele unei interfețe (fațadă).</summary>
public interface IPaymentGateway
{
    string Name { get; }

    Task<PaymentAttempt> ChargeAsync(OrderCreated order, CancellationToken cancellationToken);
}

public sealed class StripeOptions
{
    /// <summary>Cheia secretă de test (sk_test_...). Fără ea, serviciul folosește modul simulat.</summary>
    public string SecretKey { get; set; } = string.Empty;

    /// <summary>Secretul de semnare al webhook-ului (whsec_...).</summary>
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>Metoda de plată de test folosită automat (cardul de test Visa al Stripe).</summary>
    public string TestPaymentMethod { get; set; } = "pm_card_visa";

    public bool IsConfigured => SecretKey.StartsWith("sk_test_", StringComparison.Ordinal);
}

/// <summary>
/// Plată prin Stripe, în mediul de test (sandbox). Se creează și se confirmă un PaymentIntent cu cardul de test;
/// cheia de idempotență garantează că o comandă nu este taxată de două ori, chiar dacă mesajul se repetă.
/// Rezultatul final este confirmat și prin webhook-ul payment_intent.succeeded.
/// </summary>
public sealed class StripePaymentGateway : IPaymentGateway
{
    private readonly StripeClient _client;
    private readonly StripeOptions _options;

    public StripePaymentGateway(StripeOptions options)
    {
        _options = options;
        _client = new StripeClient(options.SecretKey);
    }

    public string Name => "stripe";

    public async Task<PaymentAttempt> ChargeAsync(OrderCreated order, CancellationToken cancellationToken)
    {
        var service = new PaymentIntentService(_client);
        var createOptions = new PaymentIntentCreateOptions
        {
            Amount = order.AmountCents,
            Currency = order.Currency,
            PaymentMethod = _options.TestPaymentMethod,
            PaymentMethodTypes = new List<string> { "card" },
            Confirm = true,
            Description = $"Comanda {order.OrderId}",
            ReceiptEmail = order.CustomerEmail,
            Metadata = new Dictionary<string, string> { ["orderId"] = order.OrderId.ToString() },
        };
        var requestOptions = new RequestOptions { IdempotencyKey = $"order-{order.OrderId}" };

        var intent = await service.CreateAsync(createOptions, requestOptions, cancellationToken);
        var state = intent.Status == "succeeded" ? PaymentState.Succeeded : PaymentState.Pending;
        return new PaymentAttempt(intent.Id, Name, state);
    }
}

/// <summary>Mod simulat, folosit când nu există chei Stripe (de exemplu în testul automat din CI).</summary>
public sealed class SimulatedPaymentGateway : IPaymentGateway
{
    public string Name => "simulated";

    public Task<PaymentAttempt> ChargeAsync(OrderCreated order, CancellationToken cancellationToken) =>
        Task.FromResult(new PaymentAttempt($"sim_{order.OrderId:N}", Name, PaymentState.Succeeded));
}
