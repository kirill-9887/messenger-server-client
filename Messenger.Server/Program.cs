using Messenger.Server.Data;
using Messenger.Server.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

builder.Services.AddDbContextPool<AppDbContext>(options =>
    options.UseNpgsql(connectionString));
builder.Services.AddScoped<SessionManager>();
builder.Services.AddGrpc();
builder.Services.AddSingleton<ContactEventManager>();

var rabbit = await RabbitMqBrokerService.CreateAsync();
builder.Services.AddSingleton(rabbit);

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();
}

app.MapGrpcService<MessengerGrpcService>();
app.Run();