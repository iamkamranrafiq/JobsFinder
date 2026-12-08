using JobsFinder.Worker;

// Runs DryRun cycles queued by the API (F0.4-BR1). The API applies migrations in Development; start it first.
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddDryRunWorker(builder.Configuration);

await builder.Build().RunAsync();
