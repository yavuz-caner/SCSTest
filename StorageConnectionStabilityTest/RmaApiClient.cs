using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace StorageConnectionStabilityTest;

internal sealed class RmaApiClient
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    }) { Timeout = TimeSpan.FromSeconds(20) };

    internal static Uri GetBaseUri(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Sunucu için HTTPS adresi girin. HTTP yalnızca bu bilgisayarda (localhost) kullanılabilir.");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    private static HttpRequestMessage Request(Uri server, HttpMethod method, string path, string token)
    {
        if (token.Length < 3 || token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new InvalidOperationException("RMAERP entegrasyon anahtarını girin.");
        var request = new HttpRequestMessage(method, new Uri(server, "api/v1/service-tests/" + path));
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private static void Check(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw new InvalidOperationException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Anahtar reddedildi. RMAERP entegrasyon anahtarını kontrol edin.",
            HttpStatusCode.Forbidden => "Bu anahtarın test entegrasyonu yetkisi yok.",
            HttpStatusCode.NotFound => "Adres veya servis kalemi bulunamadı. API adresi ve kalemin durumunu kontrol edin.",
            HttpStatusCode.Conflict => "RMAERP sonucu kabul etmedi: servis kalemi kapalı veya gönderim kimliği çakışıyor.",
            HttpStatusCode.UnprocessableEntity => "RMAERP bilgileri kabul etmedi. Alanları kontrol edin.",
            HttpStatusCode.TooManyRequests => "Çok fazla istek gönderildi. Biraz bekleyip tekrar deneyin.",
            _ => $"RMAERP HTTP {(int)response.StatusCode} döndürdü. Sunucu adresini ve API durumunu kontrol edin.",
        });
    }

    internal static async Task<IReadOnlyList<RmaItem>> FindAsync(Uri server, string token, string field, string value)
    {
        if (field != "serial" && field != "receipt_id" && field != "item_id")
            throw new ArgumentException("Geçersiz arama türü.");
        using var request = Request(server, HttpMethod.Get, "items?" + field + "=" + Uri.EscapeDataString(value), token);
        using var response = await Http.SendAsync(request);
        Check(response);
        var result = await response.Content.ReadFromJsonAsync<RmaItems>();
        return result?.Items ?? throw new InvalidOperationException("RMAERP geçerli bir servis kalemi listesi döndürmedi.");
    }

    internal static async Task<long> SendAsync(Uri server, string token, long itemId, Guid runId, string name, string stage, string outcome, string result)
    {
        using var request = Request(server, HttpMethod.Post, "items/" + itemId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/results", token);
        request.Content = JsonContent.Create(new { run_id = runId, name, stage, outcome, result });
        using var response = await Http.SendAsync(request);
        Check(response);
        var saved = await response.Content.ReadFromJsonAsync<RmaSaved>();
        if (saved is null || saved.ResultId <= 0 || saved.RunId != runId)
            throw new InvalidOperationException("RMAERP kayıt onayını doğrulayamadı. Aynı bilgilerle tekrar deneyin.");
        return saved.ResultId;
    }
}

internal sealed record RmaItems([property: JsonPropertyName("items")] List<RmaItem> Items);
internal sealed record RmaProduct([property: JsonPropertyName("name")] string? Name, [property: JsonPropertyName("model")] string? Model);
internal sealed record RmaItem(
    [property: JsonPropertyName("item_id")] long ItemId,
    [property: JsonPropertyName("receipt_id")] long ReceiptId,
    [property: JsonPropertyName("serial_number")] string? Serial,
    [property: JsonPropertyName("product")] RmaProduct? Product)
{
    public override string ToString() => $"Servis #{ReceiptId} / Kalem #{ItemId} • {Product?.Name} {Product?.Model} • Seri: {Serial ?? "—"}";
}
internal sealed record RmaSaved(
    [property: JsonPropertyName("result_id")] long ResultId,
    [property: JsonPropertyName("run_id")] Guid RunId);
