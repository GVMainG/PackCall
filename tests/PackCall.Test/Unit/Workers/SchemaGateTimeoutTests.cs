using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PackCall.Core.Hosting;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using Serilog;

namespace PackCall.Core.Test;

// #150 (3.5): ожидание БД при запуске ограничено настроенным сроком и завершается ошибкой.
[Trait("Category", "Unit")]
[Trait("Module", "Workers")]
public class SchemaGateTimeoutTests
{
    [Fact]
    public async Task StartupWait_ExceedingConfiguredDeadline_Fails()
    {
        // Недостижимый порт: соединение отказывает сразу, шлюз ждёт до истечения срока.
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1").Options;
        var factory = new FixedOptionsFactory(options);
        using var lifetime = new HostApplicationLifetimeMock();
        using var logger = new LoggerConfiguration().CreateLogger();
        var gate = new SchemaGate(factory, lifetime, logger, PackCallEnvironment.Test, TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.StartingAsync(CancellationToken.None));
    }

    private sealed class HostApplicationLifetimeMock : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }

    private sealed class FixedOptionsFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
