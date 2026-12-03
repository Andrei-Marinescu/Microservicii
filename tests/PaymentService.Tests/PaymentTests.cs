using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PactNet;
using PactNet.Matchers;
using PactNet.Verifier;
using PaymentService.Payments;
using Shop.Shared.Messaging;

namespace PaymentService.Tests;

/// <summary>Publicator de test: reține mesajele în loc să le trimită în RabbitMQ.</summary>
internal sealed class CapturingPublisher : IEventPublisher
{
    public List<EventEnvelope<PaymentCompleted>> Published { get; } = [];

    public Task PublishAsync(string routingKey, string messageId, string type, ReadOnlyMemory<byte> body, string? correlationId,
        CancellationToken cancellationToken = default)
    {
        Published.Add(JsonSerializer.Deserialize<EventEnvelope<PaymentCompleted>>(body.Span, JsonDefaults.Options)!);
        return Task.CompletedTask;
    }
}

internal static class PaymentTestData
{
    public static readonly Guid OrderId = Guid.Parse("8f5c3c4e-2d1b-4e8f-9a6b-1c2d3e4f5a6b");

    public static (OrderCreatedHandler Handler, CapturingPublisher Publisher, PaymentStore Store) CreateHandler()
    {
        var store = new PaymentStore();
        var publisher = new CapturingPublisher();
        var completion = new PaymentCompletionService(store, publisher, NullLogger<PaymentCompletionService>.Instance);
        var handler = new OrderCreatedHandler(new SimulatedPaymentGateway(), store, completion,
            NullLogger<OrderCreatedHandler>.Instance);
        return (handler, publisher, store);
    }

    public static EventEnvelope<OrderCreated> SampleOrderCreated() => EventEnvelope.Create(EventTypes.OrderCreated, "order-service",
        new OrderCreated(OrderId, "user-1", "ana@example.com", "+40712345678", 60700, "ron",
            [new OrderLine("P-100", "Tastatură mecanică", 1, 34900), new OrderLine("P-200", "Mouse wireless", 2, 12900)],
            DateTimeOffset.UtcNow), "corelare-1");
}

[Trait("Category", "Unit")]
public sealed class OrderCreatedHandlerTests
{
    [Fact]
    public async Task Payment_is_charged_and_announced_once_even_if_the_message_is_repeated()
    {
        var (handler, publisher, store) = PaymentTestData.CreateHandler();
        var message = PaymentTestData.SampleOrderCreated();

        await handler.HandleAsync(message, CancellationToken.None);
        await handler.HandleAsync(message, CancellationToken.None);

        var published = Assert.Single(publisher.Published);
        Assert.Equal(PaymentTestData.OrderId, published.Data.OrderId);
        Assert.Equal(60700, published.Data.AmountCents);
        Assert.Equal("corelare-1", published.CorrelationId);
        Assert.Equal(PaymentState.Succeeded, store.Find(PaymentTestData.OrderId)!.State);
    }
}

[Trait("Category", "Unit")]
public sealed class StripeWebhookHandlerTests
{
    private const string Secret = "whsec_test_secret";

    private static string EventJson(string eventId) => $$"""
        {
          "id": "{{eventId}}",
          "object": "event",
          "api_version": "2024-06-20",
          "created": 1764756000,
          "livemode": false,
          "pending_webhooks": 1,
          "request": { "id": null, "idempotency_key": null },
          "type": "payment_intent.succeeded",
          "data": {
            "object": {
              "id": "pi_test_123",
              "object": "payment_intent",
              "amount": 60700,
              "currency": "ron",
              "status": "succeeded",
              "metadata": { "orderId": "{{PaymentTestData.OrderId}}" }
            }
          }
        }
        """;

    /// <summary>Semnătura calculată exact ca la Stripe: HMAC-SHA256 peste „timestamp.corp”.</summary>
    private static string Sign(string json, string secret, long timestamp)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestamp}.{json}"))).ToLowerInvariant();
        return $"t={timestamp},v1={signature}";
    }

    private static (StripeWebhookHandler Handler, CapturingPublisher Publisher) CreateHandler()
    {
        var store = new PaymentStore();
        var publisher = new CapturingPublisher();
        var completion = new PaymentCompletionService(store, publisher, NullLogger<PaymentCompletionService>.Instance);
        var handler = new StripeWebhookHandler(new StripeOptions { WebhookSecret = Secret }, new InMemoryProcessedMessageStore(),
            store, completion, NullLogger<StripeWebhookHandler>.Instance);
        return (handler, publisher);
    }

    [Fact]
    public async Task Valid_signature_confirms_the_payment()
    {
        var (handler, publisher) = CreateHandler();
        var json = EventJson("evt_1");

        var result = await handler.HandleAsync(json, Sign(json, Secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), CancellationToken.None);

        Assert.Equal(WebhookResult.Processed, result);
        var published = Assert.Single(publisher.Published);
        Assert.Equal("pi_test_123", published.Data.PaymentId);
        Assert.Equal("stripe", published.Data.Provider);
    }

    [Fact]
    public async Task Wrong_secret_is_rejected()
    {
        var (handler, publisher) = CreateHandler();
        var json = EventJson("evt_2");

        var result = await handler.HandleAsync(json, Sign(json, "whsec_alt_secret", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            CancellationToken.None);

        Assert.Equal(WebhookResult.InvalidSignature, result);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task Old_timestamp_is_rejected_to_prevent_replay()
    {
        var (handler, _) = CreateHandler();
        var json = EventJson("evt_3");
        var oneHourAgo = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();

        Assert.Equal(WebhookResult.InvalidSignature, await handler.HandleAsync(json, Sign(json, Secret, oneHourAgo), CancellationToken.None));
    }

    [Fact]
    public async Task Repeated_event_is_processed_only_once()
    {
        var (handler, publisher) = CreateHandler();
        var json = EventJson("evt_4");
        var signature = Sign(json, Secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        Assert.Equal(WebhookResult.Processed, await handler.HandleAsync(json, signature, CancellationToken.None));
        Assert.Equal(WebhookResult.Duplicate, await handler.HandleAsync(json, signature, CancellationToken.None));
        Assert.Single(publisher.Published);
    }
}

/// <summary>Payment Service ca CONSUMATOR al evenimentului OrderCreated.</summary>
[Trait("Category", "PactConsumer")]
public sealed class OrderCreatedConsumerPactTests
{
    private readonly IMessagePactBuilderV4 _pact;

    public OrderCreatedConsumerPactTests()
    {
        var config = new PactConfig
        {
            PactDir = PactPaths.PactDir,
            DefaultJsonSettings = new JsonSerializerOptions(JsonSerializerDefaults.Web),
        };
        _pact = Pact.V4("PaymentService", "OrderService-Events", config).WithMessageInteractions();
    }

    [Fact]
    public async Task Payment_is_charged_for_a_new_order()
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
                    orderId = Match.Type(PaymentTestData.OrderId.ToString()),
                    customerEmail = Match.Type("ana@example.com"),
                    amountCents = Match.Integer(60700),
                    currency = Match.Type("ron"),
                },
            })
            .VerifyAsync<EventEnvelope<OrderCreated>>(async envelope =>
            {
                var (handler, publisher, _) = PaymentTestData.CreateHandler();
                await handler.HandleAsync(envelope, CancellationToken.None);

                var published = Assert.Single(publisher.Published);
                Assert.Equal(envelope.Data.OrderId, published.Data.OrderId);
                Assert.Equal(envelope.Data.AmountCents, published.Data.AmountCents);
            });
    }
}

/// <summary>Payment Service ca FURNIZOR al evenimentului PaymentCompleted (consumatori: Order și Notification).</summary>
[Trait("Category", "PactProvider")]
public sealed class PaymentEventsProviderPactTests
{
    [Fact]
    public void PaymentCompleted_honours_all_consumer_contracts()
    {
        var files = PactPaths.PactFilesFor("PaymentService-Events");
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            using var verifier = new PactVerifier("PaymentService-Events", new PactVerifierConfig());
            verifier
                .WithMessages(scenarios =>
                {
                    scenarios.Add("un eveniment PaymentCompleted",
                        () => PaymentEvents.CreatePaymentCompleted(PaymentTestData.OrderId, "pi_3QxYzAbCdEfGhIjK", 60700, "ron",
                            "stripe", "4bf92f3577b34da6a3ce929d0e0e4736"));
                }, JsonDefaults.Options)
                .WithFileSource(file)
                .Verify();
        }
    }
}
