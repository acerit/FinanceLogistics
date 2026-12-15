using FinanceLogistics.Application.Imports;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.FinanceSources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using FinanceLogistics.Infrastructure.LogisticsNk;
using FinanceLogistics.Worker;

if (Environment.Version < new Version(10, 0, 16))
    throw new InvalidOperationException("Update to .NET runtime 10.0.16 or newer before starting FinanceLogistics.");
var builder = WindowsServiceHelpers.IsWindowsService()
    ? Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory })
    : Host.CreateApplicationBuilder(args);
if (builder.Environment.IsEnvironment("UAT"))
{
    builder.Configuration.AddJsonFile(ServerUatGuard.ConfigurationFile("Worker"), optional: false, reloadOnChange: false);
    builder.Services.AddWindowsService(options => options.ServiceName = "FinanceLogisticsWorker_UAT");
}
else if (WindowsServiceHelpers.IsWindowsService())
    throw new InvalidOperationException("WINDOWS_SERVICE_REQUIRES_UAT");
if (builder.Environment.IsDevelopment()) builder.Configuration.AddUserSecrets<Program>(optional: true);
var connection = builder.Configuration.GetConnectionString("FinanceLogistics")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:FinanceLogistics. Start the DEV worker with DOTNET_ENVIRONMENT=Development.");
var storage = builder.Configuration["PoImport:StorageRoot"]
    ?? throw new InvalidOperationException("Missing PoImport:StorageRoot. API and Worker must use the SAME private directory.");
var serverUat = ServerUatGuard.Create(builder.Environment.EnvironmentName, key => builder.Configuration[key], connection, storage);
if (serverUat is not null)
{
    await using (var probe = await new PoDatabase(connection, serverUat).OpenAsync(CancellationToken.None)) { }
    if (!builder.Configuration.GetValue<bool>("ServerUat:WorkerEnabled"))
    {
        // Acceptance mode: Service Control Manager lifetime only; no queue consumers registered.
        // No automatic activation or hot reload. Stop/restart only this service after approval.
        using var idle = builder.Build();
        idle.Services.GetRequiredService<ILoggerFactory>().CreateLogger("FinanceLogisticsWorker")
            .LogInformation("SERVER_UAT_WORKER_IDLE_NO_QUEUE_CONSUMERS");
        await idle.RunAsync();
        return;
    }
    if (!serverUat.WritesEnabled) throw new InvalidOperationException("SERVER_UAT_WORKER_LOCKED");
}
builder.Services.AddPoImports(connection, storage, serverUat);
builder.Services.AddFinanceSourceImports();
builder.Services.AddHostedService<FinanceLogistics.Worker.FinanceSourceQueueWorker>();
builder.Services.AddHostedService<PoQueueWorker>();
builder.Services.AddNkSourceImports();
builder.Services.AddHostedService<NkSourceQueueWorker>();
FinanceLogistics.Infrastructure.LogisticsTrade.TradeSourceRegistration.AddTradeSourceImports(builder.Services);
builder.Services.AddHostedService<FinanceLogistics.Worker.TradeSourceQueueWorker>();
await builder.Build().RunAsync();

internal sealed class PoQueueWorker(IServiceScopeFactory scopes, ILogger<PoQueueWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("PO worker started. Durable SQL queue; stop with Ctrl+C.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var worked = await scope.ServiceProvider.GetRequiredService<IImportJobProcessor>().TryProcessNextAsync(stoppingToken);
                if (!worked) await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("PO queue unavailable ({ExceptionType}); retry in 10 seconds. Check SQL/storage configuration.", ex.GetType().Name);
                try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
    }
}
