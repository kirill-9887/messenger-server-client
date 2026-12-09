using Messenger.Server.Entities;
using Microsoft.EntityFrameworkCore;

namespace Messenger.Server.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    public DbSet<Contact> Contacts => Set<Contact>();

    public DbSet<Session> Sessions => Set<Session>();

    public DbSet<Room> Rooms => Set<Room>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}