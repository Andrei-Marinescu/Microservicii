using Grpc.Core;
using InventoryContracts;
using OrderService.Domain;
using Shop.Shared.Messaging;

namespace OrderService.Inventory;

public sealed record InventoryReservation(bool Success, string Reason, IReadOnlyList<OrderLine> Lines);

public sealed class InventoryUnavailableException(string message, Exception innerException)
    : Exception(message, innerException);

/// <summary>Accesul la serviciul de stoc, ascuns în spatele unei interfețe (ușor de înlocuit în teste).</summary>
public interface IInventoryGateway
{
    Task<InventoryReservation> ReserveAsync(Guid orderId, IReadOnlyList<OrderItemRequest> items, string? correlationId,
        CancellationToken cancellationToken);
}

/// <summary>
/// Apel sincron gRPC către Inventory Service. Canalul folosește TLS reciproc (certificat de client), iar fiecare
/// apel poartă un token JWT de serviciu (vezi <see cref="OrderApp"/>). Apelul are un timp limită (deadline).
/// </summary>
public sealed class GrpcInventoryGateway : IInventoryGateway
{
    private readonly InventoryContracts.Inventory.InventoryClient _client;
    private readonly ILogger<GrpcInventoryGateway> _logger;
    private readonly TimeSpan _timeout;

    public GrpcInventoryGateway(InventoryContracts.Inventory.InventoryClient client, ILogger<GrpcInventoryGateway> logger,
        IConfiguration configuration)
    {
        _client = client;
        _logger = logger;
        _timeout = TimeSpan.FromSeconds(configuration.GetValue("Inventory:TimeoutSeconds", 3));
    }

    public async Task<InventoryReservation> ReserveAsync(Guid orderId, IReadOnlyList<OrderItemRequest> items,
        string? correlationId, CancellationToken cancellationToken)
    {
        var request = new ReserveStockRequest { OrderId = orderId.ToString() };
        request.Lines.AddRange(items.Select(i => new StockLine { ProductId = i.ProductId, Quantity = i.Quantity }));

        var headers = new Metadata();
        if (correlationId is not null)
        {
            headers.Add("x-correlation-id", correlationId);
        }

        try
        {
            var reply = await _client.ReserveStockAsync(request, headers, DateTime.UtcNow.Add(_timeout), cancellationToken);
            var lines = reply.Lines
                .Select(l => new OrderLine(l.ProductId, l.Name, l.Quantity, l.UnitPriceCents))
                .ToList();
            return new InventoryReservation(reply.Success, reply.Reason, lines);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Unavailable
                                          or StatusCode.Unauthenticated or StatusCode.PermissionDenied or StatusCode.Internal)
        {
            _logger.LogError(ex, "Serviciul de stoc nu a răspuns corect ({Status})", ex.StatusCode);
            throw new InventoryUnavailableException("Serviciul de stoc nu este disponibil momentan.", ex);
        }
    }
}
