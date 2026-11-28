using ECert.Data;
using ECert.Models;
using Microsoft.EntityFrameworkCore;

namespace ECert.Services;

/// <summary>The effective WAHA connection, after the database row has been merged with configuration.</summary>
public sealed record WhatsAppConnection(
    bool Enabled,
    string? BaseUrl,
    string? ApiKey,
    string SessionName,
    int MinIntervalSeconds,
    int MaxIntervalSeconds)
{
    /// <summary>True when there is a URL and a key, i.e. the admin page can talk to WAHA at all.</summary>
    public bool HasCredentials => BaseUrl is not null && ApiKey is not null;

    /// <summary>True when hosted notifications may be sent: credentials present and the channel switched on.</summary>
    public bool CanSend => Enabled && HasCredentials;
}

/// <summary>The business events that can push a WhatsApp message to a trainee.</summary>
public enum WhatsAppEvent
{
    PaymentReceipt,
    CertificateIssued
}

/// <summary>
/// Reads (and lazily creates) the single <see cref="WhatsAppSettings"/> row and resolves it into a
/// <see cref="WhatsAppConnection"/>. Values typed on <c>/WhatsAppSettings</c> win; anything blank
/// falls back to configuration (<c>Waha:BaseUrl</c>, <c>Waha:ApiKey</c>, ...), which is what a
/// container deployment sets, so an installation can be wired up either way.
/// </summary>
public class WhatsAppSettingsService
{
    private readonly ECertDbContext _db;
    private readonly IConfiguration _config;

    public WhatsAppSettingsService(ECertDbContext db, IConfiguration config)
    {
        _db = db;
        _config = config;
    }

    /// <summary>The stored settings, creating the default row on first access.</summary>
    public async Task<WhatsAppSettings> GetAsync()
    {
        var settings = await _db.WhatsAppSettings
            .FirstOrDefaultAsync(s => s.WhatsAppSettingsId == WhatsAppSettings.SingletonId);

        if (settings == null)
        {
            settings = new WhatsAppSettings { WhatsAppSettingsId = WhatsAppSettings.SingletonId };
            _db.WhatsAppSettings.Add(settings);
            await _db.SaveChangesAsync();
        }

        return settings;
    }

    /// <summary>The connection the services actually use, database first and configuration second.</summary>
    public async Task<WhatsAppConnection> ResolveAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetAsync();

        var baseUrl = Normalize(settings.BaseUrl) ?? Normalize(ConfigValue("Waha:BaseUrl"));

        var apiKey = FirstNonEmpty(settings.ApiKey, ConfigValue("Waha:ApiKey"));
        var sessionName = FirstNonEmpty(settings.SessionName, ConfigValue("Waha:Session")) ?? "default";

        var enabled = settings.Enabled || ParseBool(ConfigValue("Waha:Enabled"));

        var min = settings.MinIntervalSeconds;
        var max = settings.MaxIntervalSeconds;
        if (min < 0) min = 0;
        if (max < min) max = min;

        return new WhatsAppConnection(enabled, baseUrl, apiKey, sessionName, min, max);
    }

    /// <summary>
    /// True when the channel is live (enabled, wired and reachable in configuration terms) and the
    /// operator left this event switched on. Controllers call this before writing a notification so a
    /// disabled event leaves no row behind at all.
    /// </summary>
    public async Task<bool> IsEventEnabledAsync(WhatsAppEvent whatsAppEvent, CancellationToken cancellationToken = default)
    {
        var connection = await ResolveAsync(cancellationToken);
        if (!connection.CanSend) return false;

        var settings = await GetAsync();
        return whatsAppEvent switch
        {
            WhatsAppEvent.PaymentReceipt => settings.NotifyPaymentReceipts,
            WhatsAppEvent.CertificateIssued => settings.NotifyCertificateIssued,
            _ => false
        };
    }

    /// <summary>Persists edits of the operator-facing fields and stamps who changed them.</summary>
    public async Task SaveAsync(
        WhatsAppSettings model,
        string actor,
        string? newApiKey = null,
        bool clearApiKey = false)
    {
        var settings = await GetAsync();

        settings.Enabled = model.Enabled;
        settings.BaseUrl = TryNormalizeBaseUrl(model.BaseUrl, out var normalized, out _) ? normalized : null;
        settings.SessionName = string.IsNullOrWhiteSpace(model.SessionName) ? "default" : model.SessionName.Trim();
        settings.NotifyPaymentReceipts = model.NotifyPaymentReceipts;
        settings.NotifyCertificateIssued = model.NotifyCertificateIssued;
        settings.MinIntervalSeconds = model.MinIntervalSeconds;
        settings.MaxIntervalSeconds = Math.Max(model.MinIntervalSeconds, model.MaxIntervalSeconds);

        // The key is write-only: the form shows a masked placeholder, so an empty field means
        // "keep the stored key" rather than "erase it".
        if (clearApiKey)
            settings.ApiKey = null;
        else if (!string.IsNullOrWhiteSpace(newApiKey))
            settings.ApiKey = newApiKey.Trim();

        settings.UpdatedAt = DateTime.Now;
        settings.UpdatedBy = actor;

        _db.WhatsAppSettings.Update(settings);
        await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Accepts only absolute http(s) URLs and returns them without the trailing slash, so callers
    /// can concatenate <c>api/...</c> paths. Anything else is rejected with an Arabic reason.
    /// </summary>
    public static bool TryNormalizeBaseUrl(string? value, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;

        if (string.IsNullOrWhiteSpace(value))
            return true;

        var candidate = value.Trim();
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "رابط WAHA يجب أن يبدأ بـ http:// أو https://";
            return false;
        }

        normalized = candidate.TrimEnd('/');
        return true;
    }

    private string? ConfigValue(string key)
    {
        var value = _config[key];
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string? Normalize(string? value) =>
        TryNormalizeBaseUrl(value, out var normalized, out _) ? normalized : null;

    private static bool ParseBool(string? value) =>
        bool.TryParse(value, out var parsed) && parsed;

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
