using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Shop.Shared.Messaging;

/// <summary>
/// Bază comună pentru destinatarii de evenimente. Fiecare destinatar are propria coadă, legată de exchange-ul
/// comun după cheia de rutare. Clasa tratează:
/// <list type="bullet">
/// <item>idempotența (mesajele deja procesate sunt confirmate și ignorate);</item>
/// <item>reîncercările limitate, cu pauză crescătoare;</item>
/// <item>coada de mesaje eșuate (dead letter queue) pentru mesajele care nu pot fi procesate.</item>
/// </list>
/// </summary>
public abstract class EventConsumer<T> : BackgroundService
{
    private const string RetryHeader = "x-retry-count";

    private readonly RabbitMqConnection _connection;
    private readonly IServiceScopeFactory _scopeFactory;
    private IModel? _channel;

    protected EventConsumer(RabbitMqConnection connection, IServiceScopeFactory scopeFactory, ILogger logger)
    {
        _connection = connection;
        _scopeFactory = scopeFactory;
        Logger = logger;
    }

    protected ILogger Logger { get; }

    /// <summary>Numele cozii proprii, de forma „serviciu.eveniment”.</summary>
    protected abstract string QueueName { get; }

    /// <summary>Cheia de rutare a evenimentelor ascultate.</summary>
    protected abstract string RoutingKey { get; }

    /// <summary>Prelucrarea propriu-zisă a evenimentului.</summary>
    protected abstract Task HandleAsync(IServiceProvider services, EventEnvelope<T> envelope, CancellationToken cancellationToken);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => StartConsuming(stoppingToken), stoppingToken);

    private void StartConsuming(CancellationToken stoppingToken)
    {
        var options = _connection.Options;
        var channel = _connection.GetConnection().CreateModel();
        RabbitMqConnection.DeclareExchanges(channel, options);

        // Coada de mesaje eșuate a acestui destinatar.
        var deadLetterQueue = QueueName + ".dlq";
        channel.QueueDeclare(deadLetterQueue, durable: true, exclusive: false, autoDelete: false, arguments: null);
        channel.QueueBind(deadLetterQueue, options.DeadLetterExchange, QueueName);

        // Coada principală: mesajele respinse ajung în exchange-ul de mesaje eșuate.
        var arguments = new Dictionary<string, object>
        {
            ["x-dead-letter-exchange"] = options.DeadLetterExchange,
            ["x-dead-letter-routing-key"] = QueueName,
        };
        channel.QueueDeclare(QueueName, durable: true, exclusive: false, autoDelete: false, arguments: arguments);
        channel.QueueBind(QueueName, options.Exchange, RoutingKey);
        channel.BasicQos(0, 10, false);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.Received += (_, delivery) => OnReceivedAsync(channel, delivery, stoppingToken);
        channel.BasicConsume(QueueName, false, consumer);
        _channel = channel;

        Logger.LogInformation("Ascult coada {Queue} (cheia de rutare {RoutingKey})", QueueName, RoutingKey);
    }

    private async Task OnReceivedAsync(IModel channel, BasicDeliverEventArgs delivery, CancellationToken cancellationToken)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<EventEnvelope<T>>(delivery.Body.Span, JsonDefaults.Options)
                           ?? throw new JsonException("Mesajul nu conține un eveniment.");

            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IProcessedMessageStore>();

            if (await store.IsProcessedAsync(QueueName, envelope.Id, cancellationToken))
            {
                Logger.LogInformation("Mesajul {MessageId} a fost deja procesat; este ignorat (idempotență)", envelope.Id);
                channel.BasicAck(delivery.DeliveryTag, false);
                return;
            }

            using (Logger.BeginScope(new Dictionary<string, object?>
                   {
                       ["CorrelationId"] = envelope.CorrelationId,
                       ["MessageId"] = envelope.Id,
                   }))
            {
                await HandleAsync(scope.ServiceProvider, envelope, cancellationToken);
            }

            await store.MarkProcessedAsync(QueueName, envelope.Id, cancellationToken);
            channel.BasicAck(delivery.DeliveryTag, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var retries = GetRetryCount(delivery.BasicProperties);
            if (ex is not JsonException && retries < _connection.Options.MaxRetries)
            {
                Logger.LogWarning(ex, "Procesarea a eșuat; reîncercarea {Retry} din {Max}", retries + 1, _connection.Options.MaxRetries);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, retries)), cancellationToken);
                Republish(channel, delivery, retries + 1);
                channel.BasicAck(delivery.DeliveryTag, false);
            }
            else
            {
                Logger.LogError(ex, "Mesajul este mutat în coada de mesaje eșuate {Queue}.dlq", QueueName);
                channel.BasicNack(delivery.DeliveryTag, false, false);
            }
        }
    }

    private void Republish(IModel channel, BasicDeliverEventArgs delivery, int retryCount)
    {
        var original = delivery.BasicProperties;
        var properties = channel.CreateBasicProperties();
        properties.Persistent = true;
        properties.ContentType = original?.ContentType ?? "application/json";
        if (original?.MessageId is not null)
        {
            properties.MessageId = original.MessageId;
        }

        if (original?.Type is not null)
        {
            properties.Type = original.Type;
        }

        if (original?.CorrelationId is not null)
        {
            properties.CorrelationId = original.CorrelationId;
        }

        properties.Headers = new Dictionary<string, object> { [RetryHeader] = retryCount };

        // Se trimite direct în coada proprie (exchange-ul implicit), nu din nou tuturor abonaților.
        channel.BasicPublish(string.Empty, QueueName, false, properties, delivery.Body);
    }

    private static int GetRetryCount(IBasicProperties? properties)
    {
        if (properties?.Headers is null || !properties.Headers.TryGetValue(RetryHeader, out var value) || value is null)
        {
            return 0;
        }

        return value switch
        {
            int i => i,
            long l => (int)l,
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), out var parsed) => parsed,
            _ => 0,
        };
    }

    public override void Dispose()
    {
        _channel?.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
