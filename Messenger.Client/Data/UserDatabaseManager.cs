using Messenger.Client.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

public class UserDatabaseManager : IDbContextFactory<AppDbContext>
{
    private PooledDbContextFactory<AppDbContext>? _factory;

    public void InitializeForUser(string login)
    {
        var safeName = string.Join("_", login.Split(Path.GetInvalidFileNameChars()));
        var dbFileName = $"messenger_{safeName}.db";

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbFileName}")
            .Options;

        _factory = new PooledDbContextFactory<AppDbContext>(options);

        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    public void Reset()
    {
        _factory = null;
    }

    public AppDbContext CreateDbContext()
    {
        if (_factory == null)
            throw new InvalidOperationException("Login is required for db work.");

        return _factory.CreateDbContext();
    }

    public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        if (_factory == null)
            throw new InvalidOperationException("Login is required for db work.");

        return _factory.CreateDbContextAsync(cancellationToken);
    }
}