using ECert.Models;
using ECert.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ECert.Controllers;

/// <summary>
/// The WhatsApp control panel (إعدادات واتساب), restricted to the built-in SuperAdmin. It edits the
/// single <see cref="WhatsAppSettings"/> row the notification channel reads at runtime, and proxies
/// the WAHA calls needed to link a number (QR, pairing code, session state) so the API key never
/// leaves the server: the browser only ever talks to this controller.
/// </summary>
[Authorize]
public class WhatsAppSettingsController : Controller
{
    private readonly WhatsAppSettingsService _settings;
    private readonly IWahaService _waha;
    private readonly IWhatsAppQueue _queue;
    private readonly NotificationService _notifications;
    private readonly AuditLogService _audit;

    public WhatsAppSettingsController(
        WhatsAppSettingsService settings,
        IWahaService waha,
        IWhatsAppQueue queue,
        NotificationService notifications,
        AuditLogService audit)
    {
        _settings = settings;
        _waha = waha;
        _queue = queue;
        _notifications = notifications;
        _audit = audit;
    }

    private string Actor => User.Identity?.Name ?? "System";
    private bool IsSuperAdmin => User.IsSuperAdmin();

    public async Task<IActionResult> Index()
    {
        if (!IsSuperAdmin) return Forbid();

        var settings = await _settings.GetAsync();
        var connection = await _settings.ResolveAsync();

        ViewBag.HasApiKey = !string.IsNullOrWhiteSpace(connection.ApiKey);
        ViewBag.ApiKeyFromEnvironment = string.IsNullOrWhiteSpace(settings.ApiKey) && connection.ApiKey is not null;
        ViewBag.BaseUrlFromEnvironment = string.IsNullOrWhiteSpace(settings.BaseUrl) && connection.BaseUrl is not null;
        ViewBag.EffectiveBaseUrl = connection.BaseUrl;
        ViewBag.EffectiveSession = connection.SessionName;
        ViewBag.Pending = _queue.PendingCount;

        return View(settings);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(WhatsAppSettings model, string? newApiKey, bool clearApiKey = false)
    {
        if (!IsSuperAdmin) return Forbid();

        if (!WhatsAppSettingsService.TryNormalizeBaseUrl(model.BaseUrl, out _, out var urlError))
        {
            TempData["Error"] = urlError;
            return RedirectToAction(nameof(Index));
        }

        if (model.MinIntervalSeconds < 0 || model.MaxIntervalSeconds < 0)
        {
            TempData["Error"] = "فواصل الإرسال يجب ألا تكون سالبة.";
            return RedirectToAction(nameof(Index));
        }

        if (model.Enabled && string.IsNullOrWhiteSpace(newApiKey) && !await HasStoredKeyAsync())
        {
            TempData["Error"] = "أدخل مفتاح WAHA API قبل تفعيل الإرسال.";
            return RedirectToAction(nameof(Index));
        }

        await _settings.SaveAsync(model, Actor, newApiKey, clearApiKey);
        await _audit.LogAsync(Actor, "Update", "WhatsAppSettings", null, null, "WhatsApp settings updated");
        TempData["Success"] = "تم حفظ إعدادات واتساب.";
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Live state for the page: session, linked number, backlog and the WAHA version.</summary>
    [HttpGet]
    public async Task<IActionResult> Status(CancellationToken cancellationToken)
    {
        if (!IsSuperAdmin) return Forbid();

        var connection = await _settings.ResolveAsync(cancellationToken);
        if (!connection.HasCredentials)
        {
            return Json(new
            {
                ok = false,
                configured = false,
                enabled = connection.Enabled,
                session = connection.SessionName,
                pending = _queue.PendingCount,
                message = "أدخل رابط خدمة WAHA ومفتاح API ثم احفظ الإعدادات."
            });
        }

        var probe = await _waha.ProbeAsync(connection, cancellationToken);
        if (!probe.Ok)
        {
            return Json(new
            {
                ok = false,
                configured = true,
                enabled = connection.Enabled,
                session = connection.SessionName,
                pending = _queue.PendingCount,
                message = probe.Error
            });
        }

        var session = await _waha.GetSessionAsync(connection, cancellationToken);
        return Json(new
        {
            ok = session.Ok,
            configured = true,
            enabled = connection.Enabled,
            version = probe.Version,
            session = connection.SessionName,
            status = session.Status,
            phone = session.Phone,
            pending = _queue.PendingCount,
            message = session.Ok ? SessionHint(session.Status) : session.Error
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Start(CancellationToken cancellationToken)
    {
        if (!IsSuperAdmin) return Forbid();

        var connection = await _settings.ResolveAsync(cancellationToken);
        var session = await _waha.StartSessionAsync(connection, cancellationToken);
        return Json(new
        {
            ok = session.Ok,
            status = session.Status,
            phone = session.Phone,
            pending = _queue.PendingCount,
            message = session.Ok ? "تم بدء الجلسة." : session.Error
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        if (!IsSuperAdmin) return Forbid();

        var connection = await _settings.ResolveAsync(cancellationToken);
        var ok = await _waha.LogoutSessionAsync(connection, cancellationToken);
        return Json(new { ok, message = ok ? "تم فصل الرقم." : "تعذر فصل الرقم — تحقق من اتصال خدمة WAHA." });
    }

    [HttpGet]
    public async Task<IActionResult> QrImage(CancellationToken cancellationToken)
    {
        if (!IsSuperAdmin) return Forbid();

        var connection = await _settings.ResolveAsync(cancellationToken);
        var qr = await _waha.GetQrImageAsync(connection, cancellationToken);
        if (!qr.Ok || qr.Content is null)
            return Json(new { ok = false, message = qr.Error });

        Response.Headers.CacheControl = "no-store, no-cache";
        return File(qr.Content, "image/png");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> PairingCode(string phoneNumber, CancellationToken cancellationToken)
    {
        if (!IsSuperAdmin) return Forbid();

        var connection = await _settings.ResolveAsync(cancellationToken);
        var result = await _waha.RequestPairingCodeAsync(connection, phoneNumber ?? string.Empty, cancellationToken);
        return Json(new
        {
            ok = result.Ok,
            code = result.Code,
            message = result.Ok
                ? "أدخل الكود في واتساب: الأجهزة المرتبطة ← ربط جهاز ← الربط برقم الهاتف."
                : result.Error
        });
    }

    /// <summary>Sends a one-off message through the queue, exactly like the notification channel will.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendTest(string phoneNumber, string message, CancellationToken cancellationToken)
    {
        if (!IsSuperAdmin) return Forbid();

        if (string.IsNullOrWhiteSpace(phoneNumber) || string.IsNullOrWhiteSpace(message))
            return Json(new { ok = false, message = "أدخل رقم الهاتف ونص الرسالة." });

        var connection = await _settings.ResolveAsync(cancellationToken);
        var session = await _waha.GetSessionAsync(connection, cancellationToken);
        if (!session.Ok)
            return Json(new { ok = false, message = session.Error });
        if (session.Status != "WORKING")
            return Json(new { ok = false, status = session.Status, message = "اربط رقم واتساب أولاً قبل إرسال الرسائل." });

        await _notifications.SendAsync("اختبار", phoneNumber.Trim(), null, "WhatsAppTest", message.Trim(), "WhatsApp");
        return Json(new
        {
            ok = true,
            pending = _queue.PendingCount,
            message = "أُضيفت الرسالة إلى قائمة الإرسال. تابع الحالة في سجل الإشعارات."
        });
    }

    private static string? SessionHint(string status) => status switch
    {
        "FAILED" => "فشلت الجلسة — اضغط «بدء الجلسة» لإعادة إنشائها ثم امسح الرمز.",
        "STOPPED" => "الجلسة متوقفة — اضغط «بدء الجلسة» ثم امسح الرمز.",
        "NOT_FOUND" => "لا توجد جلسة بعد — اضغط «بدء الجلسة» لإنشائها.",
        "SCAN_QR_CODE" => "امسح الرمز من واتساب ← الأجهزة المرتبطة ← ربط جهاز.",
        "WORKING" => null,
        _ => null
    };

    private async Task<bool> HasStoredKeyAsync()
    {
        var connection = await _settings.ResolveAsync();
        return !string.IsNullOrWhiteSpace(connection.ApiKey);
    }
}
