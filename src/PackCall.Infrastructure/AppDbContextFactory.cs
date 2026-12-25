using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace PackCall.Infrastructure
{
    /// <summary>Создаёт AppDbContext во время проектирования для миграций EF Core.</summary>
    public sealed class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
    {
        /// <summary>
        /// Создаёт AppDbContext для проектирования миграций, читая строку подключения из PACKCALL_DESIGN_CONNECTION.
        /// </summary>
        public AppDbContext CreateDbContext(string[] args)
        {
            var connectionString = Environment.GetEnvironmentVariable("PACKCALL_DESIGN_CONNECTION")
                ?? "Host=localhost;Port=5432;Database=packcall;Username=packcall;Password=packcall";

            var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();
            optionsBuilder.UseNpgsql(connectionString);

            return new AppDbContext(optionsBuilder.Options);
        }
    }
}
