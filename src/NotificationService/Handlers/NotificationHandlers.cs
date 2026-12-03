using System.Globalization;
using System.Text;
using NotificationService.Channels;
using NotificationService.Orders;
using Shop.Shared.Messaging;

namespace NotificationService.Handlers;

public static class MessageFormatter
{
    private static readonly CultureInfo Romanian = CultureInfo.GetCultureInfo("ro-RO");

    public static string Money(long amountCents, string currency) =>
        string.Create(Romanian, $"{amountCents / 100m:N2} {currency.ToUpperInvariant()}");

    public static string ShortId(Guid orderId) => orderId.ToString("N")[..8].ToUpperInvariant();

    public static (string Subject, string Body) OrderReceived(OrderCreated order)
    {
        var body = new StringBuilder();
        body.AppendLine("Bună ziua,");
        body.AppendLine();
        body.AppendLine($"Am primit comanda {order.OrderId}. Produse:");
        foreach (var line in order.Lines)
        {
            body.AppendLine($" - {line.Name} x {line.Quantity}: {Money(line.UnitPriceCents * line.Quantity, order.Currency)}");
        }

        body.AppendLine();
        body.AppendLine($"Total: {Money(order.AmountCents, order.Currency)}. Vă anunțăm imediat ce plata este confirmată.");
        return ($"Comanda {ShortId(order.OrderId)} a fost înregistrată", body.ToString());
    }

    public static (string Subject, string Body) PaymentConfirmed(PaymentCompleted payment, OrderSummary? order) =>
        ($"Plata pentru comanda {ShortId(payment.OrderId)} a fost confirmată",
            $"Bună ziua,\n\nPlata de {Money(payment.AmountCents, payment.Currency)} pentru comanda {payment.OrderId} " +
            $"a fost confirmată (referință {payment.PaymentId}).\nStarea comenzii: {order?.Status ?? "necunoscută"}.\n");

    public static string PaymentSms(PaymentCompleted payment) =>
        $"Plata de {Money(payment.AmountCents, payment.Currency)} pentru comanda {ShortId(payment.OrderId)} a fost confirmată.";
}

/// <summary>OrderCreated → email „comanda a fost înregistrată”.</summary>
public sealed class OrderCreatedNotificationHandler
{
    private readonly IEmailSender _email;

    public OrderCreatedNotificationHandler(IEmailSender email) => _email = email;

    public Task HandleAsync(OrderCreated order, CancellationToken cancellationToken)
    {
        var (subject, body) = MessageFormatter.OrderReceived(order);
        return _email.SendAsync(order.CustomerEmail, subject, body, cancellationToken);
    }
}

/// <summary>
/// PaymentCompleted → email și SMS. Evenimentul nu conține datele de contact, așa că serviciul le cere
/// prin REST de la Order Service (apel autentificat cu token de serviciu).
/// </summary>
public sealed class PaymentCompletedNotificationHandler
{
    private readonly IOrderApiClient _orders;
    private readonly IEmailSender _email;
    private readonly ISmsSender _sms;
    private readonly ILogger<PaymentCompletedNotificationHandler> _logger;

    public PaymentCompletedNotificationHandler(IOrderApiClient orders, IEmailSender email, ISmsSender sms,
        ILogger<PaymentCompletedNotificationHandler> logger)
    {
        _orders = orders;
        _email = email;
        _sms = sms;
        _logger = logger;
    }

    public async Task HandleAsync(PaymentCompleted payment, CancellationToken cancellationToken)
    {
        var order = await _orders.GetOrderAsync(payment.OrderId, cancellationToken);
        if (order is null)
        {
            _logger.LogWarning("Comanda {OrderId} nu a fost găsită; notificarea nu poate fi trimisă", payment.OrderId);
            return;
        }

        var (subject, body) = MessageFormatter.PaymentConfirmed(payment, order);
        await _email.SendAsync(order.CustomerEmail, subject, body, cancellationToken);

        if (!string.IsNullOrWhiteSpace(order.CustomerPhone))
        {
            await _sms.SendAsync(order.CustomerPhone, MessageFormatter.PaymentSms(payment), cancellationToken);
        }
    }
}

public sealed class OrderCreatedNotificationConsumer : EventConsumer<OrderCreated>
{
    public OrderCreatedNotificationConsumer(RabbitMqConnection connection, IServiceScopeFactory scopeFactory,
        ILogger<OrderCreatedNotificationConsumer> logger)
        : base(connection, scopeFactory, logger)
    {
    }

    protected override string QueueName => "notification-service.order-created";

    protected override string RoutingKey => EventTypes.OrderCreated;

    protected override Task HandleAsync(IServiceProvider services, EventEnvelope<OrderCreated> envelope,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<OrderCreatedNotificationHandler>().HandleAsync(envelope.Data, cancellationToken);
}

public sealed class PaymentCompletedNotificationConsumer : EventConsumer<PaymentCompleted>
{
    public PaymentCompletedNotificationConsumer(RabbitMqConnection connection, IServiceScopeFactory scopeFactory,
        ILogger<PaymentCompletedNotificationConsumer> logger)
        : base(connection, scopeFactory, logger)
    {
    }

    protected override string QueueName => "notification-service.payment-completed";

    protected override string RoutingKey => EventTypes.PaymentCompleted;

    protected override Task HandleAsync(IServiceProvider services, EventEnvelope<PaymentCompleted> envelope,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<PaymentCompletedNotificationHandler>().HandleAsync(envelope.Data, cancellationToken);
}
