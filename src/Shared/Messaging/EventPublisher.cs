using System.Text.Json;
using RabbitMQ.Client;

namespace Shop.Shared.Messaging;

public interface IEventPublisher
{
    Task PublishAsync(string routingKey, string messageId, string type, ReadOnlyMemory<byte> body, string? correlationId,
        CancellationToken cancellationToken = default);
}

public static class EventPublisherExtensions
{
    public static Task PublishEventAsync<T>(this IEventPublisher publisher, EventEnvelope<T> envelope,
        CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonDefaults.Options);
        return publisher.PublishAsync(envelope.Type, envelope.Id, envelope.Type, body, envelope.CorrelationId, cancellationToken);
    }
}

/// <summary>
/// Publică mesaje persistente în exchange-ul comun și așteaptă confirmarea brokerului (publisher confirms),
/// astfel încât un mesaj să fie considerat trimis doar după ce RabbitMQ l-a preluat.
/// </summary>
public sealed class RabbitMqEventPublisher : IEventPublisher, IDisposable
{
    private readonly RabbitMqConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IModel? _channel;

    public RabbitMqEventPublisher(RabbitMqConnection connection)
    {
        _connection = connection;
    }

    public async Task PublishAsync(string routingKey, string messageId, string type, ReadOnlyMemory<byte> body,
        string? correlationId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var channel = EnsureChannel();
            var properties = channel.CreateBasicProperties();
            properties.Persistent = true;
            properties.ContentType = "application/json";
            properties.MessageId = messageId;
            properties.Type = type;
            if (correlationId is not null)
            {
                properties.CorrelationId = correlationId;
            }

            properties.Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

            channel.BasicPublish(_connection.Options.Exchange, routingKey, false, properties, body);
            channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
        }
        finally
        {
            _gate.Release();
        }
    }

    private IModel EnsureChannel()
    {
        if (_channel is { IsOpen: true })
        {
            return _channel;
        }

        _channel = _connection.GetConnection().CreateModel();
        _channel.ConfirmSelect();
        RabbitMqConnection.DeclareExchanges(_channel, _connection.Options);
        return _channel;
    }

    public void Dispose()
    {
        _channel?.Dispose();
        _gate.Dispose();
    }
}
