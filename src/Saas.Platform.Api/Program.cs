using Saas.Platform.Api;
using Saas.Platform.Api.Features.Provisioning;

var runtimeMode = PlatformHostFactory.ResolveRuntimeMode(args);
if (runtimeMode == PlatformRuntimeMode.ResumeOperation)
{
    if (!PlatformHostFactory.TryResolveOperationIdArg(args, out var operationId))
    {
        Console.Error.WriteLine("Missing or invalid --operation-id=<uuid> for --mode=resume-operation.");
        Environment.ExitCode = 1;
        return;
    }

    using var resumeHost = PlatformHostFactory.CreateResumeOperationHost(args);
    await using var scope = resumeHost.Services.CreateAsyncScope();
    var handler = scope.ServiceProvider.GetRequiredService<ResumeProvisioningOperationHandler>();
    var result = await handler.HandleAsync(operationId, CancellationToken.None);
    Environment.ExitCode = result.Resumed ? 0 : 1;
    return;
}

if (runtimeMode == PlatformRuntimeMode.BackfillServiceDatabases)
{
    if (!PlatformHostFactory.TryResolveOperationIdArg(args, out var operationId))
    {
        Console.Error.WriteLine("Missing or invalid --operation-id=<uuid> for --mode=backfill-service-databases.");
        Environment.ExitCode = 1;
        return;
    }

    using var host = PlatformHostFactory.CreateResumeOperationHost(args);
    await using var scope = host.Services.CreateAsyncScope();
    var handler = scope.ServiceProvider.GetRequiredService<BackfillServiceDatabasesHandler>();
    using var stopping = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        stopping.Cancel();
    };
    var result = await handler.HandleAsync(operationId, stopping.Token);
    Console.WriteLine(result);
    Environment.ExitCode = result is "CONFIRMED" or "ALREADY_CONFIRMED" ? 0 : 1;
    return;
}

if (runtimeMode == PlatformRuntimeMode.Worker)
{
    using var workerHost = PlatformHostFactory.CreateWorkerHost(args);
    await workerHost.RunAsync();
    return;
}

await using var apiApp = PlatformHostFactory.CreateApiApplication(args);
await apiApp.RunAsync();

public partial class Program;
