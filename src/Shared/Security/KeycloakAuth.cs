using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Shop.Shared.Security;

/// <summary>
/// Validarea token-urilor JWT emise de Keycloak. Fiecare serviciu verifică local semnătura (cu cheile publice
/// ale realm-ului), emitentul, destinatarul (audience) și expirarea, fără să apeleze Keycloak la fiecare cerere.
/// </summary>
public static class KeycloakAuth
{
    /// <summary>Tipul de claim folosit pentru roluri după transformare.</summary>
    public const string RoleClaimType = "roles";

    public static IServiceCollection AddKeycloakJwtAuth(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Keycloak");

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                // Adresa internă (din rețeaua Docker) de la care se descarcă metadatele și cheile publice.
                options.Authority = section["Authority"];
                options.RequireHttpsMetadata = section.GetValue("RequireHttpsMetadata", false);
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    // Emitentul public (din browser), diferit de adresa internă a containerului.
                    ValidIssuers = section.GetSection("ValidIssuers").Get<string[]>(),
                    ValidateAudience = true,
                    ValidAudience = section["Audience"],
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = "preferred_username",
                    RoleClaimType = RoleClaimType,
                };
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        AddRealmRoles(context.Principal);
                        return Task.CompletedTask;
                    },
                };
            });

        return services;
    }

    /// <summary>
    /// Keycloak pune rolurile de realm în claim-ul „realm_access”: {"roles": [...]}.
    /// Le copiem în claim-uri simple „roles”, ca să funcționeze RequireRole și IsInRole.
    /// </summary>
    public static void AddRealmRoles(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not ClaimsIdentity identity)
        {
            return;
        }

        var realmAccess = identity.FindFirst("realm_access")?.Value;
        if (string.IsNullOrWhiteSpace(realmAccess))
        {
            return;
        }

        using var document = JsonDocument.Parse(realmAccess);
        if (!document.RootElement.TryGetProperty("roles", out var roles) || roles.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var role in roles.EnumerateArray())
        {
            var value = role.GetString();
            if (!string.IsNullOrEmpty(value) && !identity.HasClaim(RoleClaimType, value))
            {
                identity.AddClaim(new Claim(RoleClaimType, value));
            }
        }
    }
}
