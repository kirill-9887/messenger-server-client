using Messenger.ServiceContracts;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Messenger.Server.Services;

public class ContactEventManager
{
    private readonly ConcurrentDictionary<Guid, Channel<ContactEvent>> _channels = new();

    public ChannelReader<ContactEvent> Subscribe(Guid userId)
    {
        var channel = Channel.CreateUnbounded<ContactEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        if (_channels.TryRemove(userId, out var oldChannel))
        {
            oldChannel.Writer.TryComplete();
        }

        _channels[userId] = channel;
        return channel.Reader;
    }

    public void Unsubscribe(Guid userId)
    {
        if (_channels.TryRemove(userId, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    public async Task NotifyAsync(Guid targetUserId, ContactEvent contactEvent)
    {
        if (_channels.TryGetValue(targetUserId, out var channel))
        {
            await channel.Writer.WriteAsync(contactEvent);
        }
    }
}