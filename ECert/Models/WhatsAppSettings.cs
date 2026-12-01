using System.ComponentModel.DataAnnotations;

namespace ECert.Models;

/// <summary>
/// The single row (Id = 1) of operator-editable WhatsApp (WAHA) configuration. Every value is read
/// at runtime by <see cref="Services.WhatsAppSettingsService"/>, so the WAHA endpoint can be moved
/// between a local sidecar (<c>http://waha:3000</c>) and an external HTTPS host without a redeploy.
/// The row is seeded empty on first boot; anything left blank falls back to configuration and then
/// to "not configured", which keeps the channel quiet on installations that never set it up.
/// </summary>
public class WhatsAppSettings
{
    public const int SingletonId = 1;

    [Key]
    public int WhatsAppSettingsId { get; set; } = SingletonId;

    /// <summary>When off, the channel refuses new messages instead of silently claiming they were sent.</summary>
    [Display(Name = "تفعيل إشعارات واتساب")]
    public bool Enabled { get; set; }

    /// <summary>Absolute http(s) URL of the WAHA server — a compose service name or an HTTPS host.</summary>
    [StringLength(300)]
    [Display(Name = "رابط خدمة WAHA")]
    public string? BaseUrl { get; set; }

    /// <summary>WAHA API key sent as <c>X-Api-Key</c>. Never rendered back to the browser.</summary>
    [StringLength(200)]
    [Display(Name = "مفتاح WAHA API")]
    public string? ApiKey { get; set; }

    /// <summary>WAHA session that holds the linked number.</summary>
    [StringLength(60)]
    [Display(Name = "اسم الجلسة")]
    public string SessionName { get; set; } = "default";

    /// <summary>Send the trainee a receipt message (سند قبض) the moment a payment is recorded.</summary>
    [Display(Name = "إرسال سند القبض عند تسجيل دفعة")]
    public bool NotifyPaymentReceipts { get; set; } = true;

    /// <summary>Send the trainee a message with the certificate number and verification link on issue.</summary>
    [Display(Name = "إرسال إشعار إصدار الشهادة")]
    public bool NotifyCertificateIssued { get; set; } = true;

    /// <summary>Shortest pause between two consecutive messages; sending in bursts is what gets numbers banned.</summary>
    [Range(0, 120, ErrorMessage = "أدنى فاصل يجب أن يكون بين 0 و 120 ثانية.")]
    [Display(Name = "أدنى فاصل بين رسالتين (ثانية)")]
    public int MinIntervalSeconds { get; set; } = 5;

    /// <summary>Longest pause between two consecutive messages.</summary>
    [Range(0, 600, ErrorMessage = "أقصى فاصل يجب أن يكون بين 0 و 600 ثانية.")]
    [Display(Name = "أقصى فاصل بين رسالتين (ثانية)")]
    public int MaxIntervalSeconds { get; set; } = 12;

    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    [StringLength(150)]
    public string? UpdatedBy { get; set; }
}
