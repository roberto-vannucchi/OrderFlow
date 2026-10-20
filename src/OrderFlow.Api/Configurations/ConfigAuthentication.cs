using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace OrderFlow.Api.Configurations;

public static class ConfigAuthentication
{
    public static void ConfigureAuthentication(this WebApplicationBuilder builder)
    {
        var authority = builder.Configuration["Keycloak:Authority"];
        if (string.IsNullOrWhiteSpace(authority))
            throw new InvalidOperationException("Keycloak authority not set");

        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.Authority = authority;
                options.RequireHttpsMetadata = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateAudience = false
                };
            });

        builder.Services.AddAuthorization();
    }
}