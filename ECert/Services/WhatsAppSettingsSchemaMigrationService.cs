using ECert.Data;
using Microsoft.EntityFrameworkCore;

namespace ECert.Services;

/// <summary>
/// Creates the <c>WhatsAppSettings</c> table and seeds its singleton row. The migration is
/// additive — no existing table is touched — so it is safe to deploy on a live database that was
/// created before the WhatsApp channel existed.
/// </summary>
public sealed class WhatsAppSettingsSchemaMigrationService
{
    private readonly ECertDbContext _db;

    public WhatsAppSettingsSchemaMigrationService(ECertDbContext db) => _db = db;

    public async Task EnsureAsync()
    {
        await _db.Database.ExecuteSqlRawAsync(@"
CREATE TABLE IF NOT EXISTS `WhatsAppSettings` (
    `WhatsAppSettingsId` INT NOT NULL,
    `Enabled` TINYINT(1) NOT NULL DEFAULT 0,
    `BaseUrl` VARCHAR(300) NULL,
    `ApiKey` VARCHAR(200) NULL,
    `SessionName` VARCHAR(60) NOT NULL DEFAULT 'default',
    `NotifyPaymentReceipts` TINYINT(1) NOT NULL DEFAULT 1,
    `NotifyCertificateIssued` TINYINT(1) NOT NULL DEFAULT 1,
    `MinIntervalSeconds` INT NOT NULL DEFAULT 5,
    `MaxIntervalSeconds` INT NOT NULL DEFAULT 12,
    `UpdatedAt` DATETIME NOT NULL,
    `UpdatedBy` VARCHAR(150) NULL,
    PRIMARY KEY (`WhatsAppSettingsId`)
) CHARACTER SET utf8mb4;");

        // A table created before the event toggles existed keeps its row, so the columns are added
        // first: the seed below inserts into them, and the migration stays additive and re-runnable.
        await EnsureColumnAsync("NotifyPaymentReceipts", "TINYINT(1) NOT NULL DEFAULT 1");
        await EnsureColumnAsync("NotifyCertificateIssued", "TINYINT(1) NOT NULL DEFAULT 1");

        // Seed the row empty: the channel stays off and the page explains both ways of wiring it
        // (a compose service name or an external HTTPS host) until an administrator fills it in.
        await _db.Database.ExecuteSqlRawAsync(@"
INSERT INTO `WhatsAppSettings`
    (`WhatsAppSettingsId`, `Enabled`, `SessionName`, `MinIntervalSeconds`, `MaxIntervalSeconds`,
     `NotifyPaymentReceipts`, `NotifyCertificateIssued`, `UpdatedAt`)
SELECT 1, 0, 'default', 5, 12, 1, 1, NOW()
WHERE NOT EXISTS (SELECT 1 FROM `WhatsAppSettings` WHERE `WhatsAppSettingsId` = 1);");
    }

    private async Task EnsureColumnAsync(string column, string definition)
    {
        var existing = await _db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS `Value` FROM information_schema.COLUMNS " +
            "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'WhatsAppSettings' AND COLUMN_NAME = {0}",
            column).SingleAsync();

        if (existing == 0)
            await _db.Database.ExecuteSqlRawAsync(
                $"ALTER TABLE `WhatsAppSettings` ADD COLUMN `{column}` {definition}");
    }
}
