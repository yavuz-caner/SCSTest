# Storage Connection Stability Test v0.4.0-alpha

`v0.2.0-alpha` ve `v0.3.0-alpha` sürümlerinde bulunmayan özellikler:

- **Sürekli okuma testi:** Seçilen diskte belirtilen dosya boyutu ve süreyle ardışık okuma yapar; okunan veri, hız, süre ve I/O ya da bağlantı hatalarını raporlar.
- **Uyku ve bağlantı izleme paneli:** Windows aygıt ekleme/kaldırma ve aygıt güç durumu değişimlerini zaman damgalı canlı olay günlüğüne kaydeder. İzleme durdurulunca günlüğü metin raporu olarak saklar.
- **Windows sistem uykusu kaydı:** Bilgisayarın uykuya giriş ve uykudan dönüş bildirimlerini kaydeder; bu geçiş sırasındaki aygıt olaylarını sistem uykusu bağlamında gösterir.
- **İsteğe bağlı HDD güç modu sorgusu:** Tek seferlik veya 15 saniye aralıklarla ATA CHECK POWER MODE sorgusu; USB kutusu destekliyorsa SAT üzerinden yanıt okuma. Bridge veya sürücü komutu reddederse Windows/SCSI hata sonucu kaydedilir.
- **Disk profili seçimi:** Test ve izleme öncesinde HDD/SSD türü ile form faktörü seçilir. HDD için ATA güç modu, SSD için Windows aygıt güç durumu sorgusu sunulur.
- **RMAERP sekmesi:** Seri numarası veya servis kayıt numarasıyla servis kalemi arama; test özetini seçilen servis kalemine gönderme. Gönderim uygulama içindeki onaydan sonra yapılır.
- **Sekmeli arayüz:** Disk bilgileri, yazma/okuma testleri, uyku ve bağlantı izleme ve RMAERP ayrı sekmelerdedir. Bağlı disk listesi ve ayrıntı alanı büyütüldü.

**Dağıtım:** Windows x64 için bağımsız, tek dosyalık `StorageConnectionStabilityTest.exe`.

**Alpha sürümü:** Gerçek disk ve USB kutusuyla doğrulama gerektirir. ATA güç modu yalnızca aygıt yanıt verdiğinde raporlanır; Windows aygıt güç durumu mekanik motorun durumunu doğrudan ölçmez.
