using ECert.Data;

namespace ECert.Services;

/// <summary>
/// Drains <see cref="IWhatsAppQueue"/> one message at a time and writes the outcome back to the
/// <see cref="Models.AppNotification"/> row, so the notifications list always reflects what WhatsApp
/// actually did. Delivery is deliberately slow and sequential: a typing indicator, the message, then
/// a random pause before the next one, because bursting is what gets a linked number banned.
/// </summary>
public sealed class WhatsAppBackgroundService : BackgroundService
{
    private static readonly TimeSpan MinTyping = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxTyping = TimeSpan.FromSeconds(4);

    private readonly IWhatsAppQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WhatsAppBackgroundService> _logger;

    public WhatsAppBackgroundService(
        IWhatsAppQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<WhatsAppBackgroundService> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in _queue.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await DeliverAsync(job, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "WhatsApp delivery failed for notification {NotificationId}", job.NotificationId);
                }

                await PauseBetweenMessagesAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutting down.
        }
    }

    private async Task DeliverAsync(WhatsAppMessageJob job, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ECertDbContext>();
        var waha = scope.ServiceProvider.GetRequiredService<IWahaService>();
        var settings = scope.ServiceProvider.GetRequiredService<WhatsAppSettingsService>();

        var notification = await db.Notifications.FindAsync([job.NotificationId], cancellationToken);
        if (notification == null) return;

        var connection = await settings.ResolveAsync(cancellationToken);
        if (!connection.CanSend)
        {
            await FailAsync(db, notification,
                connection.HasCredentials
                    ? "إشعارات واتساب معطّلة من إعدادات النظام."
                    : "لم تُضبط خدمة واتساب بعد (الرابط أو المفتاح ناقص).",
                cancellationToken);
            return;
        }

        var session = await waha.GetSessionAsync(connection, cancellationToken);
        if (!session.Ok)
        {
            await FailAsync(db, notification, session.Error ?? "تعذر قراءة حالة جلسة واتساب.", cancellationToken);
            return;
        }

        if (session.Status != "WORKING")
        {
            await FailAsync(db, notification,
                $"جلسة واتساب غير متصلة ({session.Status}). اربط الرقم من صفحة إعدادات واتساب.", cancellationToken);
            return;
        }

        var chatId = waha.FormatChatId(job.PhoneNumber ?? string.Empty);
        await waha.StartTypingAsync(connection, chatId, cancellationToken);
        await Task.Delay(RandomDelay(MinTyping, MaxTyping), cancellationToken);

        var result = await waha.SendTextAsync(connection, job.PhoneNumber ?? string.Empty, job.Message, cancellationToken);
        await waha.StopTypingAsync(connection, chatId, cancellationToken);

        if (!result.Ok)
        {
            await FailAsync(db, notification, result.Error ?? "رفضت خدمة واتساب إرسال الرسالة.", cancellationToken);
            return;
        }

        notification.Status = "Sent";
        notification.SentAt = DateTime.Now;
        notification.ErrorMessage = null;
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task FailAsync(ECertDbContext db, Models.AppNotification notification, string error, CancellationToken cancellationToken)
    {
        notification.Status = "Failed";
        notification.ErrorMessage = error.Length > 500 ? error[..500] : error;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task PauseBetweenMessagesAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<WhatsAppSettingsService>();
        var connection = await settings.ResolveAsync(cancellationToken);

        // Only pace the queue while there is something left to send; an idle channel should not
        // keep the worker asleep for ten seconds at a time.
        if (_queue.PendingCount == 0) return;

        var min = TimeSpan.FromSeconds(connection.MinIntervalSeconds);
        var max = TimeSpan.FromSeconds(Math.Max(connection.MinIntervalSeconds, connection.MaxIntervalSeconds));
        await Task.Delay(RandomDelay(min, max), cancellationToken);
    }

    private static TimeSpan RandomDelay(TimeSpan min, TimeSpan max) =>
        max <= min ? min : TimeSpan.FromMilliseconds(Random.Shared.Next((int)min.TotalMilliseconds, (int)max.TotalMilliseconds));
}
