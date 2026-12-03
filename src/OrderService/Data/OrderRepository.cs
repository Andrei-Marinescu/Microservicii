using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OrderService.Domain;
using Shop.Shared.Messaging;

namespace OrderService.Data;

public sealed record OutboxMessage(string Id, string Type, string Payload, string? CorrelationId);

/// <summary>
/// Baza de date proprie a serviciului de comenzi (SQLite). Conține comenzile, tabela outbox și
/// identificatorii mesajelor deja procesate. Niciun alt serviciu nu are acces la ea.
/// </summary>
public sealed class OrderRepository : IProcessedMessageStore, IDisposable
{
    private readonly string _connectionString;

    // O bază de date SQLite în memorie există doar cât timp rămâne deschisă cel puțin o conexiune.
    private readonly SqliteConnection? _keepAlive;

    public OrderRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("Orders") ?? "Data Source=orders.db";

        if (_connectionString.Contains("Mode=Memory", StringComparison.OrdinalIgnoreCase))
        {
            _keepAlive = new SqliteConnection(_connectionString);
            _keepAlive.Open();
        }

        Initialize();
    }

    private void Initialize()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS orders (
                id TEXT PRIMARY KEY,
                customer_id TEXT NOT NULL,
                customer_email TEXT NOT NULL,
                customer_phone TEXT NULL,
                currency TEXT NOT NULL,
                lines_json TEXT NOT NULL,
                status TEXT NOT NULL,
                created_at TEXT NOT NULL,
                paid_at TEXT NULL,
                payment_id TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_orders_customer ON orders (customer_id);
            CREATE TABLE IF NOT EXISTS outbox (
                id TEXT PRIMARY KEY,
                type TEXT NOT NULL,
                payload TEXT NOT NULL,
                correlation_id TEXT NULL,
                created_at TEXT NOT NULL,
                published_at TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS processed_messages (
                consumer TEXT NOT NULL,
                message_id TEXT NOT NULL,
                processed_at TEXT NOT NULL,
                PRIMARY KEY (consumer, message_id)
            );
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    /// <summary>
    /// Outbox tranzacțional: comanda și evenimentul care o anunță se salvează în aceeași tranzacție locală.
    /// Evenimentul este publicat ulterior în RabbitMQ de <see cref="Messaging.OutboxPublisher"/>.
    /// </summary>
    public async Task SaveWithOutboxAsync(Order order, EventEnvelope<OrderCreated> orderCreated, CancellationToken cancellationToken)
    {
        await using var connection = Open();
        await using var transaction = connection.BeginTransaction();

        await using (var insertOrder = connection.CreateCommand())
        {
            insertOrder.Transaction = transaction;
            insertOrder.CommandText = """
                INSERT INTO orders (id, customer_id, customer_email, customer_phone, currency, lines_json, status, created_at)
                VALUES ($id, $customerId, $email, $phone, $currency, $lines, $status, $createdAt);
                """;
            insertOrder.Parameters.AddWithValue("$id", order.Id.ToString());
            insertOrder.Parameters.AddWithValue("$customerId", order.CustomerId);
            insertOrder.Parameters.AddWithValue("$email", order.CustomerEmail);
            insertOrder.Parameters.AddWithValue("$phone", (object?)order.CustomerPhone ?? DBNull.Value);
            insertOrder.Parameters.AddWithValue("$currency", order.Currency);
            insertOrder.Parameters.AddWithValue("$lines", JsonSerializer.Serialize(order.Lines, JsonDefaults.Options));
            insertOrder.Parameters.AddWithValue("$status", order.Status.ToString());
            insertOrder.Parameters.AddWithValue("$createdAt", Format(order.CreatedAt));
            await insertOrder.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insertOutbox = connection.CreateCommand())
        {
            insertOutbox.Transaction = transaction;
            insertOutbox.CommandText = """
                INSERT INTO outbox (id, type, payload, correlation_id, created_at)
                VALUES ($id, $type, $payload, $correlationId, $createdAt);
                """;
            insertOutbox.Parameters.AddWithValue("$id", orderCreated.Id);
            insertOutbox.Parameters.AddWithValue("$type", orderCreated.Type);
            insertOutbox.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(orderCreated, JsonDefaults.Options));
            insertOutbox.Parameters.AddWithValue("$correlationId", (object?)orderCreated.CorrelationId ?? DBNull.Value);
            insertOutbox.Parameters.AddWithValue("$createdAt", Format(DateTimeOffset.UtcNow));
            await insertOutbox.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<Order?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM orders WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Map(reader) : null;
    }

    public async Task<IReadOnlyList<Order>> ListByCustomerAsync(string customerId, CancellationToken cancellationToken)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM orders WHERE customer_id = $customerId ORDER BY created_at DESC;";
        command.Parameters.AddWithValue("$customerId", customerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var orders = new List<Order>();
        while (await reader.ReadAsync(cancellationToken))
        {
            orders.Add(Map(reader));
        }

        return orders;
    }

    /// <summary>Marchează comanda ca plătită. Operația este idempotentă.</summary>
    public async Task<bool> MarkPaidAsync(Guid orderId, string paymentId, DateTimeOffset paidAt, CancellationToken cancellationToken)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE orders SET status = $paid, paid_at = $paidAt, payment_id = $paymentId
            WHERE id = $id AND status <> $paid;
            """;
        command.Parameters.AddWithValue("$paid", nameof(OrderStatus.Paid));
        command.Parameters.AddWithValue("$paidAt", Format(paidAt));
        command.Parameters.AddWithValue("$paymentId", paymentId);
        command.Parameters.AddWithValue("$id", orderId.ToString());
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<OutboxMessage>> GetUnpublishedAsync(int max, CancellationToken cancellationToken)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, type, payload, correlation_id FROM outbox
            WHERE published_at IS NULL ORDER BY created_at LIMIT $max;
            """;
        command.Parameters.AddWithValue("$max", max);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var messages = new List<OutboxMessage>();
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(new OutboxMessage(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return messages;
    }

    public async Task MarkPublishedAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE outbox SET published_at = $now WHERE id = $id;";
        command.Parameters.AddWithValue("$now", Format(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> IsProcessedAsync(string consumer, string messageId, CancellationToken cancellationToken)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM processed_messages WHERE consumer = $consumer AND message_id = $id;";
        command.Parameters.AddWithValue("$consumer", consumer);
        command.Parameters.AddWithValue("$id", messageId);
        var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        return count > 0;
    }

    public async Task MarkProcessedAsync(string consumer, string messageId, CancellationToken cancellationToken)
    {
        await using var connection = Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO processed_messages (consumer, message_id, processed_at)
            VALUES ($consumer, $id, $now);
            """;
        command.Parameters.AddWithValue("$consumer", consumer);
        command.Parameters.AddWithValue("$id", messageId);
        command.Parameters.AddWithValue("$now", Format(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static Order Map(SqliteDataReader reader)
    {
        var lines = JsonSerializer.Deserialize<List<OrderLine>>(reader.GetString(reader.GetOrdinal("lines_json")), JsonDefaults.Options)
                    ?? [];
        var phoneOrdinal = reader.GetOrdinal("customer_phone");
        var paidAtOrdinal = reader.GetOrdinal("paid_at");
        var paymentOrdinal = reader.GetOrdinal("payment_id");

        return new Order
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("id"))),
            CustomerId = reader.GetString(reader.GetOrdinal("customer_id")),
            CustomerEmail = reader.GetString(reader.GetOrdinal("customer_email")),
            CustomerPhone = reader.IsDBNull(phoneOrdinal) ? null : reader.GetString(phoneOrdinal),
            Currency = reader.GetString(reader.GetOrdinal("currency")),
            Lines = lines,
            CreatedAt = Parse(reader.GetString(reader.GetOrdinal("created_at"))),
            Status = Enum.Parse<OrderStatus>(reader.GetString(reader.GetOrdinal("status"))),
            PaidAt = reader.IsDBNull(paidAtOrdinal) ? null : Parse(reader.GetString(paidAtOrdinal)),
            PaymentId = reader.IsDBNull(paymentOrdinal) ? null : reader.GetString(paymentOrdinal),
        };
    }

    private static string Format(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public void Dispose() => _keepAlive?.Dispose();
}
