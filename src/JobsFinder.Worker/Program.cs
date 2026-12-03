using JobsFinder.Application;
using JobsFinder.BrowserAutomation;
using JobsFinder.Infrastructure;
using JobsFinder.Worker;

// Runs DryRun cycles queued by the API (F0.4-BR1). The API applies migrations in Development; start it first.
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddApplyPreparation();
builder.Services.AddBrowserAutomation();
builder.Services.AddCycleWorker();

await builder.Build().RunAsync();
