using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PackCall.Core.Hosting;
using PackCall.Core.Subscriptions;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Worker.Background;

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true }));
    PackCallHosting.LoadConfiguration(builder.Configuration, builder.Environment.EnvironmentName, args);
    // Страж окружения до DI: собственные срезы проверяют модули операторов.
    var environment = PackCallConfiguration.ParseEnvironment(builder.Configuration);
    var workerId = WorkerIdentity.CreateId();
    builder.Services.AddPackCallLogging(builder.Configuration, "PackCall.Worker", workerId);
    builder.Services.AddSingleton(new WorkerIdentity(workerId));
    builder.Services.AddStorage(PackCallHosting.ConnectionString(builder.Configuration));
    builder.Services.AddTelegramRegistration(builder.Configuration);
    builder.Services.AddDeliveryProcessing();
    await builder.Services.AddWorkerOperatorsAsync(builder.Configuration, environment);
    builder.Services.AddSingleton<IHostedService>(provider => new TelegramSubscriberWorker(provider,
        provider.GetServices<ITelegramSubscriberRoute>(), provider.GetService<ILogger<TelegramSubscriberWorker>>(),
        provider.GetService<TimeProvider>()));
    var workerOptions = new DeliveryWorkerOptions();
    builder.Configuration.GetSection(DeliveryWorkerOptions.SectionName).Bind(workerOptions);
    builder.Services.AddSchemaGate(environment, workerOptions.DbWaitTimeout);
    builder.Services.AddSingleton<DbAvailabilityGate>();
    builder.Services.AddHostedService<WorkerReadinessGate>();
    builder.Services.AddPerformanceMeasurement(builder.Configuration, "worker", workerId);
    builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));
    builder.Services.AddOptions<DeliveryWorkerOptions>()
        .Bind(builder.Configuration.GetSection(DeliveryWorkerOptions.SectionName))
        .Validate(options => options.IsValid(), "Некорректные параметры DeliveryWorker.").ValidateOnStart();
    builder.Services.AddOptions<DeliveryRetryOptions>()
        .Bind(builder.Configuration.GetSection(DeliveryRetryOptions.SectionName))
        .Validate(options => options.IsValid(), "Некорректные параметры DeliveryRetry.").ValidateOnStart();
    builder.Services.AddHostedService<DeliveryWorker>();
    await builder.Build().RunAsync();
    return 0;
}
catch (PackCallConfigurationException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"PackCall.Worker startup/run failed ({exception.GetType().Name}).");
    return 1;
}
