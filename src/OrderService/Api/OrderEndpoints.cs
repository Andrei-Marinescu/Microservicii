using System.Security.Claims;
using OrderService.Data;
using OrderService.Domain;
using OrderService.Inventory;
using OrderService.Messaging;
using Shop.Shared.Web;

namespace OrderService.Api;

public static class Policies
{
    /// <summary>Utilizator cu rolul „customer” (clientul magazinului).</summary>
    public const string Customer = "customer";

    /// <summary>Clientul care deține comanda sau un serviciu cu rolul „order-reader”.</summary>
    public const string OrderReader = "order-reader";
}

/// <summary>Interfața REST a serviciului de comenzi.</summary>
public static class OrderEndpoints
{
    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var orders = app.MapGroup("/api/orders").WithTags("Comenzi");

        orders.MapPost("/", CreateOrderAsync)
            .RequireAuthorization(Policies.Customer)
            .WithName("CreateOrder")
            .WithSummary("Plasează o comandă")
            .WithDescription("Rezervă stocul prin gRPC (mTLS + JWT de serviciu), salvează comanda și evenimentul OrderCreated în aceeași tranzacție (outbox).")
            .Produces<OrderDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        orders.MapGet("/{id:guid}", GetOrderAsync)
            .RequireAuthorization(Policies.OrderReader)
            .WithName("GetOrder")
            .WithSummary("Detaliile unei comenzi")
            .WithDescription("Accesibil proprietarului comenzii și serviciilor cu rolul order-reader (de exemplu Notification Service).")
            .Produces<OrderDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        orders.MapGet("/", ListMyOrdersAsync)
            .RequireAuthorization(Policies.Customer)
            .WithName("ListMyOrders")
            .WithSummary("Comenzile utilizatorului autentificat")
            .Produces<IReadOnlyList<OrderDto>>();

        return app;
    }

    private static async Task<IResult> CreateOrderAsync(CreateOrderRequest request, ClaimsPrincipal user, HttpContext http,
        IInventoryGateway inventory, OrderRepository repository, CancellationToken cancellationToken)
    {
        var errors = OrderValidation.Validate(request);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var customerId = user.FindFirst("sub")?.Value;
        var email = user.FindFirst("email")?.Value;
        if (string.IsNullOrEmpty(customerId) || string.IsNullOrEmpty(email))
        {
            return Results.Problem(detail: "Token-ul nu conține identificatorul sau adresa de email a utilizatorului.",
                statusCode: StatusCodes.Status400BadRequest, title: "Token incomplet");
        }

        var orderId = Guid.NewGuid();
        InventoryReservation reservation;
        try
        {
            reservation = await inventory.ReserveAsync(orderId, request.Items!, http.GetCorrelationId(), cancellationToken);
        }
        catch (InventoryUnavailableException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Serviciu indisponibil");
        }

        if (!reservation.Success)
        {
            return Results.Problem(detail: reservation.Reason, statusCode: StatusCodes.Status409Conflict,
                title: "Stoc indisponibil");
        }

        var order = Order.Create(orderId, customerId, email, request.CustomerPhone, reservation.Lines);
        var orderCreated = OrderEvents.CreateOrderCreated(order, http.GetCorrelationId());
        await repository.SaveWithOutboxAsync(order, orderCreated, cancellationToken);

        return Results.Created($"/api/orders/{order.Id}", OrderDto.From(order));
    }

    private static async Task<IResult> GetOrderAsync(Guid id, ClaimsPrincipal user, OrderRepository repository,
        CancellationToken cancellationToken)
    {
        var order = await repository.GetAsync(id, cancellationToken);
        if (order is null)
        {
            return Results.Problem(detail: $"Comanda {id} nu există.", statusCode: StatusCodes.Status404NotFound,
                title: "Comandă inexistentă");
        }

        var isOwner = order.CustomerId == user.FindFirst("sub")?.Value;
        if (!isOwner && !user.IsInRole("order-reader"))
        {
            return Results.Forbid();
        }

        return Results.Ok(OrderDto.From(order));
    }

    private static async Task<IResult> ListMyOrdersAsync(ClaimsPrincipal user, OrderRepository repository,
        CancellationToken cancellationToken)
    {
        var customerId = user.FindFirst("sub")?.Value ?? string.Empty;
        var orders = await repository.ListByCustomerAsync(customerId, cancellationToken);
        return Results.Ok(orders.Select(OrderDto.From).ToList());
    }
}
