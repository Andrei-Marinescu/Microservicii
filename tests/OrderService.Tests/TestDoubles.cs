using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderService.Data;
using OrderService.Domain;
using OrderService.Inventory;
using Shop.Shared.Messaging;

namespace OrderService.Tests;

internal static class TestData
{
    public static readonly Guid ExistingOrderId = Guid.Parse("8f5c3c4e-2d1b-4e8f-9a6b-1c2d3e4f5a6b");

    public static Order SampleOrder(Guid? id = null) => Order.Create(
        id ?? ExistingOrderId,
        "3c1f0b2a-1111-2222-3333-444455556666",
        "ana@example.com",
        "+40712345678",
        [
            new OrderLine("P-100", "Tastatură mecanică", 1, 34900),
            new OrderLine("P-200", "Mouse wireless", 2, 12900),
        ]);

    public static OrderRepository CreateRepository(string name) =>
        new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Orders"] = $"Data Source={name};Mode=Memory;Cache=Shared",
            })
            .Build());
}

/// <summary>Autentificare de test: orice antet „Bearer ...” este acceptat ca serviciu cu rolul order-reader.</summary>
internal sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "Test";

    public TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var identity = new ClaimsIdentity(
        [
            new Claim("sub", "service-account-notification-service"),
            new Claim("roles", "order-reader"),
        ], SchemeName, "sub", "roles");

        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

internal sealed class FakeInventoryGateway : IInventoryGateway
{
    public Task<InventoryReservation> ReserveAsync(Guid orderId, IReadOnlyList<OrderItemRequest> items, string? correlationId,
        CancellationToken cancellationToken) =>
        Task.FromResult(new InventoryReservation(true, string.Empty,
            items.Select(i => new OrderLine(i.ProductId, "Produs de test", i.Quantity, 1000)).ToList()));
}
