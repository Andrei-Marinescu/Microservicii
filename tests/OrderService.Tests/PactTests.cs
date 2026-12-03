using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OrderService.Data;
using OrderService.Domain;
using OrderService.Inventory;
using OrderService.Messaging;
using PactNet;
using PactNet.Matchers;
using PactNet.Verifier;
using Shop.Shared.Messaging;

namespace OrderService.Tests;

/// <summary>
/// Order Service ca CONSUMATOR al evenimentului PaymentCompleted (furnizor: PaymentService-Events).
/// Testul descrie ce așteaptă Order Service de la mesaj și generează fișierul de contract.
/// </summary>
[Trait("Category", "PactConsumer")]
public sealed class PaymentCompletedConsumerPactTests
{
    private readonly IMessagePactBuilderV4 _pact;

    public PaymentCompletedConsumerPactTests()
    {
        var config = new PactConfig
        {
            PactDir = PactPaths.PactDir,
            DefaultJsonSettings = new JsonSerializerOptions(JsonSerializerDefaults.Web),
        };
        _pact = Pact.V4("OrderService", "PaymentService-Events", config).WithMessageInteractions();
    }

    [Fact]
    public async Task Order_is_marked_as_paid_when_PaymentCompleted_arrives()
    {
        await _pact
            .ExpectsToReceive("un eveniment PaymentCompleted")
            .WithJsonContent(new
            {
                id = Match.Type("7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"),
                type = "payment.completed",
                source = "payment-service",
                time = Match.Type("2026-12-03T10:15:32+00:00"),
                correlationId = Match.Type("4bf92f3577b34da6a3ce929d0e0e4736"),
                data = new
                {
                    orderId = Match.Type(TestData.ExistingOrderId.ToString()),
                    paymentId = Match.Type("pi_3QxYzAbCdEfGhIjK"),
                    amountCents = Match.Integer(60700),
                    currency = Match.Type("ron"),
                    provider = Match.Type("stripe"),
                    completedAt = Match.Type("2026-12-03T10:15:32+00:00"),
                },
            })
            .VerifyAsync<EventEnvelope<PaymentCompleted>>(async envelope =>
            {
                using var repository = TestData.CreateRepository("pact-consumer-" + Guid.NewGuid().ToString("N"));
                var order = TestData.SampleOrder(envelope.Data.OrderId);
                await repository.SaveWithOutboxAsync(order, OrderEvents.CreateOrderCreated(order, null), CancellationToken.None);

                var handler = new PaymentCompletedHandler(repository, NullLogger<PaymentCompletedHandler>.Instance);
                await handler.HandleAsync(envelope.Data, CancellationToken.None);

                var saved = await repository.GetAsync(envelope.Data.OrderId, CancellationToken.None);
                Assert.Equal(OrderStatus.Paid, saved!.Status);
                Assert.Equal(envelope.Data.PaymentId, saved.PaymentId);
            });
    }
}

/// <summary>
/// Order Service ca FURNIZOR al evenimentului OrderCreated: evenimentul produs de codul real
/// trebuie să respecte contractele tuturor consumatorilor (Payment Service și Notification Service).
/// </summary>
[Trait("Category", "PactProvider")]
public sealed class OrderEventsProviderPactTests
{
    [Fact]
    public void OrderCreated_honours_all_consumer_contracts()
    {
        var files = PactPaths.PactFilesFor("OrderService-Events");
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            using var verifier = new PactVerifier("OrderService-Events", new PactVerifierConfig());
            verifier
                .WithMessages(scenarios =>
                {
                    scenarios.Add("un eveniment OrderCreated",
                        () => OrderEvents.CreateOrderCreated(TestData.SampleOrder(), "4bf92f3577b34da6a3ce929d0e0e4736"));
                }, JsonDefaults.Options)
                .WithFileSource(file)
                .Verify();
        }
    }
}

/// <summary>
/// Order Service ca FURNIZOR al API-ului REST: pornește aplicația reală (cu baza de date în memorie și
/// autentificare de test) și rulează cererile din contractul scris de Notification Service.
/// </summary>
[Trait("Category", "PactProvider")]
public sealed class OrderApiProviderPactTests : IAsyncLifetime
{
    private const string BaseUrl = "http://127.0.0.1:9223";
    private WebApplication? _app;

    public async Task InitializeAsync()
    {
        _app = OrderApp.Build([],
            builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Orders"] = "Data Source=pact-provider;Mode=Memory;Cache=Shared",
                ["Messaging:Enabled"] = "false",
            }),
            services =>
            {
                services.AddAuthentication(options =>
                    {
                        options.DefaultScheme = TestAuthHandler.SchemeName;
                        options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                        options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.AddTransient<IInventoryGateway, FakeInventoryGateway>();
            });

        _app.Urls.Clear();
        _app.Urls.Add(BaseUrl);

        // Pregătirea stărilor cerute de contract („comanda ... există”).
        _app.MapPost("/provider-states", async (ProviderState state, OrderRepository repository) =>
        {
            if (state.Action != "teardown" && state.State.Contains("există", StringComparison.Ordinal)
                && !state.State.Contains("nu există", StringComparison.Ordinal)
                && await repository.GetAsync(TestData.ExistingOrderId, CancellationToken.None) is null)
            {
                var order = TestData.SampleOrder();
                await repository.SaveWithOutboxAsync(order, OrderEvents.CreateOrderCreated(order, null), CancellationToken.None);
            }

            return Results.Ok();
        });

        await _app.StartAsync();
    }

    [Fact]
    public void Order_API_honours_the_NotificationService_contract()
    {
        var file = PactPaths.PactFile("NotificationService", "OrderService");
        Assert.True(file.Exists, $"Lipsește contractul {file.FullName}; rulați întâi testele de consumator.");

        using var verifier = new PactVerifier("OrderService", new PactVerifierConfig());
        verifier
            .WithHttpEndpoint(new Uri(BaseUrl))
            .WithFileSource(file)
            .WithProviderStateUrl(new Uri($"{BaseUrl}/provider-states"))
            .Verify();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}

/// <summary>Corpul cererii trimise de verificatorul Pact pentru pregătirea unei stări.</summary>
public sealed record ProviderState(string State, string? Action, JsonElement? Params);
