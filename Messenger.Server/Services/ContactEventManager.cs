using Messenger.ServiceContracts;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Messenger.Server.Services;

public class ContactEventManager
{
    private readonly ConcurrentDictionary<Guid, Channel<ContactEvent>> _channels = new();

    public ChannelReader<ContactEvent> Subscribe(Guid userId)
    {
        var channel = Channel.CreateBounded<ContactEvent>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        _channels.AddOrUpdate(userId, channel, (_, oldChannel) =>
        {
            oldChannel.Writer.TryComplete();
            return channel;
        });

        return channel.Reader;
    }

    public void Unsubscribe(Guid userId, ChannelReader<ContactEvent> reader)
    {
        var entry = _channels.FirstOrDefault(x => x.Key == userId
                                               && ReferenceEquals(x.Value.Reader, reader));

        if (entry.Value is not null && _channels.TryRemove(entry))
        {
            entry.Value.Writer.TryComplete();
        }
    }

    public void Notify(Guid targetUserId, ContactEvent contactEvent)
    {
        if (_channels.TryGetValue(targetUserId, out var channel))
        {
            channel.Writer.TryWrite(contactEvent);
        }
    }
}