using System.Text.RegularExpressions;
using Shop.Shared.Messaging;

namespace OrderService.Domain;

public enum OrderStatus
{
    PendingPayment,
    Paid,
}

public sealed class Order
{
    public required Guid Id { get; init; }
    public required string CustomerId { get; init; }
    public required string CustomerEmail { get; init; }
    public string? CustomerPhone { get; init; }
    public required string Currency { get; init; }
    public required IReadOnlyList<OrderLine> Lines { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public OrderStatus Status { get; set; } = OrderStatus.PendingPayment;
    public DateTimeOffset? PaidAt { get; set; }
    public string? PaymentId { get; set; }

    public long AmountCents => Lines.Sum(l => l.UnitPriceCents * l.Quantity);

    public static Order Create(Guid id, string customerId, string customerEmail, string? customerPhone,
        IReadOnlyList<OrderLine> lines, string currency = "ron") => new()
    {
        Id = id,
        CustomerId = customerId,
        CustomerEmail = customerEmail,
        CustomerPhone = string.IsNullOrWhiteSpace(customerPhone) ? null : customerPhone,
        Currency = currency,
        Lines = lines,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    public OrderCreated ToOrderCreated() =>
        new(Id, CustomerId, CustomerEmail, CustomerPhone, AmountCents, Currency, Lines, CreatedAt);
}

/// <summary>Corpul cererii POST /api/orders.</summary>
public sealed record CreateOrderRequest(IReadOnlyList<OrderItemRequest>? Items, string? CustomerPhone);

public sealed record OrderItemRequest(string ProductId, int Quantity);

/// <summary>Reprezentarea unei comenzi în răspunsurile API.</summary>
public sealed record OrderDto(
    Guid Id,
    string Status,
    string CustomerEmail,
    string? CustomerPhone,
    long AmountCents,
    string Currency,
    IReadOnlyList<OrderLine> Lines,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PaidAt,
    string? PaymentId)
{
    public static OrderDto From(Order order) => new(
        order.Id,
        order.Status.ToString(),
        order.CustomerEmail,
        order.CustomerPhone,
        order.AmountCents,
        order.Currency,
        order.Lines,
        order.CreatedAt,
        order.PaidAt,
        order.PaymentId);
}

public static partial class OrderValidation
{
    public const int MaxQuantity = 100;

    public static Dictionary<string, string[]> Validate(CreateOrderRequest? request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request?.Items is null || request.Items.Count == 0)
        {
            errors["items"] = ["Comanda trebuie să conțină cel puțin un produs."];
        }
        else
        {
            if (request.Items.Any(i => string.IsNullOrWhiteSpace(i.ProductId)))
            {
                errors["items.productId"] = ["Fiecare linie trebuie să aibă un cod de produs."];
            }

            if (request.Items.Any(i => i.Quantity is <= 0 or > MaxQuantity))
            {
                errors["items.quantity"] = [$"Cantitatea trebuie să fie între 1 și {MaxQuantity}."];
            }
        }

        if (!string.IsNullOrWhiteSpace(request?.CustomerPhone) && !PhoneRegex().IsMatch(request.CustomerPhone))
        {
            errors["customerPhone"] = ["Numărul de telefon trebuie să fie în format internațional, de exemplu +40712345678."];
        }

        return errors;
    }

    [GeneratedRegex(@"^\+[1-9][0-9]{7,14}$")]
    private static partial Regex PhoneRegex();
}
