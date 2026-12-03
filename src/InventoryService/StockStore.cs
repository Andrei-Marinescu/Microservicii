namespace InventoryService;

public sealed record Product(string Id, string Name, long UnitPriceCents, int Available);

public sealed record ReservationResult(bool Success, string Reason, IReadOnlyList<(Product Product, int Quantity)> Lines);

/// <summary>
/// Stocul magazinului, ținut în memorie (suficient pentru demonstrarea integrării).
/// Rezervarea este idempotentă după identificatorul comenzii.
/// </summary>
public sealed class StockStore
{
    private readonly Dictionary<string, Product> _products = new(StringComparer.OrdinalIgnoreCase)
    {
        ["P-100"] = new Product("P-100", "Tastatură mecanică", 34900, 25),
        ["P-200"] = new Product("P-200", "Mouse wireless", 12900, 40),
        ["P-300"] = new Product("P-300", "Monitor 27 inch", 129900, 5),
    };

    private readonly HashSet<string> _reservedOrders = new();
    private readonly object _lock = new();

    public Product? Find(string productId)
    {
        lock (_lock)
        {
            return _products.GetValueOrDefault(productId);
        }
    }

    public ReservationResult Reserve(string orderId, IEnumerable<(string ProductId, int Quantity)> requestedLines)
    {
        // Aceeași linie poate apărea de mai multe ori; cantitățile se adună.
        var lines = requestedLines
            .GroupBy(l => l.ProductId, StringComparer.OrdinalIgnoreCase)
            .Select(g => (ProductId: g.Key, Quantity: g.Sum(l => l.Quantity)))
            .ToList();

        lock (_lock)
        {
            var resolved = new List<(Product Product, int Quantity)>();
            foreach (var (productId, quantity) in lines)
            {
                if (!_products.TryGetValue(productId, out var product))
                {
                    return new ReservationResult(false, $"Produsul {productId} nu există.", []);
                }

                if (quantity <= 0)
                {
                    return new ReservationResult(false, $"Cantitate invalidă pentru {productId}.", []);
                }

                if (!_reservedOrders.Contains(orderId) && product.Available < quantity)
                {
                    return new ReservationResult(false,
                        $"Stoc insuficient pentru {product.Name}: disponibile {product.Available}, cerute {quantity}.", []);
                }

                resolved.Add((product, quantity));
            }

            if (_reservedOrders.Add(orderId))
            {
                foreach (var (product, quantity) in resolved)
                {
                    _products[product.Id] = product with { Available = product.Available - quantity };
                }
            }

            return new ReservationResult(true, string.Empty, resolved);
        }
    }
}
