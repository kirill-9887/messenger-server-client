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

    public string? Login { get; private set; }

    public void InitializeForUser(string login, string appDir)
    {
        var safeLogin = string.Join("_", login.Split(Path.GetInvalidFileNameChars()));

        var userDir = Path.Combine(appDir, safeLogin);
        Directory.CreateDirectory(userDir);
        var dbPath = Path.Combine(userDir, $"messenger_{safeLogin}.db");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            DefaultTimeout = 30
        }.ToString();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .Options;

        _factory = new PooledDbContextFactory<AppDbContext>(options);
        Login = safeLogin;

        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    }

    public void Reset()
    {
        _factory = null;
        Login = null;
        SqliteConnection.ClearAllPools();
    }

    public AppDbContext CreateDbContext()
    {
        if (_factory == null)
            throw new InvalidOperationException("Login is required for db work.");

        return _factory.CreateDbContext();
    }

    public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default)
    {
        if (_factory == null)
            throw new InvalidOperationException("Login is required for db work.");

        return _factory.CreateDbContextAsync(ct);
    }
}