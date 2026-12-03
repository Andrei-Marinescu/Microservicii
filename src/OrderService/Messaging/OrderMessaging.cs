using System.Text;
using OrderService.Data;
using OrderService.Domain;
using Shop.Shared.Messaging;

namespace OrderService.Messaging;

/// <summary>Construirea evenimentelor publicate de serviciul de comenzi (folosită și în testele Pact).</summary>
public static class OrderEvents
{
    public const string Source = "order-service";

    public static EventEnvelope<OrderCreated> CreateOrderCreated(Order order, string? correlationId) =>
        EventEnvelope.Create(EventTypes.OrderCreated, Source, order.ToOrderCreated(), correlationId);
}

/// <summary>
/// Releul outbox-ului: citește periodic evenimentele nepublicate din baza de date și le publică în RabbitMQ.
/// Un eveniment poate fi publicat de două ori (dacă serviciul cade după publicare și înainte de marcare),
/// de aceea destinatarii sunt idempotenți.
/// </summary>
public sealed class OutboxPublisher : BackgroundService
{
    private readonly OrderRepository _repository;
    private readonly IEventPublisher _publisher;
    private readonly ILogger<OutboxPublisher> _logger;

    public OutboxPublisher(OrderRepository repository, IEventPublisher publisher, ILogger<OutboxPublisher> logger)
    {
        _repository = repository;
        _publisher = publisher;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var message in await _repository.GetUnpublishedAsync(50, stoppingToken))
                {
                    await _publisher.PublishAsync(message.Type, message.Id, message.Type,
                        Encoding.UTF8.GetBytes(message.Payload), message.CorrelationId, stoppingToken);
                    await _repository.MarkPublishedAsync(message.Id, stoppingToken);
                    _logger.LogInformation("Evenimentul {Type} {MessageId} a fost publicat din outbox", message.Type, message.Id);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Publicarea din outbox a eșuat; se reîncearcă");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}

/// <summary>Reacția la PaymentCompleted: comanda devine „Paid”.</summary>
public sealed class PaymentCompletedHandler
{
    private readonly OrderRepository _repository;
    private readonly ILogger<PaymentCompletedHandler> _logger;

    public PaymentCompletedHandler(OrderRepository repository, ILogger<PaymentCompletedHandler> logger)
    {
        _repository = repository;
        _logger = logger;
    }

    public async Task HandleAsync(PaymentCompleted payment, CancellationToken cancellationToken)
    {
        var changed = await _repository.MarkPaidAsync(payment.OrderId, payment.PaymentId, payment.CompletedAt, cancellationToken);
        _logger.LogInformation(changed
                ? "Comanda {OrderId} a fost marcată ca plătită ({PaymentId})"
                : "Comanda {OrderId} era deja plătită sau nu există ({PaymentId})",
            payment.OrderId, payment.PaymentId);
    }
}

public sealed class PaymentCompletedConsumer : EventConsumer<PaymentCompleted>
{
    public PaymentCompletedConsumer(RabbitMqConnection connection, IServiceScopeFactory scopeFactory,
        ILogger<PaymentCompletedConsumer> logger)
        : base(connection, scopeFactory, logger)
    {
    }

    protected override string QueueName => "order-service.payment-completed";

    protected override string RoutingKey => EventTypes.PaymentCompleted;

    protected override Task HandleAsync(IServiceProvider services, EventEnvelope<PaymentCompleted> envelope,
        CancellationToken cancellationToken) =>
        services.GetRequiredService<PaymentCompletedHandler>().HandleAsync(envelope.Data, cancellationToken);
}
