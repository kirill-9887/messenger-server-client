using Messenger.Client.Entities;
using Microsoft.EntityFrameworkCore;

namespace Messenger.Client.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<LocalRoom> Rooms => Set<LocalRoom>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}