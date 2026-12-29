using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using PackCall.Core;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Services;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Worker.Background;

var builder = Host.CreateApplicationBuilder(args);
builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true }));
PackCallHosting.LoadConfiguration(builder.Configuration, builder.Environment.EnvironmentName, args);
var environment = PackCallConfiguration.ParseEnvironment(builder.Configuration);
var id = Environment.GetEnvironmentVariable("IDENTITY") ?? $"acceptance-{Guid.NewGuid():N}";
builder.Services.AddPackCallLogging(builder.Configuration, "Workers.Acceptance", id);
builder.Services.AddStorage(PackCallHosting.ConnectionString(builder.Configuration) + ";Application Name=" + id);
builder.Services.AddDeliveryProcessing();
// Стенд SM-6 использует короткие интервалы повтора; значения по умолчанию проверяют .NET-тесты.
builder.Services.AddOptions<DeliveryRetryOptions>()
    .Bind(builder.Configuration.GetSection(DeliveryRetryOptions.SectionName));
await builder.Services.AddWorkerOperatorsAsync(builder.Configuration, environment);
// Стенд API закрепляет маршрут в своём режиме, а probe-воркер SM-6 может работать в другом:
// обе Email-пары объявлены доступными, сценарный отправитель регистрируется под обоими ключами.
builder.Services.AddOperatorRoute(new OperatorKey(ContactChannel.Email, "EmailMockAgnostic"), enabled: true);
builder.Services.AddOperatorRoute(new OperatorKey(ContactChannel.Email, "EmailMockAgnosticHttp"), enabled: true);
builder.Services.AddSingleton(new WorkerIdentity(id));
var settings = TestOperatorSettings.Parse(builder.Configuration, environment);
builder.Services.RemoveAllKeyed<IMessageSender>(ContactChannel.Email);
builder.Services.RemoveAllKeyed<IMessageSender>(new OperatorKey(ContactChannel.Email, "EmailMockAgnostic"));
builder.Services.RemoveAllKeyed<IMessageSender>(new OperatorKey(ContactChannel.Email, "EmailMockAgnosticHttp"));
IMessageSender CreateSender() => settings.Mode == TestSenderMode.Http
    ? new HttpTestEmailSender(settings) : new MockEmailSender(settings.SimulateErrors);
var sm6Case = Environment.GetEnvironmentVariable("SM6_CASE");
if (sm6Case is null)
{
    IMessageSender CreateBarrier(IServiceProvider sp) => new BarrierSender(sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<WorkerIdentity>(), CreateSender());
    builder.Services.AddKeyedSingleton<IMessageSender>(ContactChannel.Email, (sp, _) => CreateBarrier(sp));
    builder.Services.AddKeyedSingleton<IMessageSender>(new OperatorKey(ContactChannel.Email, "EmailMockAgnostic"), (sp, _) => CreateBarrier(sp));
    builder.Services.AddKeyedSingleton<IMessageSender>(new OperatorKey(ContactChannel.Email, "EmailMockAgnosticHttp"), (sp, _) => CreateBarrier(sp));
}
else
    Sm6Controls.Register(builder.Services, sm6Case, CreateSender);
builder.Services.AddSchemaGate(environment);
builder.Services.AddHostedService<WorkerReadinessGate>();
builder.Services.Configure<DeliveryWorkerOptions>(o => {
    o.Parallelism = 1; o.BatchSize = 1;
    o.LockDuration = TimeSpan.FromSeconds(sm6Case == "recovery" ? 60 : sm6Case == "limit" ? 5 : 20);
    o.RecoveryInterval = TimeSpan.FromMilliseconds(100); o.IdleDelay = TimeSpan.FromMilliseconds(100);
});
var stale = Environment.GetEnvironmentVariable("STALE_FILE");
var completionUpdates = sm6Case == "stale-result" && stale is not null ? new CompletionUpdateObserver() : null;
if (completionUpdates is not null)
    builder.Services.ConfigureDbContext<AppDbContext>(
        options => options.AddInterceptors(completionUpdates), ServiceLifetime.Singleton);
if (stale is null) builder.Services.AddHostedService<DeliveryWorker>();
using var host = builder.Build();
await host.StartAsync();
if (stale is not null)
{
    var delivery = JsonSerializer.Deserialize<Delivery>(File.ReadAllText(stale), JsonOptions.Value)!;
    using var scope = host.Services.CreateScope();
    using var observation = completionUpdates is not null ? new ProcessingObservation() : null;
    await scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>().ProcessAsync(delivery, CancellationToken.None);
    if (observation is not null && completionUpdates is not null)
        host.Services.GetRequiredService<Sm6Controls>().RecordStaleResult(
            delivery.Id, observation.Outcome, completionUpdates.AffectedRows);
    Console.WriteLine("Stale ProcessAsync reached production repository with uncancelled token");
    await host.StopAsync();
}
else await host.WaitForShutdownAsync();

sealed class CompletionUpdateObserver : DbCommandInterceptor
{
    public List<int> AffectedRows { get; } = [];

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
        int result, CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains("UPDATE deliveries ", StringComparison.OrdinalIgnoreCase))
            AffectedRows.Add(result);
        return ValueTask.FromResult(result);
    }
}

sealed class BarrierSender(IServiceScopeFactory scopes, WorkerIdentity identity, IMessageSender inner) : IMessageSender, IDisposable
{
    public async Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.Deliveries.AsNoTracking().SingleAsync(d => d.Id == request.DeliveryId, ct);
        var dbNow = await scope.ServiceProvider.GetRequiredService<ILeaseClock>().GetUtcNowAsync(ct);
        var directory = "/control/" + identity.Id;
        Directory.CreateDirectory(directory);
        // The parent observes only atomically renamed complete files.
        var attemptId = Guid.NewGuid().ToString("N");
        var snapshot = directory + "/" + request.DeliveryId + "-" + attemptId + ".json";
        await File.WriteAllTextAsync(snapshot + ".tmp", JsonSerializer.Serialize(new { row, appNow = DateTime.UtcNow, dbNow, pid = Environment.ProcessId }, JsonOptions.Value), ct);
        File.Move(snapshot + ".tmp", snapshot);
        while (!File.Exists(directory + "/release")) await Task.Delay(25, ct);
        return await inner.SendAsync(request, ct);
    }
    public void Dispose() { (inner as IDisposable)?.Dispose(); }
}
static class JsonOptions
{
    public static readonly JsonSerializerOptions Value = Create();
    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        options.TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver {
            Modifiers = { info => {
                if (info.Type != typeof(Delivery)) return;
                info.CreateObject = () => Activator.CreateInstance(typeof(Delivery), true)!;
                foreach (var property in info.Properties)
                {
                    var member = typeof(Delivery).GetProperty(property.Name)!;
                    if (member.SetMethod is not null) property.Set = (obj, value) => member.SetValue(obj, value);
                }
            }}
        };
        return options;
    }
}
