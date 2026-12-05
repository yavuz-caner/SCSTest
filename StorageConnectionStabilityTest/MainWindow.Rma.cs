using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace StorageConnectionStabilityTest;

public partial class MainWindow
{
    private Uri? _rmaLookupServer;
    private readonly Dictionary<(Uri, long, string, string, string, string), Guid> _rmaRuns = new();
    private bool _rmaBusy;

    private bool _rmaKeyLoaded;

    private void RmaLoadLocalKey(object sender, RoutedEventArgs e)
    {
        if (_rmaKeyLoaded) return;
        _rmaKeyLoaded = true;
        if (!string.Equals(RmaUrl.Text.TrimEnd('/'), "http://localhost", StringComparison.OrdinalIgnoreCase))
            return;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StorageConnectionStabilityTest", "rmaerp-local.key");
        try
        {
            if (!File.Exists(path)) return;
            byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try { RmaToken.Password = Encoding.UTF8.GetString(data); }
            finally { CryptographicOperations.ZeroMemory(data); }
            RmaStatus.Text = "Bu Windows hesabına kayıtlı yerel RMAERP anahtarı hazır.";
        }
        catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException or CryptographicException)
        {
            RmaStatus.Text = "Yerel anahtar açılamadı. RMAERP entegrasyon anahtarını elle girebilirsiniz.";
        }
    }

    private void RmaEndpointChanged(object sender, TextChangedEventArgs e)
    {
        _rmaLookupServer = null;
        if (RmaItems is not null) RmaItems.ItemsSource = null;
        RmaToken?.Clear();
    }

    private void RmaCopySerial(object sender, RoutedEventArgs e)
    {
        if (DiskGrid.SelectedItem is not DiskInfo disk || string.IsNullOrWhiteSpace(disk.SerialNumber))
        {
            RmaStatus.Text = "Önce Diskler ve Bilgiler sekmesinden seri numarası olan bir disk seçin.";
            return;
        }
        RmaSearchType.SelectedIndex = 0;
        RmaSearchText.Text = disk.SerialNumber;
    }

    private void RmaCopySummary(object sender, RoutedEventArgs e)
    {
        var summary = SummaryBox.Text.Trim();
        if (summary.Length == 0)
        {
            RmaStatus.Text = "Henüz kısa test sonucu yok. Sonucu bu alana elle de girebilirsiniz.";
            return;
        }
        RmaResult.Text = summary.Length <= RmaResult.MaxLength ? summary : summary[..RmaResult.MaxLength];
        RmaStatus.Text = "Son test özeti alındı. Göndermeden önce doğru servis kalemine ait olduğunu kontrol edin.";
    }

    private async void RmaSearch(object sender, RoutedEventArgs e)
    {
        await RmaPerform(async () =>
        {
            RmaItems.ItemsSource = null;
            _rmaLookupServer = null;
            var server = RmaApiClient.GetBaseUri(RmaUrl.Text);
            var text = RmaSearchText.Text.Trim();
            var field = RmaSearchType.SelectedIndex switch { 1 => "receipt_id", 2 => "item_id", _ => "serial" };
            if (text.Length == 0 || (field != "serial" && (!long.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id) || id < 1)))
                throw new InvalidOperationException("Seçtiğiniz arama türüne uygun bir seri numarası veya kayıt numarası girin.");
            var items = await RmaApiClient.FindAsync(server, RmaToken.Password.Trim(), field, text);
            RmaItems.ItemsSource = items;
            _rmaLookupServer = server;
            RmaStatus.Text = items.Count == 0
                ? "Yetkili olduğunuz kategorilerde açık servis kalemi bulunamadı."
                : $"{items.Count} servis kalemi bulundu. Sonucu bağlamak istediğiniz satırı seçin.";
        });
    }

    private async void RmaSend(object sender, RoutedEventArgs e)
    {
        await RmaPerform(async () =>
        {
            var server = RmaApiClient.GetBaseUri(RmaUrl.Text);
            if (_rmaLookupServer != server || RmaItems.SelectedItem is not RmaItem item)
                throw new InvalidOperationException("Önce bu sunucuda arama yapıp servis kalemini seçin.");
            var name = RmaName.Text.Trim();
            var result = RmaResult.Text.Trim();
            if (name.Length == 0 || result.Length == 0 || RmaStage.SelectedIndex < 0 || RmaOutcome.SelectedIndex < 0)
                throw new InvalidOperationException("Test adı, aşama, başarı durumu ve sonuç gerekli.");

            var stage = RmaStage.SelectedIndex == 0 ? "diagnosis" : "final";
            var outcome = RmaOutcome.SelectedIndex == 0 ? "pass" : "fail";
            var key = (server, item.ItemId, name, stage, outcome, result);
            if (MessageBox.Show(this, $"{item}\n\n{name} · {((ComboBoxItem) RmaStage.SelectedItem).Content} · {((ComboBoxItem) RmaOutcome.SelectedItem).Content}\n\nBu sonucu kaydetmek istiyor musunuz?",
                "RMAERP’ye test sonucu gönder", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                RmaStatus.Text = "Gönderim iptal edildi.";
                return;
            }
            if (!_rmaRuns.TryGetValue(key, out var runId))
                _rmaRuns[key] = runId = Guid.NewGuid();
            var resultId = await RmaApiClient.SendAsync(server, RmaToken.Password.Trim(), item.ItemId, runId, name, stage, outcome, result);
            RmaStatus.Text = $"Kaydedildi. RMAERP sonuç no: {resultId} · Servis kalemi: {item.ItemId}";
        });
    }

    private async Task RmaPerform(Func<Task> action)
    {
        if (_rmaBusy) return;
        _rmaBusy = true;
        RmaFields.IsEnabled = false;
        RmaStatus.Text = "RMAERP isteği hazırlanıyor…";
        try { await action(); }
        catch (InvalidOperationException e) { RmaStatus.Text = e.Message; }
        catch (JsonException) { RmaStatus.Text = "RMAERP JSON yanıtı doğrulanamadı. Sunucu adresini kontrol edin."; }
        catch (HttpRequestException) { RmaStatus.Text = "RMAERP’ye bağlanılamadı. Adresi, ağı ve HTTPS sertifikasını kontrol edin."; }
        catch (TaskCanceledException) { RmaStatus.Text = "Yanıt süresi doldu. Bu pencere açıkken aynı bilgilerle tekrar deneyebilirsiniz."; }
        finally { _rmaBusy = false; RmaFields.IsEnabled = true; }
    }
}
