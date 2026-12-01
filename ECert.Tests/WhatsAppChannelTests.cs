using System.Net;
using ECert.Data;
using ECert.Services;
using ECert.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ECert.Tests;

/// <summary>
/// The WhatsApp channel: the settings tab and its super-admin guard, the additive settings
/// migration, URL normalisation, and the queue that carries a notification from
/// <see cref="NotificationService"/> to WAHA. WAHA itself is never contacted for real — the tests
/// point the stored URL at a closed port so the failure path and its write-back are exercised.
/// </summary>
[Collection(AppCollection.Name)]
public class WhatsAppChannelTests
{
    private const string UserPassword = "User@12345";
    private readonly AppFixture _fixture;

    public WhatsAppChannelTests(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Whatsapp_tab_is_in_the_settings_area_and_super_admin_only()
    {
        var admin = await SignInAdminAsync();
        Assert.True(await admin.CanOpenAsync("/WhatsAppSettings"));

        var html = await admin.GetStringAsync("/WhatsAppSettings");
        Assert.Contains("href=\"/WhatsAppSettings\"", html);

        var limited = await CreateUserWithRoleAsync(new[] { AdminPermissions.ManageRegistrations });
        Assert.False(await limited.CanOpenAsync("/WhatsAppSettings"));
    }

    [Fact]
    public async Task Saving_settings_normalises_the_url_and_never_echoes_the_key()
    {
        var admin = await SignInAdminAsync();

        try
        {
            var response = await admin.PostFormAsync("/WhatsAppSettings", "/WhatsAppSettings/Save", new Dictionary<string, string>
            {
                ["Enabled"] = "true",
                ["BaseUrl"] = " https://waha.example.com/ ",
                ["SessionName"] = "default",
                ["MinIntervalSeconds"] = "3",
                ["MaxIntervalSeconds"] = "7",
                ["newApiKey"] = "key-do-not-echo-42"
            });
            response.EnsureSuccessStatusCode();

            var html = await admin.GetStringAsync("/WhatsAppSettings");
            Assert.Contains("value=\"https://waha.example.com\"", html);
            Assert.DoesNotContain("key-do-not-echo-42", html);
        }
        finally
        {
            await _fixture.Factory.ExecuteRawAsync(
                "UPDATE WhatsAppSettings SET Enabled=0, BaseUrl=NULL, ApiKey=NULL, MinIntervalSeconds=5, MaxIntervalSeconds=12 WHERE WhatsAppSettingsId=1");
        }
    }

    [Fact]
    public async Task Saving_rejects_a_url_without_http_scheme()
    {
        var admin = await SignInAdminAsync();

        var response = await admin.PostFormAsync("/WhatsAppSettings", "/WhatsAppSettings/Save", new Dictionary<string, string>
        {
            ["BaseUrl"] = "waha:3000",
            ["SessionName"] = "default",
            ["MinIntervalSeconds"] = "5",
            ["MaxIntervalSeconds"] = "12"
        });
        response.EnsureSuccessStatusCode();

        var stored = await _fixture.Factory.ScalarAsync(
            "SELECT BaseUrl FROM WhatsAppSettings WHERE WhatsAppSettingsId = 1");
        Assert.NotEqual("waha:3000", stored as string);
    }

    [Fact]
    public async Task Settings_table_and_singleton_row_are_created_by_the_migration()
    {
        Assert.True(await _fixture.Factory.TableExistsAsync("WhatsAppSettings"));

        var rows = await _fixture.Factory.ScalarAsync(
            "SELECT COUNT(*) FROM WhatsAppSettings WHERE WhatsAppSettingsId = 1");
        Assert.Equal(1L, Convert.ToInt64(rows));
    }

    [Fact]
    public async Task A_whatsapp_notification_is_queued_then_failed_when_waha_is_unreachable()
    {
        // Port 9 (discard) is closed inside the app container: the client fails fast and the worker
        // must record the failure on the notification row instead of leaving it "Queued" forever.
        await _fixture.Factory.ExecuteRawAsync(
            "UPDATE WhatsAppSettings SET Enabled=1, BaseUrl='http://127.0.0.1:9', ApiKey='test-key', SessionName='default' WHERE WhatsAppSettingsId=1");

        int notificationId;
        try
        {
            using var scope = _fixture.Factory.Services.CreateScope();
            var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();
            var db = scope.ServiceProvider.GetRequiredService<ECertDbContext>();

            await notifications.SendAsync("متدرب اختبار", "967700000000", null, "WhatsAppTest", "نص الاختبار", "WhatsApp");

            var queued = await db.Notifications.AsNoTracking()
                .Where(n => n.Channel == "WhatsApp")
                .OrderByDescending(n => n.NotificationId)
                .FirstAsync();
            notificationId = queued.NotificationId;
            // The worker may already have picked the job up, so the immediate state is either still
            // queued or already failed — never "Sent".
            Assert.Contains(queued.Status, new[] { "Queued", "Failed" });
            Assert.Null(queued.SentAt);

            var deadline = DateTime.UtcNow.AddSeconds(30);
            string? status = null;
            while (DateTime.UtcNow < deadline)
            {
                status = await _fixture.Factory.ScalarAsync(
                    $"SELECT Status FROM Notifications WHERE NotificationId = {notificationId}") as string;
                if (status is not ("Queued" or "Pending")) break;
                await Task.Delay(250);
            }

            Assert.Equal("Failed", status);

            var error = await _fixture.Factory.ScalarAsync(
                $"SELECT ErrorMessage FROM Notifications WHERE NotificationId = {notificationId}") as string;
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            await _fixture.Factory.ExecuteRawAsync(
                "UPDATE WhatsAppSettings SET Enabled=0, BaseUrl=NULL, ApiKey=NULL WHERE WhatsAppSettingsId=1");
        }
    }

    [Fact]
    public async Task Sms_notifications_switch_to_whatsapp_when_the_channel_is_enabled()
    {
        await _fixture.Factory.ExecuteRawAsync(
            "UPDATE WhatsAppSettings SET Enabled=1, BaseUrl='http://127.0.0.1:9', ApiKey='test-key' WHERE WhatsAppSettingsId=1");

        try
        {
            using var scope = _fixture.Factory.Services.CreateScope();
            var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();
            var db = scope.ServiceProvider.GetRequiredService<ECertDbContext>();

            await notifications.SendAsync("متدرب اختبار", "967700000001", null, "RegistrationAccepted", "نص الاختبار", "SMS");

            var row = await db.Notifications.AsNoTracking()
                .OrderByDescending(n => n.NotificationId)
                .FirstAsync();
            Assert.Equal("WhatsApp", row.Channel);
        }
        finally
        {
            await _fixture.Factory.ExecuteRawAsync(
                "UPDATE WhatsAppSettings SET Enabled=0, BaseUrl=NULL, ApiKey=NULL WHERE WhatsAppSettingsId=1");
        }
    }

    [Fact]
    public async Task Recording_a_payment_queues_the_receipt_to_the_trainee()
    {
        await EnableChannelAsync(("NotifyPaymentReceipts", 1));

        var invoiceId = await _fixture.Factory.CreateInvoiceAsync(500m);
        await _fixture.Factory.ExecuteRawAsync(
            $"UPDATE Invoices SET TraineePhone='967700000010', TraineeName='متدرب سند' WHERE InvoiceId={invoiceId}");

        try
        {
            var admin = await SignInAdminAsync();
            var response = await admin.PostFormAsync($"/Payments/Add?invoiceId={invoiceId}", "/Payments/Add", new Dictionary<string, string>
            {
                ["InvoiceId"] = invoiceId.ToString(),
                ["Amount"] = "150",
                ["PaymentMethod"] = "Cash",
                ["Notes"] = "اختبار سند القبض"
            });
            Assert.Equal("/Payments/Receipt/" + await LatestPaymentIdAsync(invoiceId),
                response.RequestMessage?.RequestUri?.AbsolutePath);

            var notification = await ReceiptNotificationAsync(await LatestPaymentIdAsync(invoiceId));
            Assert.NotNull(notification);
            Assert.Equal("WhatsApp", notification!["Channel"]);
            Assert.Equal("PaymentReceipt", notification["NotificationType"]);
            Assert.Contains("سند قبض", notification["Message"] as string);
            Assert.Contains("150.00", notification["Message"] as string);
        }
        finally
        {
            await DisableChannelAsync();
        }
    }

    [Fact]
    public async Task Recording_a_payment_leaves_no_message_when_the_receipt_event_is_off()
    {
        await EnableChannelAsync(("NotifyPaymentReceipts", 0));

        var invoiceId = await _fixture.Factory.CreateInvoiceAsync(300m);
        await _fixture.Factory.ExecuteRawAsync(
            $"UPDATE Invoices SET TraineePhone='967700000011' WHERE InvoiceId={invoiceId}");

        try
        {
            var admin = await SignInAdminAsync();
            await admin.PostFormAsync($"/Payments/Add?invoiceId={invoiceId}", "/Payments/Add", new Dictionary<string, string>
            {
                ["InvoiceId"] = invoiceId.ToString(),
                ["Amount"] = "50",
                ["PaymentMethod"] = "Cash"
            });

            var paymentId = await LatestPaymentIdAsync(invoiceId);
            Assert.Null(await ReceiptNotificationAsync(paymentId));
        }
        finally
        {
            await DisableChannelAsync();
        }
    }

    [Fact]
    public async Task The_two_trader_messages_carry_the_verification_link_and_the_amounts()
    {
        var receipt = WhatsAppLinkBuilder.BuildReceiptMessage(
            "مركز التدريب", "سند قبض", "R-100", "أحمد", "دورة الشبكات",
            150m, 350m, "https://example.com/r/abc?sig=x", "ر.ي");

        Assert.Contains("سند قبض رقم: R-100", receipt);
        Assert.Contains("150.00 ر.ي", receipt);
        Assert.Contains("350.00 ر.ي", receipt);
        Assert.Contains("https://example.com/r/abc?sig=x", receipt);

        var certificate = WhatsAppLinkBuilder.BuildCertificateMessage(
            "مركز التدريب", "أحمد", "دورة الشبكات", "CERT-2026-1", "https://example.com/c/xyz");

        Assert.Contains("رقم الشهادة: CERT-2026-1", certificate);
        Assert.Contains("https://example.com/c/xyz", certificate);
        Assert.Contains("دورة الشبكات", certificate);
    }

    [Fact]
    public async Task Issuing_a_certificate_queues_the_notice_with_its_verification_link()
    {
        await EnableChannelAsync(("NotifyCertificateIssued", 1));

        var courseId = await _fixture.Factory.CreateCourseAsync($"دورة شهادات {Guid.NewGuid():N}"[..24]);
        await _fixture.Factory.ExecuteRawAsync(
            $"UPDATE Courses SET Status='Completed', Price=0 WHERE CourseId={courseId}");
        var invoiceId = await _fixture.Factory.CreateInvoiceForCourseAsync(courseId);
        await _fixture.Factory.ExecuteRawAsync(
            $"UPDATE Invoices SET PaidAmount=TotalAmount, Status='Paid' WHERE InvoiceId={invoiceId}");
        var registrationId = Convert.ToInt32(await _fixture.Factory.ScalarAsync(
            $"SELECT RegistrationId FROM Invoices WHERE InvoiceId={invoiceId}"));

        try
        {
            var admin = await SignInAdminAsync();
            await admin.PostFormAsync("/Certificates/Issue", "/Certificates/IssueBulk", new Dictionary<string, string>
            {
                ["registrationIds[0]"] = registrationId.ToString(),
                ["certificatePrefix"] = "WATEST"
            });

            using var scope = _fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ECertDbContext>();
            var certificate = await db.Certificates.AsNoTracking()
                .FirstOrDefaultAsync(c => c.RegistrationId == registrationId);
            Assert.NotNull(certificate);

            var notification = await db.Notifications.AsNoTracking()
                .Where(n => n.RelatedEntityType == "Certificate" && n.RelatedEntityId == certificate!.CertificateId)
                .OrderByDescending(n => n.NotificationId)
                .FirstOrDefaultAsync();

            Assert.NotNull(notification);
            Assert.Equal("WhatsApp", notification!.Channel);
            Assert.Contains(certificate!.CertificateNumber, notification.Message);
            Assert.Contains("/v/", notification.Message);
            Assert.Contains("sig=", notification.Message);
        }
        finally
        {
            await DisableChannelAsync();
        }
    }

    private async Task EnableChannelAsync(params (string Column, int Value)[] toggles)
    {
        await _fixture.Factory.ExecuteRawAsync(
            "UPDATE WhatsAppSettings SET Enabled=1, BaseUrl='http://127.0.0.1:9', ApiKey='test-key' WHERE WhatsAppSettingsId=1");

        foreach (var (column, value) in toggles)
            await _fixture.Factory.ExecuteRawAsync(
                $"UPDATE WhatsAppSettings SET `{column}`={value} WHERE WhatsAppSettingsId=1");
    }

    private async Task DisableChannelAsync() =>
        await _fixture.Factory.ExecuteRawAsync(
            "UPDATE WhatsAppSettings SET Enabled=0, BaseUrl=NULL, ApiKey=NULL, NotifyPaymentReceipts=1, NotifyCertificateIssued=1 WHERE WhatsAppSettingsId=1");

    private async Task<int> LatestPaymentIdAsync(int invoiceId) =>
        Convert.ToInt32(await _fixture.Factory.ScalarAsync(
            $"SELECT MAX(PaymentId) FROM Payments WHERE InvoiceId={invoiceId}"));

    private async Task<Dictionary<string, object?>?> ReceiptNotificationAsync(int paymentId)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ECertDbContext>();
        var row = await db.Notifications.AsNoTracking()
            .Where(n => n.RelatedEntityType == "Payment" && n.RelatedEntityId == paymentId)
            .OrderByDescending(n => n.NotificationId)
            .FirstOrDefaultAsync();

        return row is null ? null : new Dictionary<string, object?>
        {
            ["Channel"] = row.Channel,
            ["NotificationType"] = row.NotificationType,
            ["Message"] = row.Message
        };
    }

    [Fact]
    public async Task State_changing_endpoints_reject_a_post_without_an_antiforgery_token()
    {
        var admin = await SignInAdminAsync();

        var response = await admin.PostWithoutTokenAsync("/WhatsAppSettings/Start", Array.Empty<KeyValuePair<string, string>>());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("+967 771 234 567", "967771234567@c.us")]
    [InlineData("00967771234567", "967771234567@c.us")]
    [InlineData("967771234567", "967771234567@c.us")]
    [InlineData("967771234567@c.us", "967771234567@c.us")]
    [InlineData(" 967-771-234-567 ", "967771234567@c.us")]
    public void Chat_ids_are_normalised_from_the_forms_users_type(string input, string expected)
    {
        var service = new WahaService(new HttpClient());
        Assert.Equal(expected, service.FormatChatId(input));
    }

    [Fact]
    public void Arabic_indic_digits_do_not_produce_a_chat_id()
    {
        var service = new WahaService(new HttpClient());
        Assert.Equal(string.Empty, service.FormatChatId("٩٦٧٧٧١٢٣٤٥٦٧"));
    }

    private async Task<AppClient> SignInAdminAsync()
    {
        var client = AppClient.Create(_fixture.Factory);
        var landing = await client.LoginAsync("admin", TestAppFactory.AdminPassword);
        Assert.Equal("/Dashboard", landing);
        return client;
    }

    private async Task<AppClient> CreateUserWithRoleAsync(IEnumerable<string> permissionNames)
    {
        var admin = await SignInAdminAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var roleName = $"دور واتساب {suffix}";
        var username = $"whatsapp{suffix}";

        var permissionIds = new List<int>();
        foreach (var name in permissionNames)
            permissionIds.Add(await _fixture.Factory.PermissionIdAsync(name));

        var roleFields = new List<KeyValuePair<string, string>>
        {
            new("RoleName", roleName),
            new("Description", "دور اختبار آلي")
        };
        roleFields.AddRange(permissionIds.Select(id => new KeyValuePair<string, string>("PermissionIds", id.ToString())));

        var roleResponse = await admin.PostFormAsync("/Roles/Create", "/Roles/Create", roleFields);
        roleResponse.EnsureSuccessStatusCode();
        var roleId = await _fixture.Factory.RoleIdAsync(roleName);
        Assert.True(roleId > 0);

        var userFields = new List<KeyValuePair<string, string>>
        {
            new("Username", username),
            new("FullName", "مستخدم اختبار"),
            new("Email", $"{username}@example.com"),
            new("Phone", "0500000000"),
            new("Password", UserPassword),
            new("RoleId", roleId.ToString())
        };

        var userResponse = await admin.PostFormAsync("/Users/Create", "/Users/Create", userFields);
        userResponse.EnsureSuccessStatusCode();
        Assert.True(await _fixture.Factory.UserIdAsync(username) > 0);

        var client = AppClient.Create(_fixture.Factory);
        await client.LoginAsync(username, UserPassword);
        return client;
    }
}
