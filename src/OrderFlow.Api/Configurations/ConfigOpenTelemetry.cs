using Npgsql;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace OrderFlow.Api.Configurations;

public static class ConfigOpenTelemetry
{
    public static void ConfigureOpenTelemetry(this WebApplicationBuilder builder)
    {
        var otlpEndpoint = builder.Configuration["OpenTelemetry:OtlpEndpoint"];
        if (string.IsNullOrWhiteSpace(otlpEndpoint))
            throw new InvalidOperationException("OTLP endpoint not set");

        builder.Services
            .AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("orderflow-api"))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddNpgsql()
                .AddSource("Wolverine")
                .AddOtlpExporter(options => options.Endpoint = new Uri(otlpEndpoint)));
    }
}
