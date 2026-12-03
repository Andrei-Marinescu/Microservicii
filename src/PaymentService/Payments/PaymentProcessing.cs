using Shop.Shared.Messaging;
using Stripe;
using EventTypes = Shop.Shared.Messaging.EventTypes;

namespace PaymentService.Payments;

/// <summary>Construirea evenimentelor publicate de serviciul de plăți (folosită și în testele Pact).</summary>
public static class PaymentEvents
{
    public const string Source = "payment-service";

    public static EventEnvelope<PaymentCompleted> CreatePaymentCompleted(Guid orderId, string paymentId, long amountCents,
        string currency, string provider, string? correlationId) =>
        EventEnvelope.Create(EventTypes.PaymentCompleted, Source,
            new PaymentCompleted(orderId, paymentId, amountCents, currency, provider, DateTimeOffset.UtcNow),
            correlationId);
}

/// <summary>Confirmarea unei plăți și publicarea evenimentului PaymentCompleted (o singură dată per comandă).</summary>
public sealed class PaymentCompletionService
{
    private readonly PaymentStore _store;
    private readonly IEventPublisher _publisher;
    private readonly ILogger<PaymentCompletionService> _logger;

    public PaymentCompletionService(PaymentStore store, IEventPublisher publisher, ILogger<PaymentCompletionService> logger)
    {
        _store = store;
        _publisher = publisher;
        _logger = logger;
    }

    public async Task CompleteAsync(Guid orderId, string paymentId, long amountCents, string currency, string provider,
        string? correlationId, CancellationToken cancellationToken)
    {
        if (!_store.TryMarkSucceeded(orderId, paymentId, provider, amountCents, currency, correlationId))
        {
            _logger.LogInformation("Plata pentru comanda {OrderId} era deja confirmată; evenimentul nu se republică", orderId);
            return;
        }

        var record = _store.Find(orderId);
        var envelope = PaymentEvents.CreatePaymentCompleted(orderId, paymentId, amountCents, currency, provider,
            correlationId ?? record?.CorrelationId);
        await _publisher.PublishEventAsync(envelope, cancellationToken);
        _logger.LogInformation("Plata {PaymentId} pentru comanda {OrderId} a fost confirmată ({Provider})", paymentId, orderId, provider);
    }
}

/// <summary>Reacția la OrderCreated: se încasează plata pentru comanda nouă.</summary>
public sealed class OrderCreatedHandler
{
    private readonly IPaymentGateway _gateway;
    private readonly PaymentStore _store;
    private readonly PaymentCompletionService _completion;
    private readonly ILogger<OrderCreatedHandler> _logger;

    public OrderCreatedHandler(IPaymentGateway gateway, PaymentStore store, PaymentCompletionService completion,
        ILogger<OrderCreatedHandler> logger)
    {
        _gateway = gateway;
        _store = store;
        _completion = completion;
        _logger = logger;
    }

    public async Task HandleAsync(EventEnvelope<OrderCreated> envelope, CancellationToken cancellationToken)
    {
        var order = envelope.Data;
        var existing = _store.Find(order.OrderId);
        if (existing is { State: PaymentState.Succeeded })
        {
            _logger.LogInformation("Comanda {OrderId} este deja plătită", order.OrderId);
            return;
        }

        var attempt = await _gateway.ChargeAsync(order, cancellationToken);
        _store.Upsert(new PaymentRecord(order.OrderId, attempt.PaymentId, attempt.Provider, order.AmountCents, order.Currency,
            PaymentState.Pending, envelope.CorrelationId, DateTimeOffset.UtcNow));

        if (attempt.State == PaymentState.Succeeded)
        {
            await _completion.CompleteAsync(order.OrderId, attempt.PaymentId, order.AmountCents, order.Currency,
                attempt.Provider, envelope.CorrelationId, cancellationToken);
        }
        else
        {
            _logger.LogInformation("Plata {PaymentId} este în curs; se așteaptă webhook-ul Stripe", attempt.PaymentId);
        }
    }
}

public sealed class OrderCreatedConsumer : EventConsumer<OrderCreated>
{
    public OrderCreatedConsumer(RabbitMqConnection connection, IServiceScopeFactory scopeFactory,
        ILogger<OrderCreatedConsumer> logger)
        : base(connection, scopeFactory, logger)
    {
    }

    protected override string QueueName => "payment-service.order-created";

    protected override string RoutingKey => EventTypes.OrderCreated;

    protected override Task HandleAsync(IServiceProvider services, EventEnvelope<OrderCreated> envelope,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<OrderCreatedHandler>().HandleAsync(envelope, cancellationToken);
}

public enum WebhookResult
{
    Processed,
    Ignored,
    Duplicate,
    InvalidSignature,
}

/// <summary>
/// Tratarea webhook-urilor Stripe: verificarea semnăturii HMAC-SHA256 din antetul Stripe-Signature
/// (inclusiv momentul trimiterii, împotriva reluării), deduplicarea după identificatorul evenimentului
/// și confirmarea plății.
/// </summary>
public sealed class StripeWebhookHandler
{
    private const string ConsumerName = "stripe-webhook";

    private readonly StripeOptions _options;
    private readonly IProcessedMessageStore _processed;
    private readonly PaymentStore _store;
    private readonly PaymentCompletionService _completion;
    private readonly ILogger<StripeWebhookHandler> _logger;

    public StripeWebhookHandler(StripeOptions options, IProcessedMessageStore processed, PaymentStore store,
        PaymentCompletionService completion, ILogger<StripeWebhookHandler> logger)
    {
        _options = options;
        _processed = processed;
        _store = store;
        _completion = completion;
        _logger = logger;
    }

    public async Task<WebhookResult> HandleAsync(string json, string signatureHeader, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_options.WebhookSecret))
        {
            _logger.LogWarning("Webhook primit, dar secretul de semnare nu este configurat");
            return WebhookResult.InvalidSignature;
        }

        Event stripeEvent;
        try
        {
            stripeEvent = EventUtility.ConstructEvent(json, signatureHeader, _options.WebhookSecret,
                throwOnApiVersionMismatch: false);
        }
        catch (StripeException ex)
        {
            _logger.LogWarning(ex, "Semnătura webhook-ului Stripe este invalidă");
            return WebhookResult.InvalidSignature;
        }

        if (await _processed.IsProcessedAsync(ConsumerName, stripeEvent.Id, cancellationToken))
        {
            return WebhookResult.Duplicate;
        }

        var result = WebhookResult.Ignored;
        if (stripeEvent.Type == "payment_intent.succeeded" && stripeEvent.Data.Object is PaymentIntent intent
            && intent.Metadata is not null && intent.Metadata.TryGetValue("orderId", out var orderIdText)
            && Guid.TryParse(orderIdText, out var orderId))
        {
            var correlationId = _store.Find(orderId)?.CorrelationId;
            await _completion.CompleteAsync(orderId, intent.Id, intent.Amount, intent.Currency, "stripe", correlationId,
                cancellationToken);
            result = WebhookResult.Processed;
        }

        await _processed.MarkProcessedAsync(ConsumerName, stripeEvent.Id, cancellationToken);
        return result;
    }
}
