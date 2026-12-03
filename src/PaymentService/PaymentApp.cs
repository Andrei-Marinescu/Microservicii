using PaymentService.Payments;
using Shop.Shared.Messaging;
using Shop.Shared.Security;
using Shop.Shared.Web;

namespace PaymentService;

public sealed record PaymentDto(Guid OrderId, string PaymentId, string Provider, long AmountCents, string Currency,
    string State, DateTimeOffset UpdatedAt);

/// <summary>Configurarea serviciului de plăți (separată de Program.cs pentru teste).</summary>
public static class PaymentApp
{
    public static WebApplication Build(string[] args,
        Action<WebApplicationBuilder>? configureBuilder = null,
        Action<IServiceCollection>? overrideServices = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configureBuilder?.Invoke(builder);

        builder.Logging.AddSimpleConsole(o =>
        {
            o.IncludeScopes = true;
            o.SingleLine = true;
        });

        var services = builder.Services;
        var configuration = builder.Configuration;

        var stripe = configuration.GetSection("Stripe").Get<StripeOptions>() ?? new StripeOptions();
        services.AddSingleton(stripe);
        if (stripe.IsConfigured)
        {
            services.AddSingleton<IPaymentGateway, StripePaymentGateway>();
        }
        else
        {
            services.AddSingleton<IPaymentGateway, SimulatedPaymentGateway>();
        }

        services.AddSingleton<PaymentStore>();
        services.AddSingleton<IProcessedMessageStore, InMemoryProcessedMessageStore>();
        services.AddSingleton<PaymentCompletionService>();
        services.AddScoped<OrderCreatedHandler>();
        services.AddScoped<StripeWebhookHandler>();

        if (configuration.GetValue("Messaging:Enabled", true))
        {
            services.Configure<RabbitMqOptions>(configuration.GetSection("RabbitMq"));
            services.AddSingleton<RabbitMqConnection>();
            services.AddSingleton<IEventPublisher, RabbitMqEventPublisher>();
            services.AddHostedService<OrderCreatedConsumer>();
        }

        services.AddKeycloakJwtAuth(configuration);
        services.AddAuthorization(options =>
            options.AddPolicy("payment-reader", p => p.RequireAuthenticatedUser().RequireRole("customer", "order-reader")));

        services.AddProblemDetails();
        services.AddHealthChecks();
        services.AddSwaggerWithKeycloak(configuration, "Payment Service API",
            "Plăți prin Stripe (mediul de test) și webhook-ul Stripe. Plățile confirmate sunt anunțate prin evenimentul PaymentCompleted.");

        overrideServices?.Invoke(services);

        var app = builder.Build();

        app.UseExceptionHandler();
        app.UseCorrelationId();
        app.UseSwaggerWithKeycloak();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapGet("/api/payments/{orderId:guid}", (Guid orderId, PaymentStore store) =>
            {
                var payment = store.Find(orderId);
                return payment is null
                    ? Results.Problem(detail: $"Nu există o plată pentru comanda {orderId}.", statusCode: StatusCodes.Status404NotFound)
                    : Results.Ok(new PaymentDto(payment.OrderId, payment.PaymentId, payment.Provider, payment.AmountCents,
                        payment.Currency, payment.State.ToString(), payment.UpdatedAt));
            })
            .RequireAuthorization("payment-reader")
            .WithTags("Plăți")
            .WithName("GetPayment")
            .WithSummary("Starea plății pentru o comandă")
            .Produces<PaymentDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapGet("/api/payments/mode", (IPaymentGateway gateway) => Results.Ok(new { mode = gateway.Name }))
            .AllowAnonymous()
            .WithTags("Plăți")
            .WithName("GetPaymentMode")
            .WithSummary("Modul de plată activ: stripe (sandbox) sau simulated");

        app.MapPost("/webhooks/stripe", async (HttpRequest request, StripeWebhookHandler handler, CancellationToken ct) =>
            {
                using var reader = new StreamReader(request.Body);
                var json = await reader.ReadToEndAsync(ct);
                var signature = request.Headers["Stripe-Signature"].ToString();

                var result = await handler.HandleAsync(json, signature, ct);
                // Se răspunde imediat cu 2xx; altfel Stripe consideră livrarea eșuată și reîncearcă.
                return result == WebhookResult.InvalidSignature
                    ? Results.Problem(detail: "Semnătură invalidă.", statusCode: StatusCodes.Status400BadRequest)
                    : Results.Ok(new { result = result.ToString() });
            })
            .AllowAnonymous()
            .WithTags("Webhook")
            .WithName("StripeWebhook")
            .WithSummary("Primește evenimentele Stripe (semnate HMAC-SHA256 în antetul Stripe-Signature)");

        app.MapHealthChecks("/health");
        app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

        return app;
    }
}
