using System.Text.Json.Serialization;
using JobsFinder.Api.Endpoints;
using JobsFinder.Api.ErrorHandling;
using JobsFinder.Application;
using JobsFinder.Infrastructure;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [])
    .AllowAnyHeader()
    .AllowAnyMethod()));

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();

    // Dev convenience only; production applies migrations from the pipeline.
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

app.MapGet("/health", () => Results.Ok());
app.MapJobEndpoints();
app.MapCvEndpoints();
app.MapSourcingEndpoints();
app.MapCycleEndpoints();

await app.RunAsync();

// Exposed for WebApplicationFactory<Program> in integration tests.
public partial class Program;
