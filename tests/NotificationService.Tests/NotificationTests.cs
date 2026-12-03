using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NotificationService.Channels;
using NotificationService.Handlers;
using NotificationService.Orders;
using PactNet;
using PactNet.Matchers;
using Shop.Shared.Messaging;
using Shop.Shared.Security;

namespace NotificationService.Tests;

internal sealed class FakeEmailSender : IEmailSender
{
    public List<(string To, string Subject, string Body)> Sent { get; } = [];

    public Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        Sent.Add((to, subject, body));
        return Task.CompletedTask;
    }
}

internal sealed class FakeSmsSender : ISmsSender
{
    public List<(string To, string Text)> Sent { get; } = [];

    public Task SendAsync(string to, string text, CancellationToken cancellationToken)
    {
        Sent.Add((to, text));
        return Task.CompletedTask;
    }
}

internal sealed class StaticTokenSource : IAccessTokenSource
{
    public Task<string> GetTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult("token-de-test");
}

internal sealed class FakeOrderApiClient(OrderSummary? summary) : IOrderApiClient
{
    public Task<OrderSummary?> GetOrderAsync(Guid orderId, CancellationToken cancellationToken) => Task.FromResult(summary);
}

internal static class NotificationTestData
{
    public static readonly Guid OrderId = Guid.Parse("8f5c3c4e-2d1b-4e8f-9a6b-1c2d3e4f5a6b");

    public static PactConfig Config() => new()
    {
        PactDir = PactPaths.PactDir,
        DefaultJsonSettings = new JsonSerializerOptions(JsonSerializerDefaults.Web),
    };
}

[Trait("Category", "Unit")]
public sealed class MessageFormatterTests
{
    [Theory]
    [InlineData(60700, "ron", "607,00 RON")]
    [InlineData(129900, "ron", "1.299,00 RON")]
    public void Money_is_formatted_in_Romanian(long amountCents, string currency, string expected) =>
        Assert.Equal(expected, MessageFormatter.Money(amountCents, currency));

    [Fact]
    public async Task Payment_notification_sends_email_and_sms()
    {
        var email = new FakeEmailSender();
        var sms = new FakeSmsSender();
        var summary = new OrderSummary(NotificationTestData.OrderId, "Paid", "ana@example.com", "+40712345678", 60700, "ron");
        var handler = new PaymentCompletedNotificationHandler(new FakeOrderApiClient(summary), email, sms,
            NullLogger<PaymentCompletedNotificationHandler>.Instance);

        await handler.HandleAsync(new PaymentCompleted(NotificationTestData.OrderId, "pi_1", 60700, "ron", "stripe",
            DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Equal("ana@example.com", Assert.Single(email.Sent).To);
        Assert.Equal("+40712345678", Assert.Single(sms.Sent).To);
    }
}

/// <summary>
/// Notification Service ca CONSUMATOR al API-ului REST al Order Service.
/// Contractul descrie doar câmpurile citite efectiv (cititor tolerant).
/// </summary>
[Trait("Category", "PactConsumer")]
public sealed class OrderApiConsumerPactTests
{
    private readonly IPactBuilderV4 _pact;

    public OrderApiConsumerPactTests()
    {
        _pact = Pact.V4("NotificationService", "OrderService", NotificationTestData.Config()).WithHttpInteractions();
    }

    [Fact]
    public async Task Gets_an_existing_order()
    {
        _pact
            .UponReceiving("o cerere pentru o comandă existentă")
            .Given($"comanda {NotificationTestData.OrderId} există")
            .WithRequest(HttpMethod.Get, $"/api/orders/{NotificationTestData.OrderId}")
            .WithHeader("Authorization", Match.Regex("Bearer token-de-test", "^Bearer .+$"))
            .WithHeader("Accept", "application/json")
            .WillRespond()
            .WithStatus(HttpStatusCode.OK)
            .WithHeader("Content-Type", "application/json; charset=utf-8")
            .WithJsonBody(new
            {
                id = NotificationTestData.OrderId.ToString(),
                status = Match.Type("Paid"),
                customerEmail = Match.Type("ana@example.com"),
                customerPhone = Match.Type("+40712345678"),
                amountCents = Match.Integer(60700),
                currency = Match.Type("ron"),
            });

        await _pact.VerifyAsync(async context =>
        {
            var client = new OrderApiClient(new HttpClient { BaseAddress = context.MockServerUri }, new StaticTokenSource());
            var order = await client.GetOrderAsync(NotificationTestData.OrderId, CancellationToken.None);

            Assert.NotNull(order);
            Assert.Equal(NotificationTestData.OrderId, order.Id);
            Assert.Equal("ana@example.com", order.CustomerEmail);
        });
    }

    [Fact]
    public async Task Returns_null_for_a_missing_order()
    {
        var missingId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        _pact
            .UponReceiving("o cerere pentru o comandă inexistentă")
            .Given($"comanda {missingId} nu există")
            .WithRequest(HttpMethod.Get, $"/api/orders/{missingId}")
            .WithHeader("Authorization", Match.Regex("Bearer token-de-test", "^Bearer .+$"))
            .WithHeader("Accept", "application/json")
            .WillRespond()
            .WithStatus(HttpStatusCode.NotFound);

        await _pact.VerifyAsync(async context =>
        {
            var client = new OrderApiClient(new HttpClient { BaseAddress = context.MockServerUri }, new StaticTokenSource());
            Assert.Null(await client.GetOrderAsync(missingId, CancellationToken.None));
        });
    }
}

/// <summary>Notification Service ca CONSUMATOR al evenimentului OrderCreated.</summary>
[Trait("Category", "PactConsumer")]
public sealed class OrderCreatedNotificationPactTests
{
    private readonly IMessagePactBuilderV4 _pact;

    public OrderCreatedNotificationPactTests()
    {
        _pact = Pact.V4("NotificationService", "OrderService-Events", NotificationTestData.Config()).WithMessageInteractions();
    }

    [Fact]
    public async Task Order_confirmation_email_is_sent()
    {
        await _pact
            .ExpectsToReceive("un eveniment OrderCreated")
            .WithJsonContent(new
            {
                id = Match.Type("2f8e1d0c-6b1a-4f43-9a55-0f1f7e0c9b21"),
                type = "order.created",
                source = "order-service",
                time = Match.Type("2026-12-03T10:15:30+00:00"),
                correlationId = Match.Type("4bf92f3577b34da6a3ce929d0e0e4736"),
                data = new
                {
                    orderId = Match.Type(NotificationTestData.OrderId.ToString()),
                    customerEmail = Match.Type("ana@example.com"),
                    amountCents = Match.Integer(60700),
                    currency = Match.Type("ron"),
                    lines = Match.MinType(new
                    {
                        productId = Match.Type("P-100"),
                        name = Match.Type("Tastatură mecanică"),
                        quantity = Match.Integer(1),
                        unitPriceCents = Match.Integer(34900),
                    }, 1),
                },
            })
            .VerifyAsync<EventEnvelope<OrderCreated>>(async envelope =>
            {
                var email = new FakeEmailSender();
                await new OrderCreatedNotificationHandler(email).HandleAsync(envelope.Data, CancellationToken.None);

                var sent = Assert.Single(email.Sent);
                Assert.Equal(envelope.Data.CustomerEmail, sent.To);
                Assert.Contains("înregistrată", sent.Subject);
            });
    }
}

/// <summary>Notification Service ca CONSUMATOR al evenimentului PaymentCompleted.</summary>
[Trait("Category", "PactConsumer")]
public sealed class PaymentCompletedNotificationPactTests
{
    private readonly IMessagePactBuilderV4 _pact;

    public PaymentCompletedNotificationPactTests()
    {
        _pact = Pact.V4("NotificationService", "PaymentService-Events", NotificationTestData.Config()).WithMessageInteractions();
    }

    [Fact]
    public async Task Payment_confirmation_is_sent()
    {
        await _pact
            .ExpectsToReceive("un eveniment PaymentCompleted")
            .WithJsonContent(new
            {
                id = Match.Type("7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"),
                type = "payment.completed",
                source = "payment-service",
                time = Match.Type("2026-12-03T10:15:32+00:00"),
                data = new
                {
                    orderId = Match.Type(NotificationTestData.OrderId.ToString()),
                    paymentId = Match.Type("pi_3QxYzAbCdEfGhIjK"),
                    amountCents = Match.Integer(60700),
                    currency = Match.Type("ron"),
                },
            })
            .VerifyAsync<EventEnvelope<PaymentCompleted>>(async envelope =>
            {
                var email = new FakeEmailSender();
                var summary = new OrderSummary(envelope.Data.OrderId, "Paid", "ana@example.com", null, envelope.Data.AmountCents,
                    envelope.Data.Currency);
                var handler = new PaymentCompletedNotificationHandler(new FakeOrderApiClient(summary), email, new FakeSmsSender(),
                    NullLogger<PaymentCompletedNotificationHandler>.Instance);

                await handler.HandleAsync(envelope.Data, CancellationToken.None);
                Assert.Single(email.Sent);
            });
    }
}
