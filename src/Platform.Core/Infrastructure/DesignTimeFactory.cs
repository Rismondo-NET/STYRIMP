using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Platform.Core.Infrastructure;

public class DesignTimeFactory : IDesignTimeDbContextFactory<PlatformDbContext>
{
    public PlatformDbContext CreateDbContext(string[] args)
    {
        // Try to get connection string from environment first
        var connStr = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION");
        
        // Fallback to hardcoded for design-time scenarios
        connStr ??= "Host=localhost;Database=platform;Username=platform;Password=platform";

        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(connStr)
            .Options;
            
        return new PlatformDbContext(options);
    }
}
