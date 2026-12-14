using System.Text.Json.Serialization;
using JobsFinder.Api.Auth;
using JobsFinder.Api.Endpoints;
using JobsFinder.Api.ErrorHandling;
using JobsFinder.Api.RateLimiting;
using JobsFinder.Application;
using JobsFinder.Application.Tenancy;
using JobsFinder.Infrastructure;
using JobsFinder.Infrastructure.Identity;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddApplication();
builder.Services.AddAccountHandlers();
// F1.2: the tenant comes from the signed-in user's access token. Registered before AddInfrastructure, which only adds
// its explicit (background) tenant context when the host has none.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITenantContext, ClaimsTenantContext>();
builder.Services.AddInfrastructure(builder.Configuration);

// F1.1: bearer access tokens. Every endpoint requires sign-in unless it opts out with AllowAnonymous (F1.1-BR5).
// `dotnet ef` builds this host too; it never issues tokens, so a random key is fine there.
var jwt = builder.Services.AddIdentityAuth(builder.Configuration, builder.Environment.IsDevelopment() || EF.IsDesignTime);
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = jwt.CreateValidationParameters();
        o.Events = AuthProblemDetails.CreateEvents();
    });
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

// F1.1-BR4: auth endpoints are limited per client IP. Behind a reverse proxy (the compose web container's nginx) the
// client IP comes from X-Forwarded-For, honoured only from the proxy networks in ForwardedHeaders:KnownNetworks
// (default: loopback only), so a client cannot pick its own rate-limit bucket.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    foreach (var network in builder.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [])
    {
        o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
    }
});
builder.Services.AddAuthRateLimit(builder.Configuration);

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [])
    .AllowAnyHeader()
    .AllowAnyMethod()));

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors();
// Before authentication: a refused auth request costs no token validation or database work.
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();

    // Dev convenience only; production applies migrations from the pipeline.
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

app.MapGet("/health", () => Results.Ok()).AllowAnonymous();
app.MapAuthEndpoints();
app.MapJobEndpoints();
app.MapCvEndpoints();
app.MapSourcingEndpoints();
app.MapCycleEndpoints();

await app.RunAsync();

// Exposed for WebApplicationFactory<Program> in integration tests.
public partial class Program;
