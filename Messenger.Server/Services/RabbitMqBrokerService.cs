using Google.Protobuf;
using Messenger.ServiceContracts;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using System.Runtime.CompilerServices;

namespace Messenger.Server.Services;

public class RabbitMqBrokerService : IAsyncDisposable
{
    private readonly IConnection _connection;
    private readonly IChannel _publishChannel;
    private readonly SemaphoreSlim _channelLock = new(1, 1);

    private RabbitMqBrokerService(IConnection connection, IChannel publishChannel)
    {
        _connection = connection;
        _publishChannel = publishChannel;
    }

    public static async Task<RabbitMqBrokerService> CreateAsync(
        string hostName,
        string userName,
        string password,
        int? port = null)
    {
        var factory = new ConnectionFactory
        {
            HostName = hostName,
            UserName = userName,
            Password = password
        };
        if (port.HasValue)
            factory.Port = port.Value;

        IConnection? connection = null;

        for (int i = 0; i < 5; i++)
        {
            try
            {
                connection = await factory.CreateConnectionAsync();
                break;
            }
            catch (BrokerUnreachableException) when (i < 4)
            {
                await Task.Delay(2000);
            }
        }

        var channelOptions = new CreateChannelOptions(
           publisherConfirmationsEnabled: true,
           publisherConfirmationTrackingEnabled: true);

        var channel = await connection.CreateChannelAsync(channelOptions);
        return new RabbitMqBrokerService(connection, channel);
    }

    private static string GetQueueName(Guid roomId, Guid userId) => $"room_{roomId:N}_user_{userId:N}";

    public async Task CreateRoomQueuesAsync(Guid roomId, Guid user1Id, Guid user2Id, CancellationToken ct = default)
    {
        await _channelLock.WaitAsync(ct);
        try
        {
            await _publishChannel.QueueDeclareAsync(
                queue: GetQueueName(roomId, user1Id),
                durable: true,
                exclusive: false,
                autoDelete: false,
                cancellationToken: ct);

            await _publishChannel.QueueDeclareAsync(
                queue: GetQueueName(roomId, user2Id),
                durable: true,
                exclusive: false,
                autoDelete: false,
                cancellationToken: ct);
        }
        finally
        {
            _channelLock.Release();
        }
    }

    public async Task PublishMessageAsync(Guid roomId, Guid recipientId, Message message, CancellationToken ct = default)
    {
        var queueName = GetQueueName(roomId, recipientId);

        await _channelLock.WaitAsync(ct);
        try
        {
            await _publishChannel.BasicPublishAsync(
                exchange: string.Empty,
                routingKey: queueName,
                mandatory: true,
                basicProperties: new BasicProperties { Persistent = true },
                body: message.ToByteArray(),
                cancellationToken: ct);
        }
        finally
        {
            _channelLock.Release();
        }
    }

    public async IAsyncEnumerable<(Message Messages, Func<ulong, Task> AckAsync)> ConsumeMessagesAsync(
        Guid roomId, Guid userId, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var channel = await _connection.CreateChannelAsync(cancellationToken: ct);

        await channel.BasicQosAsync(
            prefetchSize: 0,
            prefetchCount: 32,
            global: false,
            cancellationToken: ct);

        var buffer = System.Threading.Channels.Channel.CreateBounded<Message>(32);
        var consumer = new AsyncEventingBasicConsumer(channel);

        consumer.ShutdownAsync += (_, _) =>
        {
            buffer.Writer.TryComplete();
            return Task.CompletedTask;
        };

        consumer.ReceivedAsync += async (_, ea) =>
        {
            try
            {
                var message = Message.Parser.ParseFrom(ea.Body.Span);
                message.DeliveryTag = ea.DeliveryTag;
                await buffer.Writer.WriteAsync(message, ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (System.Threading.Channels.ChannelClosedException)
            {
            }
        };

        var consumerTag = await channel.BasicConsumeAsync(
            GetQueueName(roomId, userId), autoAck: false, consumer, ct);

        Task AckUpToAsync(ulong deliveryTag)
        {
            if (channel.IsOpen)
            {
                return channel.BasicAckAsync(deliveryTag, multiple: true, ct).AsTask();
            }
            return Task.CompletedTask;
        }

        try
        {
            await foreach (var message in buffer.Reader.ReadAllAsync(ct))
            {
                yield return (message, AckUpToAsync);
            }
        }
        finally
        {
            buffer.Writer.TryComplete();
            if (channel.IsOpen)
            {
                try
                {
                    await channel.BasicCancelAsync(consumerTag, noWait: true, CancellationToken.None);
                }
                catch (Exception ex) when (ex is AlreadyClosedException
                                              or ObjectDisposedException
                                              or IOException)
                {
                }
            }
        }
    }

    public async Task DeleteUserQueueAsync(Guid roomId, Guid userId,
        CancellationToken ct = default)
    {
        await _channelLock.WaitAsync(ct);
        try
        {
            await _publishChannel.QueueDeleteAsync(
                GetQueueName(roomId, userId),
                ifUnused: false,
                ifEmpty: false,
                cancellationToken: ct);
        }
        finally
        {
            _channelLock.Release();
        }
    }

    public async Task DeleteRoomQueuesAsync(Guid roomId, Guid user1Id, Guid user2Id,
        CancellationToken ct = default)
    {
        await _channelLock.WaitAsync(ct);
        try
        {
            await _publishChannel.QueueDeleteAsync(
                GetQueueName(roomId, user1Id),
                ifUnused: false,
                ifEmpty: false,
                cancellationToken: ct);

            await _publishChannel.QueueDeleteAsync(
                GetQueueName(roomId, user2Id),
                ifUnused: false,
                ifEmpty: false,
                cancellationToken: ct);
        }
        finally
        {
            _channelLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _publishChannel.DisposeAsync();
        await _connection.DisposeAsync();
        _channelLock.Dispose();
    }
}