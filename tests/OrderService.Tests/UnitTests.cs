using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OrderService.Domain;
using Shop.Shared.Messaging;
using Shop.Shared.Security;

namespace OrderService.Tests;

[Trait("Category", "Unit")]
public sealed class OrderValidationTests
{
    [Fact]
    public void Valid_request_has_no_errors()
    {
        var request = new CreateOrderRequest([new OrderItemRequest("P-100", 2)], "+40712345678");
        Assert.Empty(OrderValidation.Validate(request));
    }

    [Fact]
    public void Empty_order_is_rejected()
    {
        var errors = OrderValidation.Validate(new CreateOrderRequest([], null));
        Assert.Contains("items", errors.Keys);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(OrderValidation.MaxQuantity + 1)]
    public void Invalid_quantity_is_rejected(int quantity)
    {
        var errors = OrderValidation.Validate(new CreateOrderRequest([new OrderItemRequest("P-100", quantity)], null));
        Assert.Contains("items.quantity", errors.Keys);
    }

    [Fact]
    public void Phone_must_be_in_international_format()
    {
        var errors = OrderValidation.Validate(new CreateOrderRequest([new OrderItemRequest("P-100", 1)], "0712345678"));
        Assert.Contains("customerPhone", errors.Keys);
    }
}

[Trait("Category", "Unit")]
public sealed class OrderTests
{
    [Fact]
    public void Amount_is_the_sum_of_the_lines()
    {
        var order = Order.Create(Guid.NewGuid(), "user-1", "ana@example.com", null,
        [
            new OrderLine("P-100", "Tastatură mecanică", 1, 34900),
            new OrderLine("P-200", "Mouse wireless", 2, 12900),
        ]);

        Assert.Equal(60700, order.AmountCents);
        Assert.Equal(OrderStatus.PendingPayment, order.Status);
        Assert.Equal(60700, order.ToOrderCreated().AmountCents);
    }
}

[Trait("Category", "Unit")]
public sealed class KeycloakRolesTests
{
    [Fact]
    public void Realm_roles_are_copied_into_role_claims()
    {
        var identity = new ClaimsIdentity(
            [new Claim("realm_access", """{"roles":["customer","offline_access"]}""", "JSON")],
            "Bearer", "preferred_username", KeycloakAuth.RoleClaimType);
        var principal = new ClaimsPrincipal(identity);

        KeycloakAuth.AddRealmRoles(principal);

        Assert.True(principal.IsInRole("customer"));
        Assert.False(principal.IsInRole("order-reader"));
    }
}

[Trait("Category", "Unit")]
public sealed class MtlsTests
{
    [Fact]
    public void Certificate_issued_by_the_internal_CA_is_trusted()
    {
        using var ca = CreateCa("CN=Shop Internal CA");
        using var client = CreateLeaf(ca, "CN=order-service");

        Assert.True(Mtls.ValidateChain(client, ca));
        Assert.True(Mtls.IsAllowedClient(client, ["order-service"]));
        Assert.False(Mtls.IsAllowedClient(client, ["payment-service"]));
    }

    [Fact]
    public void Certificate_issued_by_another_CA_is_rejected()
    {
        using var trustedCa = CreateCa("CN=Shop Internal CA");
        using var otherCa = CreateCa("CN=Alta autoritate");
        using var client = CreateLeaf(otherCa, "CN=order-service");

        Assert.False(Mtls.ValidateChain(client, trustedCa));
        Assert.False(Mtls.ValidateChain(null, trustedCa));
    }

    private static X509Certificate2 CreateCa(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 CreateLeaf(X509Certificate2 issuer, string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        return request.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), [1, 2, 3, 4]);
    }
}
