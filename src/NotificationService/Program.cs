using NotificationService.Channels;
using NotificationService.Handlers;
using NotificationService.Orders;
using Shop.Shared.Messaging;
using Shop.Shared.Security;
using Shop.Shared.Web;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSimpleConsole(o =>
{
    o.IncludeScopes = true;
    o.SingleLine = true;
});

var services = builder.Services;
var configuration = builder.Configuration;

// Mesagerie: două cozi proprii, pentru OrderCreated și PaymentCompleted.
services.Configure<RabbitMqOptions>(configuration.GetSection("RabbitMq"));
services.AddSingleton<RabbitMqConnection>();
services.AddSingleton<IProcessedMessageStore, InMemoryProcessedMessageStore>();
services.AddHostedService<OrderCreatedNotificationConsumer>();
services.AddHostedService<PaymentCompletedNotificationConsumer>();
services.AddScoped<OrderCreatedNotificationHandler>();
services.AddScoped<PaymentCompletedNotificationHandler>();

// Canale de notificare: email prin SMTP; SMS în jurnal sau prin Twilio, dacă este configurat.
services.AddSingleton(configuration.GetSection("Smtp").Get<SmtpOptions>() ?? new SmtpOptions());
services.AddSingleton<IEmailSender, SmtpEmailSender>();
var twilio = configuration.GetSection("Twilio").Get<TwilioOptions>() ?? new TwilioOptions();
services.AddSingleton(twilio);
if (twilio.IsConfigured)
{
    services.AddHttpClient<ISmsSender, TwilioSmsSender>();
}
else
{
    services.AddSingleton<ISmsSender, LogSmsSender>();
}

// Apelul REST către Order Service, cu token de serviciu obținut prin client credentials.
services.Configure<ServiceTokenOptions>(configuration.GetSection("ServiceToken"));
services.AddSingleton<ServiceTokenProvider>();
services.AddSingleton<IAccessTokenSource>(sp => sp.GetRequiredService<ServiceTokenProvider>());
services.AddHttpClient<IOrderApiClient, OrderApiClient>(client =>
{
    client.BaseAddress = new Uri(configuration["OrderService:Url"] ?? "http://order-service:8080");
    client.Timeout = TimeSpan.FromSeconds(5);
});

services.AddHealthChecks();

var app = builder.Build();
app.UseCorrelationId();
app.MapHealthChecks("/health");
app.MapGet("/", () => "Notification Service: trimite email și SMS la evenimentele OrderCreated și PaymentCompleted.");
app.Run();
