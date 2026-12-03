using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using InventoryContracts;

namespace InventoryService;

/// <summary>Implementarea serverului gRPC definit în protos/inventory.proto.</summary>
public sealed class InventoryGrpcService : Inventory.InventoryBase
{
    private readonly StockStore _store;
    private readonly ILogger<InventoryGrpcService> _logger;

    public InventoryGrpcService(StockStore store, ILogger<InventoryGrpcService> logger)
    {
        _store = store;
        _logger = logger;
    }

    public override Task<ReserveStockReply> ReserveStock(ReserveStockRequest request, ServerCallContext context)
    {
        var httpContext = context.GetHttpContext();
        var callerService = httpContext.Connection.ClientCertificate?.GetNameInfo(X509NameType.SimpleName, false);
        var callerToken = httpContext.User.FindFirst("azp")?.Value ?? httpContext.User.FindFirst("client_id")?.Value;
        var correlationId = context.RequestHeaders.GetValue("x-correlation-id");

        _logger.LogInformation(
            "Rezervare stoc pentru comanda {OrderId}; certificat mTLS: {CallerService}; token: {CallerToken}; corelare: {CorrelationId}",
            request.OrderId, callerService, callerToken, correlationId);

        var result = _store.Reserve(request.OrderId, request.Lines.Select(l => (l.ProductId, l.Quantity)));

        var reply = new ReserveStockReply { Success = result.Success, Reason = result.Reason };
        reply.Lines.AddRange(result.Lines.Select(l => new ReservedLine
        {
            ProductId = l.Product.Id,
            Name = l.Product.Name,
            Quantity = l.Quantity,
            UnitPriceCents = l.Product.UnitPriceCents,
        }));

        return Task.FromResult(reply);
    }

    public override Task<ProductReply> GetProduct(GetProductRequest request, ServerCallContext context)
    {
        var product = _store.Find(request.ProductId)
                      ?? throw new RpcException(new Status(StatusCode.NotFound, $"Produsul {request.ProductId} nu există."));

        return Task.FromResult(new ProductReply
        {
            ProductId = product.Id,
            Name = product.Name,
            UnitPriceCents = product.UnitPriceCents,
            Available = product.Available,
        });
    }
}
