using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Shop.Shared.Messaging;

public sealed class RabbitMqOptions
{
    public string HostName { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string UserName { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string ClientName { get; set; } = "shop-service";

    /// <summary>Exchange de tip topic în care se publică toate evenimentele.</summary>
    public string Exchange { get; set; } = "shop.events";

    /// <summary>Exchange în care ajung mesajele care nu au putut fi procesate.</summary>
    public string DeadLetterExchange { get; set; } = "shop.events.dlx";

    /// <summary>Numărul maxim de reîncercări înainte ca mesajul să ajungă în coada de mesaje eșuate.</summary>
    public int MaxRetries { get; set; } = 3;
}

/// <summary>
/// Conexiunea unică a serviciului la RabbitMQ. La pornire, brokerul poate să nu fie încă disponibil,
/// așa că se reîncearcă de mai multe ori înainte de a renunța.
/// </summary>
public sealed class RabbitMqConnection : IDisposable
{
    private readonly RabbitMqOptions _options;
    private readonly ILogger<RabbitMqConnection> _logger;
    private readonly object _lock = new();
    private IConnection? _connection;

    public RabbitMqConnection(IOptions<RabbitMqOptions> options, ILogger<RabbitMqConnection> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public RabbitMqOptions Options => _options;

    public IConnection GetConnection()
    {
        if (_connection is { IsOpen: true })
        {
            return _connection;
        }

        lock (_lock)
        {
            if (_connection is { IsOpen: true })
            {
                return _connection;
            }

            var factory = new ConnectionFactory
            {
                HostName = _options.HostName,
                Port = _options.Port,
                UserName = _options.UserName,
                Password = _options.Password,
                DispatchConsumersAsync = true,
                AutomaticRecoveryEnabled = true,
            };

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    _connection = factory.CreateConnection(_options.ClientName);
                    _logger.LogInformation("Conectat la RabbitMQ ({Host}:{Port})", _options.HostName, _options.Port);
                    return _connection;
                }
                catch (BrokerUnreachableException ex) when (attempt < 30)
                {
                    _logger.LogWarning(ex, "RabbitMQ nu este disponibil (încercarea {Attempt}); se reîncearcă", attempt);
                    Thread.Sleep(TimeSpan.FromSeconds(2));
                }
            }
        }
    }

    /// <summary>Declară exchange-urile comune; operația este idempotentă.</summary>
    public static void DeclareExchanges(IModel channel, RabbitMqOptions options)
    {
        channel.ExchangeDeclare(options.Exchange, ExchangeType.Topic, durable: true, autoDelete: false);
        channel.ExchangeDeclare(options.DeadLetterExchange, ExchangeType.Direct, durable: true, autoDelete: false);
    }

    public void Dispose() => _connection?.Dispose();
}
