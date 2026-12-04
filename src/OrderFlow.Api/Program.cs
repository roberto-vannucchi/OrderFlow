using Microsoft.EntityFrameworkCore;
using Mapster;
using Scalar.AspNetCore;
using OrderFlow.Api.Configurations;
using OrderFlow.Api.Middlewares;
using OrderFlow.Application.Commands;
using OrderFlow.Infrastructure.Persistence;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.ConfigureRabbitMq();
builder.ConfigureSerilog();
builder.ConfigureOpenTelemetry();

TypeAdapterConfig.GlobalSettings.Scan(typeof(CreateOrderCommand).Assembly);

builder.Services.AddOpenApi();

builder.Services.AddDbContext<OrderFlowDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("OrderFlowDb"))
);

builder.Services.AddStackExchangeRedisCache(options =>
{
    options.Configuration = builder.Configuration.GetConnectionString("Redis");
});

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();
builder.ConfigureAuthentication();

var app = builder.Build();

app.UseCorrelationIdMiddleware();
app.UseSerilogRequestLogging();
app.UseExceptionHandler();


// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();   
}

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapApisRoutes();


app.Run();
