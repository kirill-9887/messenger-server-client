using Grpc.Net.Client;
using Messenger.Client.Services;
using Messenger.Server;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using System.Net;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

namespace Messenger.IntegrationTests;

public sealed class IntegrationTestFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine")
        .WithCommand("-c", "fsync=off", "-c", "synchronous_commit=off")
        .Build();
    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder("rabbitmq:4-alpine").Build();
    private readonly DirectoryInfo _clientData = Directory.CreateTempSubdirectory("messenger-test-");

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbit.StartAsync());
        _ = Services;
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = _postgres.GetConnectionString(),
            ["RabbitMQ:HostName"] = _rabbit.Hostname,
            ["RabbitMQ:Port"] = _rabbit.GetMappedPublicPort(RabbitMqBuilder.RabbitMqPort).ToString(),
            ["RabbitMQ:UserName"] = RabbitMqBuilder.DefaultUsername,
            ["RabbitMQ:Password"] = RabbitMqBuilder.DefaultPassword
        }));

        return base.CreateHost(builder);
    }

    public MessengerApiService CreateMessengerClient()
    {
        var httpClient = CreateDefaultClient();
        httpClient.DefaultRequestVersion = HttpVersion.Version20;

        var channel = GrpcChannel.ForAddress(httpClient.BaseAddress!, new GrpcChannelOptions
        {
            HttpClient = httpClient,
            DisposeHttpClient = true
        });

        var dbPath = Path.Combine(_clientData.FullName, $"{Guid.NewGuid():N}");
        return new MessengerApiService(new UserDatabaseManager(), channel, dbPath);
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await Task.WhenAll(_rabbit.DisposeAsync().AsTask(), _postgres.DisposeAsync().AsTask());

        SqliteConnection.ClearAllPools();
        if (_clientData.Exists)
            _clientData.Delete(recursive: true);
    }
}