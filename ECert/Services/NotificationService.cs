using ECert.Data;
using ECert.Models;

namespace ECert.Services;

/// <summary>
/// Records every user-facing notification and dispatches it. SMS and email are still simulated (the
/// row is marked sent immediately); WhatsApp rows are queued and delivered by
/// <see cref="WhatsAppBackgroundService"/>, which writes the real outcome back to the same row, so a
/// WhatsApp notification is never reported as sent before WhatsApp accepted it.
/// </summary>
public class NotificationService
{
    private const string WhatsAppChannel = "WhatsApp";

    private readonly ECertDbContext _db;
    private readonly IWhatsAppQueue _queue;
    private readonly WhatsAppSettingsService _whatsAppSettings;

    public NotificationService(ECertDbContext db, IWhatsAppQueue queue, WhatsAppSettingsService whatsAppSettings)
    {
        _db = db;
        _queue = queue;
        _whatsAppSettings = whatsAppSettings;
    }

    public async Task SendAsync(string recipient, string phone, string? email, string type, string message, string channel = "SMS", string? entityType = null, int? entityId = null)
    {
        channel = await ResolveChannelAsync(channel);

        var notification = new AppNotification
        {
            Recipient = recipient,
            PhoneNumber = phone,
            Email = email,
            NotificationType = type,
            Message = message,
            Channel = channel,
            Status = "Pending",
            CreatedAt = DateTime.Now,
            RelatedEntityType = entityType,
            RelatedEntityId = entityId
        };

        if (IsWhatsApp(channel))
        {
            notification.Status = string.IsNullOrWhiteSpace(phone) ? "Failed" : "Queued";
            if (string.IsNullOrWhiteSpace(phone))
                notification.ErrorMessage = "لا يوجد رقم هاتف لإرسال رسالة واتساب.";

            _db.Notifications.Add(notification);
            await _db.SaveChangesAsync();

            if (notification.Status == "Queued")
                await _queue.EnqueueAsync(new WhatsAppMessageJob(
                    notification.NotificationId, recipient, phone, message));

            return;
        }

        // In production, integrate with SMS/Email gateway here
        // For now, mark as sent (simulated)
        notification.Status = "Sent";
        notification.SentAt = DateTime.Now;

        _db.Notifications.Add(notification);
        await _db.SaveChangesAsync();
    }

    public async Task RetryAsync(int notificationId)
    {
        var notification = await _db.Notifications.FindAsync(notificationId);
        if (notification == null || notification.Status != "Failed") return;

        notification.RetryCount++;

        if (IsWhatsApp(notification.Channel) && !string.IsNullOrWhiteSpace(notification.PhoneNumber))
        {
            notification.Status = "Queued";
            notification.ErrorMessage = null;
            await _db.SaveChangesAsync();
            await _queue.EnqueueAsync(new WhatsAppMessageJob(
                notification.NotificationId, notification.Recipient, notification.PhoneNumber, notification.Message));
            return;
        }

        // Simulate retry
        notification.Status = "Sent";
        notification.SentAt = DateTime.Now;
        notification.ErrorMessage = null;
        await _db.SaveChangesAsync();
    }

    /// <summary>
    /// "SMS" is the app's generic "message the trainee" channel and has no gateway behind it, so a
    /// configured WhatsApp number takes it over. Without WhatsApp, the previous simulated behaviour
    /// is untouched.
    /// </summary>
    private async Task<string> ResolveChannelAsync(string requested)
    {
        if (IsWhatsApp(requested)) return WhatsAppChannel;

        var connection = await _whatsAppSettings.ResolveAsync();
        return connection.CanSend ? WhatsAppChannel : requested;
    }

    private static bool IsWhatsApp(string? channel) =>
        string.Equals(channel, WhatsAppChannel, StringComparison.OrdinalIgnoreCase);
}

