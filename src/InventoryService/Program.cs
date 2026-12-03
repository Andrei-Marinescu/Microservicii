using InventoryService;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Shop.Shared.Security;
using Shop.Shared.Web;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSimpleConsole(o =>
{
    o.IncludeScopes = true;
    o.SingleLine = true;
});

var mtls = builder.Configuration.GetSection("Mtls").Get<MtlsOptions>() ?? new MtlsOptions();
var trustedCa = Mtls.LoadCa(mtls.CaCertPath);
var serverCertificate = Mtls.LoadCertificate(mtls.CertPath, mtls.KeyPath);

builder.WebHost.ConfigureKestrel(kestrel =>
{
    // HTTP simplu, doar pentru verificarea stării serviciului.
    kestrel.ListenAnyIP(builder.Configuration.GetValue("Ports:Health", 8080), listen => listen.Protocols = HttpProtocols.Http1);

    // gRPC peste HTTPS, cu TLS reciproc: clientul trebuie să prezinte un certificat emis de autoritatea internă.
    kestrel.ListenAnyIP(builder.Configuration.GetValue("Ports:Grpc", 8443), listen =>
    {
        listen.Protocols = HttpProtocols.Http2;
        listen.UseHttps(https =>
        {
            https.ServerCertificate = serverCertificate;
            https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation = (certificate, _, _) =>
                Mtls.ValidateChain(certificate, trustedCa) && Mtls.IsAllowedClient(certificate, mtls.AllowedClients);
        });
    });
});

builder.Services.AddGrpc();
builder.Services.AddSingleton<StockStore>();
builder.Services.AddHealthChecks();

// Pe lângă mTLS, fiecare apel gRPC trebuie să aibă și un token JWT de serviciu cu rolul „inventory-client”.
builder.Services.AddKeycloakJwtAuth(builder.Configuration);
builder.Services.AddAuthorization(options =>
    options.AddPolicy("inventory-client", policy => policy.RequireAuthenticatedUser().RequireRole("inventory-client")));

var app = builder.Build();

app.UseCorrelationId();
app.UseAuthentication();
app.UseAuthorization();

app.MapGrpcService<InventoryGrpcService>().RequireAuthorization("inventory-client");
app.MapHealthChecks("/health");
app.MapGet("/", () => "Inventory Service: server gRPC (vezi protos/inventory.proto).");

app.Run();
