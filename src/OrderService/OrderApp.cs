using System.Net.Security;
using OrderService.Api;
using OrderService.Data;
using OrderService.Inventory;
using OrderService.Messaging;
using Shop.Shared.Messaging;
using Shop.Shared.Security;
using Shop.Shared.Web;

namespace OrderService;

/// <summary>
/// Configurarea serviciului de comenzi. Este separată de Program.cs pentru ca testele de contract (Pact)
/// să poată porni aceeași aplicație, cu dependențele externe înlocuite.
/// </summary>
public static class OrderApp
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

        // Baza de date proprie (SQLite) și magazinul de mesaje procesate.
        services.AddSingleton<OrderRepository>();
        services.AddSingleton<IProcessedMessageStore>(sp => sp.GetRequiredService<OrderRepository>());
        services.AddScoped<PaymentCompletedHandler>();

        // Mesagerie asincronă: outbox + destinatarul evenimentului PaymentCompleted.
        if (configuration.GetValue("Messaging:Enabled", true))
        {
            services.Configure<RabbitMqOptions>(configuration.GetSection("RabbitMq"));
            services.AddSingleton<RabbitMqConnection>();
            services.AddSingleton<IEventPublisher, RabbitMqEventPublisher>();
            services.AddHostedService<OutboxPublisher>();
            services.AddHostedService<PaymentCompletedConsumer>();
        }

        // Comunicare sincronă gRPC cu Inventory Service: mTLS + token de serviciu (client credentials).
        services.Configure<ServiceTokenOptions>(configuration.GetSection("ServiceToken"));
        services.AddHttpClient();
        services.AddSingleton<ServiceTokenProvider>();
        services.AddSingleton<IAccessTokenSource>(sp => sp.GetRequiredService<ServiceTokenProvider>());
        AddInventoryClient(services, configuration);
        services.AddTransient<IInventoryGateway, GrpcInventoryGateway>();

        // Securitate: token-uri JWT emise de Keycloak.
        services.AddKeycloakJwtAuth(configuration);
        services.AddAuthorization(options =>
        {
            options.AddPolicy(Policies.Customer, p => p.RequireAuthenticatedUser().RequireRole("customer"));
            options.AddPolicy(Policies.OrderReader, p => p.RequireAuthenticatedUser().RequireRole("customer", "order-reader"));
        });

        services.AddProblemDetails();
        services.AddHealthChecks();
        services.AddSwaggerWithKeycloak(configuration, "Order Service API",
            "Plasarea și consultarea comenzilor. Comenzile noi sunt anunțate prin evenimentul OrderCreated (vezi AsyncAPI).");

        overrideServices?.Invoke(services);

        var app = builder.Build();

        app.UseExceptionHandler();
        app.UseCorrelationId();
        app.UseSwaggerWithKeycloak();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapOrderEndpoints();
        app.MapHealthChecks("/health");
        app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

        return app;
    }

    private static void AddInventoryClient(IServiceCollection services, IConfiguration configuration)
    {
        var address = configuration["Inventory:Url"] ?? "https://inventory-service:8443";

        services
            .AddGrpcClient<InventoryContracts.Inventory.InventoryClient>(o => o.Address = new Uri(address))
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                var mtls = configuration.GetSection("Mtls").Get<MtlsOptions>() ?? new MtlsOptions();
                var trustedCa = Mtls.LoadCa(mtls.CaCertPath);

                var handler = new HttpClientHandler { ClientCertificateOptions = ClientCertificateOption.Manual };
                // Certificatul de client al serviciului de comenzi (TLS reciproc).
                handler.ClientCertificates.Add(Mtls.LoadCertificate(mtls.CertPath, mtls.KeyPath));
                // Serverul trebuie să aibă un certificat emis de autoritatea internă, pe numele corect.
                handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
                    && Mtls.ValidateChain(certificate, trustedCa);
                return handler;
            })
            .AddCallCredentials(async (_, metadata, serviceProvider) =>
            {
                var token = await serviceProvider.GetRequiredService<IAccessTokenSource>().GetTokenAsync();
                metadata.Add("Authorization", $"Bearer {token}");
            });
    }
}
