using Messenger.Client.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

public class UserDatabaseManager : IDbContextFactory<AppDbContext>
{
    private PooledDbContextFactory<AppDbContext>? _factory;

    public string? UserId { get; private set; }

    public void InitializeForUser(Guid userId, string appDir)
    {
        var stringId = userId.ToString();

        var userDir = Path.Combine(appDir, stringId);
        Directory.CreateDirectory(userDir);
        var dbPath = Path.Combine(userDir, $"messenger_{stringId}.db");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            DefaultTimeout = 30
        }.ToString();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .Options;

        _factory = new PooledDbContextFactory<AppDbContext>(options);
        UserId = stringId;

        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    }

    public void Reset()
    {
        _factory = null;
        UserId = null;
        SqliteConnection.ClearAllPools();
    }

    public AppDbContext CreateDbContext()
    {
        if (_factory == null)
            throw new InvalidOperationException("User id is required for db work.");

        return _factory.CreateDbContext();
    }

    public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default)
    {
        if (_factory == null)
            throw new InvalidOperationException("User id is required for db work.");

        return _factory.CreateDbContextAsync(ct);
    }
}