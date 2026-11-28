using System.Text.Json;

namespace ECert.Services;

/// <summary>Live state of the WAHA session that holds the linked number.</summary>
public sealed record WahaSessionInfo(bool Ok, string Status, string? Phone, string? Error)
{
    public static WahaSessionInfo Failed(string error) => new(false, "UNKNOWN", null, error);
}

public sealed record WahaSendResult(bool Ok, string? MessageId, string? Error);
public sealed record WahaPairingCodeResult(bool Ok, string? Code, string? Error);
public sealed record WahaQrResult(bool Ok, byte[]? Content, string? Error);
public sealed record WahaProbeResult(bool Ok, string? Version, string? Error);

/// <summary>
/// Thin client over the WAHA (WhatsApp HTTP API) endpoints. The connection is passed in on every
/// call — it is read from the settings page — so the client holds no configuration of its own and
/// can talk to a compose sidecar or an external HTTPS host without a restart.
/// </summary>
public interface IWahaService
{
    /// <summary>Turns a typed phone number into WAHA's <c>9677…@c.us</c> chat id.</summary>
    string FormatChatId(string phoneNumber);

    Task<WahaSessionInfo> GetSessionAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default);
    Task<WahaSessionInfo> StartSessionAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default);
    Task<bool> StopSessionAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default);
    Task<bool> LogoutSessionAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default);
    Task<WahaQrResult> GetQrImageAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default);
    Task<WahaPairingCodeResult> RequestPairingCodeAsync(WhatsAppConnection connection, string phoneNumber, CancellationToken cancellationToken = default);
    Task<WahaSendResult> SendTextAsync(WhatsAppConnection connection, string phoneNumber, string message, CancellationToken cancellationToken = default);
    Task<bool> StartTypingAsync(WhatsAppConnection connection, string chatId, CancellationToken cancellationToken = default);
    Task<bool> StopTypingAsync(WhatsAppConnection connection, string chatId, CancellationToken cancellationToken = default);
    Task<WahaProbeResult> ProbeAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default);
}

public sealed class WahaService : IWahaService
{
    private readonly HttpClient _http;

    public WahaService(HttpClient http) => _http = http;

    /// <summary>
    /// Digits only, without the international <c>00</c> prefix, suffixed with <c>@c.us</c>. A value
    /// that already looks like a chat id is returned untouched so callers can pass either form.
    /// </summary>
    public string FormatChatId(string phoneNumber)
    {
        var value = (phoneNumber ?? string.Empty).Trim();
        if (value.Contains('@')) return value;

        var digits = Digits(value);
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        return digits.Length == 0 ? string.Empty : digits + "@c.us";
    }

    public async Task<WahaSessionInfo> GetSessionAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default)
    {
        if (!connection.HasCredentials) return WahaSessionInfo.Failed("لم تُضبط خدمة واتساب بعد.");

        try
        {
            using var request = Build(HttpMethod.Get, connection, $"api/sessions/{Session(connection)}");
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new WahaSessionInfo(true, "NOT_FOUND", null, null);
            if (!response.IsSuccessStatusCode)
                return WahaSessionInfo.Failed(await DescribeAsync(response, cancellationToken));

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusElement) ? statusElement.GetString() : null;
            var phone = root.TryGetProperty("me", out var me) && me.ValueKind == JsonValueKind.Object
                && me.TryGetProperty("id", out var id) ? NullIfEmpty(Digits(id.GetString())) : null;

            return new WahaSessionInfo(true, status ?? "UNKNOWN", phone, null);
        }
        catch (Exception ex)
        {
            return WahaSessionInfo.Failed(Explain(ex));
        }
    }

    public async Task<WahaSessionInfo> StartSessionAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default)
    {
        if (!connection.HasCredentials) return WahaSessionInfo.Failed("لم تُضبط خدمة واتساب بعد.");

        var current = await GetSessionAsync(connection, cancellationToken);
        if (!current.Ok) return current;

        // WAHA refuses to start a session that is already running; a session stuck in FAILED has to
        // be deleted first, otherwise the QR screen would never refresh after a failed attempt.
        if (current.Status is not ("STOPPED" or "NOT_FOUND"))
        {
            if (current.Status != "FAILED") return current;
            await DeleteSessionAsync(connection, cancellationToken);
        }

        var result = await PostAsync(connection, "api/sessions/start", new { name = Session(connection) }, cancellationToken);
        if (!result.Ok) return WahaSessionInfo.Failed(result.Error ?? "تعذر بدء الجلسة.");

        return await GetSessionAsync(connection, cancellationToken);
    }

    public async Task<bool> StopSessionAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default)
    {
        if (!connection.HasCredentials) return false;
        var result = await PostAsync(connection, $"api/sessions/{Session(connection)}/stop", new { }, cancellationToken);
        return result.Ok;
    }

    public async Task<bool> LogoutSessionAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default)
    {
        if (!connection.HasCredentials) return false;

        var result = await PostAsync(connection, $"api/sessions/{Session(connection)}/logout", new { }, cancellationToken);
        if (!result.Ok) return false;

        // WAHA restarts the session on its own right after a logout and immediately shows a fresh
        // QR, which reads as "still linked" on the page; stopping it makes the state honest.
        await StopSessionAsync(connection, cancellationToken);
        return true;
    }

    public async Task<WahaQrResult> GetQrImageAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default)
    {
        if (!connection.HasCredentials) return new WahaQrResult(false, null, "لم تُضبط خدمة واتساب بعد.");

        try
        {
            using var request = Build(HttpMethod.Get, connection, $"api/{Session(connection)}/auth/qr?format=image");
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WahaQrResult(false, null, await DescribeAsync(response, cancellationToken));

            var contentType = response.Content.Headers.ContentType?.MediaType;
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (contentType is not null && !contentType.StartsWith("image", StringComparison.OrdinalIgnoreCase))
                return new WahaQrResult(false, null, "الخدمة لم تُرجع صورة رمز.");

            return new WahaQrResult(true, bytes, null);
        }
        catch (Exception ex)
        {
            return new WahaQrResult(false, null, Explain(ex));
        }
    }

    public async Task<WahaPairingCodeResult> RequestPairingCodeAsync(WhatsAppConnection connection, string phoneNumber, CancellationToken cancellationToken = default)
    {
        if (!connection.HasCredentials) return new WahaPairingCodeResult(false, null, "لم تُضبط خدمة واتساب بعد.");

        var digits = Digits(phoneNumber);
        if (digits.Length < 8)
            return new WahaPairingCodeResult(false, null, "أدخل رقم الهاتف بالصيغة الدولية دون علامة + (مثال: 967771234567).");

        try
        {
            using var request = Build(HttpMethod.Post, connection, $"api/{Session(connection)}/auth/request-code");
            request.Content = JsonContent(new { phoneNumber = digits });
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WahaPairingCodeResult(false, null, await DescribeAsync(response, cancellationToken));

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var code = document.RootElement.TryGetProperty("code", out var codeElement) ? codeElement.GetString() : null;
            return string.IsNullOrWhiteSpace(code)
                ? new WahaPairingCodeResult(false, null, "لم تُرجع الخدمة كود اقتران.")
                : new WahaPairingCodeResult(true, code, null);
        }
        catch (Exception ex)
        {
            return new WahaPairingCodeResult(false, null, Explain(ex));
        }
    }

    public async Task<WahaSendResult> SendTextAsync(WhatsAppConnection connection, string phoneNumber, string message, CancellationToken cancellationToken = default)
    {
        if (!connection.HasCredentials) return new WahaSendResult(false, null, "لم تُضبط خدمة واتساب بعد.");

        var chatId = FormatChatId(phoneNumber);
        if (chatId.Length <= "@c.us".Length)
            return new WahaSendResult(false, null, "رقم الهاتف غير صالح.");

        try
        {
            using var request = Build(HttpMethod.Post, connection, "api/sendText");
            request.Content = JsonContent(new { session = Session(connection), chatId, text = message });
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WahaSendResult(false, null, await DescribeAsync(response, cancellationToken));

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var id = root.TryGetProperty("id", out var idElement)
                ? (idElement.ValueKind == JsonValueKind.Object && idElement.TryGetProperty("_serialized", out var serialized)
                    ? serialized.GetString()
                    : idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null)
                : null;

            return new WahaSendResult(true, id, null);
        }
        catch (Exception ex)
        {
            return new WahaSendResult(false, null, Explain(ex));
        }
    }

    public async Task<bool> StartTypingAsync(WhatsAppConnection connection, string chatId, CancellationToken cancellationToken = default)
    {
        var result = await PostAsync(connection, "api/startTyping", new { session = Session(connection), chatId }, cancellationToken);
        return result.Ok;
    }

    public async Task<bool> StopTypingAsync(WhatsAppConnection connection, string chatId, CancellationToken cancellationToken = default)
    {
        var result = await PostAsync(connection, "api/stopTyping", new { session = Session(connection), chatId }, cancellationToken);
        return result.Ok;
    }

    public async Task<WahaProbeResult> ProbeAsync(WhatsAppConnection connection, CancellationToken cancellationToken = default)
    {
        if (!connection.HasCredentials) return new WahaProbeResult(false, null, "لم تُضبط خدمة واتساب بعد.");

        try
        {
            using var request = Build(HttpMethod.Get, connection, "api/version");
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new WahaProbeResult(false, null, await DescribeAsync(response, cancellationToken));

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            try
            {
                using var document = JsonDocument.Parse(body);
                var version = document.RootElement.TryGetProperty("version", out var versionElement)
                    ? versionElement.GetString()
                    : body.Trim();
                return new WahaProbeResult(true, version, null);
            }
            catch (JsonException)
            {
                return new WahaProbeResult(true, body.Trim(), null);
            }
        }
        catch (Exception ex)
        {
            return new WahaProbeResult(false, null, Explain(ex));
        }
    }

    private async Task DeleteSessionAsync(WhatsAppConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            using var request = Build(HttpMethod.Delete, connection, $"api/sessions/{Session(connection)}");
            using var response = await _http.SendAsync(request, cancellationToken);
        }
        catch
        {
            // Best effort: the start call below reports the real problem to the caller.
        }
    }

    private async Task<(bool Ok, string? Error)> PostAsync(
        WhatsAppConnection connection, string path, object payload, CancellationToken cancellationToken)
    {
        if (!connection.HasCredentials) return (false, "لم تُضبط خدمة واتساب بعد.");

        try
        {
            using var request = Build(HttpMethod.Post, connection, path);
            request.Content = JsonContent(payload);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode) return (true, null);
            return (false, await DescribeAsync(response, cancellationToken));
        }
        catch (Exception ex)
        {
            return (false, Explain(ex));
        }
    }

    private HttpRequestMessage Build(HttpMethod method, WhatsAppConnection connection, string path)
    {
        var request = new HttpRequestMessage(method, $"{connection.BaseUrl}/{path}");
        if (!string.IsNullOrWhiteSpace(connection.ApiKey))
            request.Headers.TryAddWithoutValidation("X-Api-Key", connection.ApiKey);
        return request;
    }

    private static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static string Session(WhatsAppConnection connection) =>
        string.IsNullOrWhiteSpace(connection.SessionName) ? "default" : connection.SessionName;

    // ASCII digits only: numbers typed with Arabic-Indic numerals would otherwise reach WAHA as a
    // chat id it cannot resolve.
    private static string Digits(string? value) =>
        value is null ? string.Empty : new string(value.TakeWhile(c => c != '@').Where(c => c is >= '0' and <= '9').ToArray());

    private static async Task<string> DescribeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var detail = body.Length > 300 ? body[..300] : body;
        return string.IsNullOrWhiteSpace(detail)
            ? $"رفضت خدمة WAHA الطلب ({(int)response.StatusCode})."
            : $"رفضت خدمة WAHA الطلب ({(int)response.StatusCode}): {detail}";
    }

    private static string Explain(Exception exception) => exception switch
    {
        TaskCanceledException or OperationCanceledException => "انتهت مهلة الاتصال بخدمة WAHA.",
        HttpRequestException => "تعذر الوصول إلى خدمة WAHA — تحقق من الرابط ومن أن الخدمة تعمل.",
        _ => "خطأ غير متوقع أثناء الاتصال بخدمة WAHA."
    };
}
