using System.Text.Json;

namespace Shop.Shared.Messaging;

/// <summary>Cheile de rutare (și tipurile) evenimentelor publicate în RabbitMQ.</summary>
public static class EventTypes
{
    public const string OrderCreated = "order.created";
    public const string PaymentCompleted = "payment.completed";
}

/// <summary>O linie dintr-o comandă. Sumele sunt în subunități (bani), ca la Stripe.</summary>
public sealed record OrderLine(string ProductId, string Name, int Quantity, long UnitPriceCents);

/// <summary>Evenimentul publicat de Order Service după salvarea unei comenzi.</summary>
public sealed record OrderCreated(
    Guid OrderId,
    string CustomerId,
    string CustomerEmail,
    string? CustomerPhone,
    long AmountCents,
    string Currency,
    IReadOnlyList<OrderLine> Lines,
    DateTimeOffset CreatedAt);

/// <summary>Evenimentul publicat de Payment Service după confirmarea plății.</summary>
public sealed record PaymentCompleted(
    Guid OrderId,
    string PaymentId,
    long AmountCents,
    string Currency,
    string Provider,
    DateTimeOffset CompletedAt);

/// <summary>
/// Plicul comun al tuturor evenimentelor (inspirat de CloudEvents):
/// identificator unic (pentru idempotență), tip, sursă, moment, identificator de corelare și datele propriu-zise.
/// </summary>
public sealed record EventEnvelope<T>(
    string Id,
    string Type,
    string Source,
    DateTimeOffset Time,
    string? CorrelationId,
    T Data);

public static class EventEnvelope
{
    public static EventEnvelope<T> Create<T>(string type, string source, T data, string? correlationId = null) =>
        new(Guid.NewGuid().ToString(), type, source, DateTimeOffset.UtcNow, correlationId, data);
}

/// <summary>Setările JSON folosite peste tot (camelCase, ca în contractele AsyncAPI și Pact).</summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
