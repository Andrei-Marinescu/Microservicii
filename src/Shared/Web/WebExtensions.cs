using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi.Models;

namespace Shop.Shared.Web;

/// <summary>Identificatorul de corelare: un cod comun pentru toate apelurile și mesajele unei cereri.</summary>
public static class Correlation
{
    public const string HeaderName = "X-Correlation-Id";

    public static IApplicationBuilder UseCorrelationId(this IApplicationBuilder app) =>
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            var correlationId = context.Request.Headers[HeaderName].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(correlationId))
            {
                correlationId = Guid.NewGuid().ToString("N");
            }

            context.Items[HeaderName] = correlationId;
            context.Response.Headers[HeaderName] = correlationId;

            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Correlation");
            using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
            {
                await next(context);
            }
        });

    public static string? GetCorrelationId(this HttpContext context) => context.Items[HeaderName] as string;
}

/// <summary>Documentația OpenAPI (Swagger) cu autentificare prin Keycloak (cod de autorizare + PKCE).</summary>
public static class SwaggerExtensions
{
    public const string SwaggerClientId = "swagger-ui";

    public static IServiceCollection AddSwaggerWithKeycloak(this IServiceCollection services, IConfiguration configuration,
        string title, string description)
    {
        var publicAuthority = configuration["Keycloak:PublicAuthority"] ?? "http://localhost:8080/realms/shop";

        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo { Title = title, Version = "v1", Description = description });
            options.AddSecurityDefinition("oauth2", new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.OAuth2,
                Description = "Autentificare prin Keycloak (OAuth 2.0, cod de autorizare + PKCE).",
                Flows = new OpenApiOAuthFlows
                {
                    AuthorizationCode = new OpenApiOAuthFlow
                    {
                        AuthorizationUrl = new Uri($"{publicAuthority}/protocol/openid-connect/auth"),
                        TokenUrl = new Uri($"{publicAuthority}/protocol/openid-connect/token"),
                        Scopes = new Dictionary<string, string>
                        {
                            ["openid"] = "OpenID Connect",
                            ["email"] = "Adresa de email",
                        },
                    },
                },
            });
            options.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                [new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "oauth2" },
                }] = new List<string> { "openid" },
            });
        });

        return services;
    }

    public static WebApplication UseSwaggerWithKeycloak(this WebApplication app)
    {
        app.UseSwagger();
        app.UseSwaggerUI(options =>
        {
            options.OAuthClientId(SwaggerClientId);
            options.OAuthUsePkce();
            options.OAuthScopes("openid", "email");
        });
        return app;
    }
}
