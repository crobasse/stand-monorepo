using System.Collections.Concurrent;
using System.Threading.Channels;
using JobSvc.Models;

namespace JobSvc.Listeners;

public sealed class StatusUpdateBroadcaster : BackgroundService
{
    private const int SubscriberChannelCapacity = 64;

    private readonly record struct SubscriberEntry(string? JobIdFilter, Channel<StatusUpdate> Channel);

    private readonly ChannelReader<StatusUpdate> _source;
    private readonly ConcurrentDictionary<Guid, SubscriberEntry> _subscribers = new();

    public StatusUpdateBroadcaster(ChannelReader<StatusUpdate> source)
    {
        _source = source;
    }

    public (Guid Id, ChannelReader<StatusUpdate> Reader) Subscribe(string? jobIdFilter = null)
    {
        var id = Guid.NewGuid();
        // SingleWriter = false because Unsubscribe() calls TryComplete() from HTTP threads
        // concurrently with ExecuteAsync() calling TryWrite().
        var channel = Channel.CreateBounded<StatusUpdate>(new BoundedChannelOptions(SubscriberChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _subscribers[id] = new SubscriberEntry(jobIdFilter, channel);
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var entry))
            entry.Channel.Writer.TryComplete();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var update in _source.ReadAllAsync(stoppingToken))
            {
                foreach (var (_, entry) in _subscribers)
                {
                    if (entry.JobIdFilter is null || string.Equals(entry.JobIdFilter, update.JobId, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Channel.Writer.TryWrite(update);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var (id, _) in _subscribers)
                Unsubscribe(id);
        }
    }
}
