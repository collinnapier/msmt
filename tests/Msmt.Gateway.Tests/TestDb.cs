using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Msmt.Gateway.Data;

namespace Msmt.Gateway.Tests;

/// <summary>A fresh SQLite database file in a temp directory.</summary>
public sealed class TestDb
{
    public TestDb()
    {
        string dir = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "db");
        Directory.CreateDirectory(dir);
        ConnectionString = $"Data Source={Path.Combine(dir, Guid.NewGuid().ToString("N") + ".db")};Pooling=False";
        DbContextOptions<GatewayDbContext> options = new DbContextOptionsBuilder<GatewayDbContext>().UseSqlite(ConnectionString).Options;
        Factory = new PooledDbContextFactory<GatewayDbContext>(options);
        using GatewayDbContext db = Factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    public string ConnectionString { get; }

    public IDbContextFactory<GatewayDbContext> Factory { get; }

    public GatewayDbContext Open() => Factory.CreateDbContext();
}
