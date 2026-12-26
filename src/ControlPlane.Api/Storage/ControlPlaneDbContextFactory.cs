using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace ControlPlane.Api.Storage;

public class ControlPlaneDbContextFactory : IDesignTimeDbContextFactory<ControlPlaneDbContext>
{
    public ControlPlaneDbContext CreateDbContext(string[] args)
    {
        var basePath = Directory.GetCurrentDirectory();
        var configuration = new ConfigurationBuilder()
            .SetBasePath(basePath)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        var optionsBuilder = new DbContextOptionsBuilder<ControlPlaneDbContext>();
        var connectionString = configuration.GetConnectionString("ControlPlaneDatabase")
            ?? configuration.GetConnectionString("PostgresDatabase")
            ?? "Host=localhost;Database=controlplane;Username=postgres";

        optionsBuilder.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.EnableRetryOnFailure(10, TimeSpan.FromSeconds(30), null);
        }).UseSnakeCaseNamingConvention();

        return new ControlPlaneDbContext(optionsBuilder.Options);
    }
}
