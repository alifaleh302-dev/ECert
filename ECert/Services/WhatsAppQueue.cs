using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace ECert.Services;

/// <summary>One WhatsApp message waiting to be delivered, tied to the notification row it updates.</summary>
public sealed record WhatsAppMessageJob(int NotificationId, string Recipient, string? PhoneNumber, string Message);

/// <summary>
/// Serializes outgoing WhatsApp messages so the linked number never sends in bursts — the pattern
/// that gets unofficial WhatsApp clients banned. A single reader drains the channel, and the worker
/// adds a human-like typing pause plus a random gap before the next message.
/// </summary>
public interface IWhatsAppQueue
{
    int PendingCount { get; }

    ValueTask EnqueueAsync(WhatsAppMessageJob job, CancellationToken cancellationToken = default);

    IAsyncEnumerable<WhatsAppMessageJob> ReadAllAsync(CancellationToken cancellationToken = default);
}

public sealed class WhatsAppQueue : IWhatsAppQueue
{
    private readonly Channel<WhatsAppMessageJob> _channel =
        Channel.CreateUnbounded<WhatsAppMessageJob>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    private int _pending;

    // ChannelReader.Count throws for unbounded channels, so the backlog is counted here; the page
    // shows it and the worker uses it to skip the gap delay when nothing else is queued.
    public int PendingCount => Volatile.Read(ref _pending);

    public ValueTask EnqueueAsync(WhatsAppMessageJob job, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _pending);
        if (_channel.Writer.TryWrite(job)) return ValueTask.CompletedTask;

        Interlocked.Decrement(ref _pending);
        return _channel.Writer.WriteAsync(job, cancellationToken);
    }

    public async IAsyncEnumerable<WhatsAppMessageJob> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var job in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            Interlocked.Decrement(ref _pending);
            yield return job;
        }
    }
}
