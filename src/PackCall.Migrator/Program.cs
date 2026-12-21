using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Hosting;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;

try
{
    var builder = Host.CreateApplicationBuilder(args);
    PackCallHosting.LoadConfiguration(builder.Configuration, builder.Environment.EnvironmentName, args);
    var environment = PackCallConfiguration.ParseEnvironment(builder.Configuration);
    // --confirm-environment=<env>: явное закрепление существующей БД без маркера только в текущем запуске.
    var confirmEnvironment = PackCall.Migrator.MigratorArguments.ConfirmEnvironment(args);
    builder.Services.AddPackCallLogging(builder.Configuration, "PackCall.Migrator");
    builder.Services.AddStorage(PackCallHosting.ConnectionString(builder.Configuration));
    using var host = builder.Build();
    await host.StartAsync();
    try
    {
        var ct = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        ct.ThrowIfCancellationRequested();
        await using var db = await host.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(ct);
        await EnvironmentMarker.BindAsync(db, environment, confirmEnvironment, ct);
        ct.ThrowIfCancellationRequested();
        return 0;
    }
    finally { await host.StopAsync(); }
}
catch (PackCallConfigurationException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
catch (Exception exception)
{
    // Provider exceptions can contain connection details; report a safe startup failure.
    Console.Error.WriteLine($"Migrator failed or cancelled ({exception.GetType().Name}).");
    return 1;
}
