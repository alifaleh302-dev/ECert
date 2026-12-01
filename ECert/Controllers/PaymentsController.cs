using System.Security.Claims;
using ECert.Data;
using ECert.Models;
using ECert.Models.ViewModels;
using ECert.Services;
using ECert.Services.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace ECert.Controllers;

[Authorize]
public class PaymentsController : Controller
{
    private readonly ECertDbContext _db;
    private readonly AuditLogService _audit;
    private readonly FinancialLedgerService _ledger;
    private readonly ReceiptVerificationService _receipts;
    private readonly IConfiguration _configuration;
    private readonly SystemSettingsService _settings;
    private readonly PeriodLockService _periods;
    private readonly NotificationService _notify;
    private readonly WhatsAppSettingsService _whatsApp;
    private readonly ILogger<PaymentsController> _logger;

    public PaymentsController(ECertDbContext db, AuditLogService audit, FinancialLedgerService ledger,
        ReceiptVerificationService receipts, IConfiguration configuration, SystemSettingsService settings,
        PeriodLockService periods, NotificationService notify, WhatsAppSettingsService whatsApp,
        ILogger<PaymentsController> logger)
    {
        _db = db; _audit = audit; _ledger = ledger; _receipts = receipts; _configuration = configuration;
        _settings = settings; _periods = periods; _notify = notify; _whatsApp = whatsApp; _logger = logger;
    }

    private string InstitutionName =>
        _configuration["Institution:Name"] is { Length: > 0 } name ? name : "مركز التدريب";

    private string GetPublicBaseUrl()
    {
        var configured = _configuration["CertificateSecurity:PublicBaseUrl"];
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim().TrimEnd('/');
        return $"{Request.Scheme}://{Request.Host}";
    }

    private bool HasPermission(string perm) => User.HasClaim(c => c.Type == "Permission" && c.Value == perm);

    private static bool CanAccess(ClaimsPrincipal user, Invoice invoice) =>
        invoice.Registration != null && user.CanAccessCourse(invoice.Registration.CourseId);

    /// <summary>The signed-in user's id, or null when it cannot be resolved.</summary>
    private int? CurrentUserId =>
        int.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : null;

    public async Task<IActionResult> Index(string? search, DateTime? dateFrom, DateTime? dateTo, string? method, string? status, string? courseName, string? studentName, string? invoiceNumber)
    {
        if (!User.HasAnyPermission(AdminPermissions.ManagePayments, AdminPermissions.ViewPayments)) return Forbid();
        var query = _db.Payments.Include(p => p.Invoice).ThenInclude(i => i!.Registration).InScope(User).AsQueryable();
        if (!string.IsNullOrEmpty(search))
            query = query.Where(p => p.Invoice!.InvoiceNumber.Contains(search) || p.Invoice.TraineeName.Contains(search) || (p.Invoice.TraineeNameArabic != null && p.Invoice.TraineeNameArabic.Contains(search)) || (p.Invoice.TraineeNameEnglish != null && p.Invoice.TraineeNameEnglish.Contains(search)) || p.RecordedBy!.Contains(search));
        if (!string.IsNullOrEmpty(studentName))
            query = query.Where(p => p.Invoice!.TraineeName.Contains(studentName) || (p.Invoice.TraineeNameArabic != null && p.Invoice.TraineeNameArabic.Contains(studentName)) || (p.Invoice.TraineeNameEnglish != null && p.Invoice.TraineeNameEnglish.Contains(studentName)));
        if (!string.IsNullOrEmpty(invoiceNumber))
            query = query.Where(p => p.Invoice!.InvoiceNumber.Contains(invoiceNumber));
        if (!string.IsNullOrEmpty(courseName))
            query = query.Where(p => p.Invoice!.CourseName.Contains(courseName));
        if (dateFrom.HasValue) query = query.Where(p => p.PaymentDate >= dateFrom.Value);
        if (dateTo.HasValue) query = query.Where(p => p.PaymentDate <= dateTo.Value.AddDays(1));
        if (!string.IsNullOrEmpty(method)) query = query.Where(p => p.PaymentMethod == method);
        if (!string.IsNullOrEmpty(status))
        {
            if (status == "Active") query = query.Where(p => !p.IsCancelled);
            else if (status == "Cancelled") query = query.Where(p => p.IsCancelled);
        }
        ViewBag.Payments = await query.OrderByDescending(p => p.PaymentDate).ToListAsync();
        ViewBag.Search = search;
        ViewBag.DateFrom = dateFrom;
        ViewBag.DateTo = dateTo;
        ViewBag.Method = method;
        ViewBag.Status = status;
        ViewBag.CourseName = courseName;
        ViewBag.StudentName = studentName;
        ViewBag.InvoiceNumber = invoiceNumber;
        ViewBag.CanManage = HasPermission(AdminPermissions.ManagePayments);
        return View();
    }

    [HttpGet]
    public async Task<IActionResult> Add(int invoiceId)
    {
        if (!HasPermission("manage-payments")) return Forbid();
        var invoice = await _db.Invoices.Include(i => i.Registration).FirstOrDefaultAsync(i => i.InvoiceId == invoiceId);
        if (invoice == null) return NotFound();
        if (!CanAccess(User, invoice)) return Forbid();
        if (invoice.Status == "Cancelled")
        {
            TempData["Error"] = "لا يمكن تسجيل دفعة على فاتورة ملغية.";
            return RedirectToAction("Details", "Invoices", new { id = invoiceId });
        }
        ViewBag.Invoice = invoice;
        return View(new AddPaymentViewModel { InvoiceId = invoiceId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Add(AddPaymentViewModel model)
    {
        if (!HasPermission("manage-payments")) return Forbid();
        var invoice = await _db.Invoices.Include(i => i.Registration).FirstOrDefaultAsync(i => i.InvoiceId == model.InvoiceId);
        if (invoice == null) return NotFound();
        if (!CanAccess(User, invoice)) return Forbid();

        if (invoice.Status == "Cancelled")
        {
            TempData["Error"] = "لا يمكن تسجيل دفعة على فاتورة ملغية.";
            return RedirectToAction("Details", "Invoices", new { id = model.InvoiceId });
        }

        if (await _periods.IsLockedAsync(DateTime.Now))
        {
            TempData["Error"] = await _periods.BlockedMessageAsync(DateTime.Now);
            return RedirectToAction("Add", new { invoiceId = model.InvoiceId });
        }

        if (model.Amount <= 0)
        {
            TempData["Error"] = "المبلغ يجب أن يكون أكبر من صفر!";
            return RedirectToAction("Add", new { invoiceId = model.InvoiceId });
        }

        // Validate reference number for non-cash payments
        if (model.PaymentMethod != "Cash" && string.IsNullOrWhiteSpace(model.ReferenceNumber))
        {
            TempData["Error"] = "رقم السند مطلوب عند اختيار طريقة دفع إلكترونية!";
            return RedirectToAction("Add", new { invoiceId = model.InvoiceId });
        }

        if (model.Amount > invoice.RemainingAmount)
        {
            TempData["Error"] = "المبلغ أكبر من المتبقي!";
            return RedirectToAction("Add", new { invoiceId = model.InvoiceId });
        }

        var payment = new Payment
        {
            InvoiceId = model.InvoiceId,
            Amount = model.Amount,
            PaymentMethod = model.PaymentMethod,
            ReferenceNumber = model.PaymentMethod != "Cash" ? model.ReferenceNumber?.Trim() : null,
            PaymentDate = DateTime.Now,
            Notes = model.Notes,
            RecordedBy = User.Identity?.Name ?? "System",
            CreatedAt = DateTime.Now
        };

        // Two operators can submit at once; without serialising on the invoice row both would
        // pass the remaining-amount check and overpay. The lock plus a re-check closes that race.
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockInvoiceRowAsync(invoice.InvoiceId);
        await _db.Entry(invoice).ReloadAsync();

        if (model.Amount > invoice.RemainingAmount)
        {
            await transaction.RollbackAsync();
            TempData["Error"] = "المبلغ أكبر من المتبقي!";
            return RedirectToAction("Add", new { invoiceId = model.InvoiceId });
        }

        _db.Payments.Add(payment);
        await _db.SaveChangesAsync();

        // The collected cash lands in the collector's custody, and the movement is audited.
        var collectorId = CurrentUserId;
        if (collectorId.HasValue)
        {
            await _ledger.EnsurePaymentPublicIdAsync(payment);
            _ledger.AddCollection(collectorId.Value, payment.Amount, payment.RecordedBy,
                payment.PaymentId, payment.ReferenceNumber,
                $"قبض على الفاتورة {invoice.InvoiceNumber}");
            await _db.SaveChangesAsync();
        }

        await RecomputeInvoiceAsync(invoice);
        await _db.SaveChangesAsync();
        await transaction.CommitAsync();
        await _audit.LogAsync(User.Identity?.Name ?? "", "Create", "Payment", payment.PaymentId, null, $"Amount: {model.Amount}, Method: {model.PaymentMethod}");

        await NotifyReceiptAsync(payment, invoice);

        TempData["Success"] = $"تم تسجيل دفعة بقيمة {model.Amount:N2} {await _settings.GetCurrencySymbolAsync()} بنجاح.";
        return RedirectToAction("Receipt", new { id = payment.PaymentId });
    }

    /// <summary>
    /// Printable receipt (سند قبض) for a single payment, with a public verification QR and a
    /// WhatsApp share link. Rendered on its own print-friendly layout.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Receipt(int id)
    {
        if (!User.HasAnyPermission(AdminPermissions.ManagePayments, AdminPermissions.ViewPayments)) return Forbid();
        var payment = await _db.Payments
            .Include(p => p.Invoice).ThenInclude(i => i!.Registration)
            .FirstOrDefaultAsync(p => p.PaymentId == id);
        if (payment?.Invoice == null) return NotFound();
        if (!CanAccess(User, payment.Invoice)) return Forbid();

        // A cancelled payment's receipt is void: its QR/link no longer verifies, so the voucher must
        // not be printable either (it would print a dead link).
        if (payment.IsCancelled)
        {
            TempData["Error"] = "سند هذه الدفعة مُبطل لأن الدفعة ملغاة.";
            return RedirectToAction("Details", "Invoices", new { id = payment.InvoiceId });
        }

        if (string.IsNullOrWhiteSpace(payment.PublicId))
        {
            await _ledger.EnsurePaymentPublicIdAsync(payment);
            await _db.SaveChangesAsync();
        }

        ViewBag.VerificationUrl = _receipts.BuildVerificationUrl(payment.PublicId!, GetPublicBaseUrl());
        ViewBag.QrDataUri = _receipts.BuildQrDataUri((string)ViewBag.VerificationUrl);
        ViewBag.WhatsAppLink = WhatsAppLinkBuilder.BuildLink(payment.Invoice.TraineePhone,
            WhatsAppLinkBuilder.BuildReceiptMessage(
                InstitutionName, "سند قبض", payment.ReferenceNumber ?? $"P-{payment.PaymentId}",
                payment.Invoice.TraineeName, payment.Invoice.CourseName, payment.Amount,
                payment.Invoice.RemainingAmount, (string)ViewBag.VerificationUrl,
                await _settings.GetCurrencySymbolAsync()));
        return View(payment);
    }

    /// <summary>
    /// Messages the trainee their receipt over WhatsApp, when the channel and the receipt event are
    /// both on. Delivery is queued, so a slow or offline WAHA never delays the payment: this method
    /// only writes the notification row.
    /// </summary>
    private async Task NotifyReceiptAsync(Payment payment, Invoice invoice)
    {
        if (string.IsNullOrWhiteSpace(invoice.TraineePhone)) return;

        try
        {
            if (!await _whatsApp.IsEventEnabledAsync(WhatsAppEvent.PaymentReceipt)) return;

            if (string.IsNullOrWhiteSpace(payment.PublicId))
            {
                await _ledger.EnsurePaymentPublicIdAsync(payment);
                await _db.SaveChangesAsync();
            }

            var message = WhatsAppLinkBuilder.BuildReceiptMessage(
                InstitutionName,
                "سند قبض",
                payment.ReferenceNumber ?? $"P-{payment.PaymentId}",
                invoice.TraineeName,
                invoice.CourseName,
                payment.Amount,
                invoice.RemainingAmount,
                _receipts.BuildVerificationUrl(payment.PublicId!, GetPublicBaseUrl()),
                await _settings.GetCurrencySymbolAsync());

            await _notify.SendAsync(
                invoice.TraineeName,
                invoice.TraineePhone,
                null,
                "PaymentReceipt",
                message,
                "WhatsApp",
                "Payment",
                payment.PaymentId);
        }
        catch (Exception ex)
        {
            // The payment is already committed; a failed notification must never turn a collected
            // payment into an error page.
            _logger.LogWarning(ex, "Could not queue the WhatsApp receipt for payment {PaymentId}", payment.PaymentId);
        }
    }

    /// <summary>Takes an exclusive row lock so concurrent payments on one invoice serialise.</summary>
    private async Task LockInvoiceRowAsync(int invoiceId)
    {
        var connection = _db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = _db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "SELECT `InvoiceId` FROM `Invoices` WHERE `InvoiceId` = @id FOR UPDATE";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@id";
        parameter.Value = invoiceId;
        command.Parameters.Add(parameter);
        await command.ExecuteScalarAsync();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(int id, string? reason)
    {
        if (!HasPermission("manage-payments")) return Forbid();

        // A double-submit (or a re-post of the same form) must not reverse the custody twice: the
        // row lock plus the already-cancelled guard makes the reversal idempotent.
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockPaymentRowAsync(id);
        var payment = await _db.Payments.Include(p => p.Invoice).ThenInclude(i => i!.Registration).FirstOrDefaultAsync(p => p.PaymentId == id);
        if (payment == null) return NotFound();
        if (payment.Invoice == null || !CanAccess(User, payment.Invoice)) return Forbid();

        if (payment.IsCancelled)
        {
            await transaction.RollbackAsync();
            TempData["Success"] = "تم إلغاء الدفعة بنجاح.";
            return RedirectToAction("Details", "Invoices", new { id = payment.InvoiceId });
        }

        if (await _periods.IsLockedAsync(payment.PaymentDate))
        {
            await transaction.RollbackAsync();
            TempData["Error"] = await _periods.BlockedMessageAsync(payment.PaymentDate);
            return RedirectToAction("Details", "Invoices", new { id = payment.InvoiceId });
        }

        payment.IsCancelled = true;
        payment.CancellationReason = reason;

        // The receipt voucher is void with the payment: clearing its public id makes the printed QR
        // and the /r/{id} verification link stop resolving, so a refunded receipt can never verify.
        _ledger.VoidPaymentReceipt(payment);

        // Cancelling a collection reverses it in the collector's custody and is audited.
        var collector = await ResolveCollectorAsync(payment.RecordedBy);
        if (collector.HasValue)
            _ledger.AddCustodyEntry(collector.Value, -payment.Amount, CustodyEntryTypes.Adjustment,
                User.Identity?.Name ?? "System", nameof(Payment), payment.PaymentId, payment.ReferenceNumber,
                $"إلغاء دفعة على الفاتورة {payment.Invoice.InvoiceNumber}");

        _ledger.AddAudit(User.Identity?.Name ?? "", FinancialActionTypes.Cancel, payment.Amount,
            referenceType: nameof(Payment), referenceId: payment.PaymentId,
            referenceNumber: payment.ReferenceNumber,
            details: $"إلغاء دفعة — السبب: {reason ?? "-"}");

        await _db.SaveChangesAsync();
        await RecomputeInvoiceAsync(payment.Invoice);
        await _db.SaveChangesAsync();
        await _audit.LogAsync(User.Identity?.Name ?? "", "Cancel", "Payment", id, null, $"Reason: {reason}");
        await transaction.CommitAsync();

        TempData["Success"] = "تم إلغاء الدفعة بنجاح.";
        return RedirectToAction("Details", "Invoices", new { id = payment.InvoiceId });
    }

    /// <summary>Takes an exclusive row lock so concurrent cancels of one payment serialise.</summary>
    private async Task LockPaymentRowAsync(int paymentId)
    {
        var connection = _db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = _db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "SELECT `PaymentId` FROM `Payments` WHERE `PaymentId` = @id FOR UPDATE";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@id";
        parameter.Value = paymentId;
        command.Parameters.Add(parameter);
        await command.ExecuteScalarAsync();
    }

    /// <summary>Finds the user who recorded a payment, so its reversal debits the right custody.</summary>
    private Task<int?> ResolveCollectorAsync(string? recordedBy)
    {
        if (string.IsNullOrWhiteSpace(recordedBy)) return Task.FromResult<int?>(null);
        return _db.Users.Where(u => u.FullName == recordedBy || u.Username == recordedBy)
            .Select(u => (int?)u.UserId).FirstOrDefaultAsync();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        if (!HasPermission("manage-payments")) return Forbid();
        var payment = await _db.Payments.Include(p => p.Invoice).ThenInclude(i => i!.Registration).FirstOrDefaultAsync(p => p.PaymentId == id);
        if (payment == null) return NotFound();
        if (payment.Invoice == null || !CanAccess(User, payment.Invoice)) return Forbid();

        if (await _periods.IsLockedAsync(payment.PaymentDate))
        {
            TempData["Error"] = await _periods.BlockedMessageAsync(payment.PaymentDate);
            return RedirectToAction("Details", "Invoices", new { id = payment.InvoiceId });
        }

        var invoiceId = payment.InvoiceId;
        var invoice = payment.Invoice;
        var amount = payment.Amount;

        // Removing a collection also reverses it in the collector's custody and is audited. The row is
        // deleted, so its public receipt id goes with it and the /r/{id} link stops resolving.
        var collector = await ResolveCollectorAsync(payment.RecordedBy);
        if (collector.HasValue)
            _ledger.AddCustodyEntry(collector.Value, -amount, CustodyEntryTypes.Adjustment,
                User.Identity?.Name ?? "System", nameof(Payment), payment.PaymentId, payment.ReferenceNumber,
                $"حذف دفعة على الفاتورة {invoice.InvoiceNumber}");

        _ledger.AddAudit(User.Identity?.Name ?? "", FinancialActionTypes.Cancel, amount,
            referenceType: nameof(Payment), referenceId: payment.PaymentId,
            referenceNumber: payment.ReferenceNumber, details: $"حذف دفعة على الفاتورة {invoice.InvoiceNumber}");

        _db.Payments.Remove(payment);
        await _db.SaveChangesAsync();
        await RecomputeInvoiceAsync(invoice);
        await _db.SaveChangesAsync();
        await _audit.LogAsync(User.Identity?.Name ?? "", "Delete", "Payment", id, null, $"Deleted payment: {amount} ريال");

        TempData["Success"] = "تم حذف الدفعة بنجاح.";
        return RedirectToAction("Details", "Invoices", new { id = invoiceId });
    }

    public async Task<IActionResult> ExportXlsx(string? search, DateTime? dateFrom, DateTime? dateTo, string? method)
    {
        if (!User.HasAnyPermission(AdminPermissions.ManagePayments, AdminPermissions.ViewPayments)) return Forbid();
        var query = _db.Payments.Include(p => p.Invoice).ThenInclude(i => i!.Registration).InScope(User).AsQueryable();
        if (!string.IsNullOrEmpty(search))
            query = query.Where(p => p.Invoice!.InvoiceNumber.Contains(search) || p.Invoice.TraineeName.Contains(search) || p.PaymentMethod.Contains(search) || p.RecordedBy!.Contains(search));
        if (dateFrom.HasValue) query = query.Where(p => p.PaymentDate >= dateFrom.Value);
        if (dateTo.HasValue) query = query.Where(p => p.PaymentDate <= dateTo.Value.AddDays(1));
        if (!string.IsNullOrEmpty(method)) query = query.Where(p => p.PaymentMethod == method);
        var list = await query.OrderByDescending(p => p.PaymentDate).ToListAsync();

        using var export = new ExcelExport("الدفعات",
            "رقم الفاتورة", "اسم الطالب بالعربية", "اسم الطالب بالإنجليزية", "المبلغ",
            "طريقة الدفع", "التاريخ", "الموظف", "ملاحظات");

        foreach (var p in list)
        {
            export.WriteRow(
                p.Invoice?.InvoiceNumber,
                p.Invoice?.TraineeNameArabic ?? p.Invoice?.TraineeName,
                p.Invoice?.TraineeNameEnglish ?? p.Invoice?.TraineeName,
                p.Amount,
                ExcelLabels.PaymentMethod(p.PaymentMethod),
                p.PaymentDate.ToString("yyyy-MM-dd"),
                p.RecordedBy,
                p.Notes);
        }

        return export.Build("payments");
    }

    /// <summary>
    /// Recomputes <c>PaidAmount</c> and the status from the invoice's active payments minus its
    /// refunds. Deriving the balance from the ledger (rather than adding/subtracting the delta)
    /// keeps it correct even if an earlier write failed or a payment was cancelled twice.
    /// </summary>
    private async Task RecomputeInvoiceAsync(Invoice invoice)
    {
        var paid = await _db.Payments
            .Where(p => p.InvoiceId == invoice.InvoiceId && !p.IsCancelled)
            .SumAsync(p => (decimal?)p.Amount) ?? 0m;
        var refunded = await _db.Refunds
            .Where(r => r.InvoiceId == invoice.InvoiceId && r.Status == RefundStatus.Approved)
            .SumAsync(r => (decimal?)r.Amount) ?? 0m;
        var net = paid - refunded;

        invoice.PaidAmount = net;
        invoice.Status = invoice.Status == "Cancelled"
            ? "Cancelled"
            : invoice.TotalAmount <= 0 ? "Paid"
            : net >= invoice.TotalAmount ? "Paid"
            : net > 0 ? "PartiallyPaid"
            : "Unpaid";
    }
}
