# TelegramDrive.Mobile (.NET 10 MAUI Android)

`TelegramDrive.Mobile`, `TelegramDrive.Core` çekirdek kütüphanesini paylaşan, Zero-Knowledge şifreli ve Material 3 tasarımlı Android istemcisidir.

## Özellikler

- **Biyometrik Kasa Kilidi ve Otomatik Kilitleme (`LoginVaultPage`, `IVaultLockManager`, `IBiometricAuthService`)**:
  - Uygulama açılışında kasa kilitliyse `login` rotasına yönlendirir.
  - `Xamarin.AndroidX.Biometric` tabanlı `AndroidBiometricAuthService` ile parmak izi / yüz tanıma doğrulaması destekler.
  - `OnSleep()` ve `OnResume()` yaşam döngüsü kancalarıyla arka plan bekleme süresine (`0`, `1`, `5`, `15` dakika) göre kasayı otomatik kilitler.
- **Dosya Gezgini ve Çevrimdışı Sabitleme (`FilesPage`, `IOfflinePinService`)**:
  - Klasör hiyerarşisi içinde gezinme, klasör oluşturma, dosya yükleme, yeniden adlandırma, silme ve paylaşma işlemlerini destekler.
  - `IOfflinePinService` / `OfflinePinService` ile sık kullanılan dosyaları cihaz önbelleğine sabitleyerek internet bağlantısı olmadan da erişilebilir kılar.
- **Şifreli Galeri (`GalleryPage`)**:
  - `#TelegramDrive-Thumbs` kanalındaki şifreli WebP küçük resimleri indirir, çözer ve `FileSystem.CacheDirectory` altında (`IThumbnailCacheService`) önbellekler.
- **Dahili MediaElement ve Loopback HTTP 206 Akışı (`MediaPlayerPage`, `MobileStreamingProxy`)**:
  - `CommunityToolkit.Maui.MediaElement` tabanlı dahili oynatıcı (`player` rotası), `127.0.0.1` üzerindeki `MobileStreamingProxy` (`/stream/{nodeId}?token=...`) uç noktasından `HTTP 206 Partial Content` aralık isteklerini `IDriveService.ReadRangeAsync` (`TransferPriority.Streaming`) ile tüketir; video ve ses dosyalarını tamamını indirmeden oynatır ve ileri/geri sarmayı destekler.
- **WorkManager + ForegroundService Otomatik Yedekleme (`AutoBackupWorker`, `AutoBackupScheduler`)**:
  - Yalnızca Wi-Fi (`NetworkType.Unmetered`) ve şarj (`SetRequiresCharging(true)`) koşulları altında `DCIM/Camera`, `WhatsApp/Media` gibi klasörleri tarar; Android `ForegroundService` bildirimiyle kesintisiz çalışarak daha önce yüklenmiş hash/dosya adlarını atlar ve yenilerini `TransferPriority.Background` önceliğiyle şifreleyip yükler.
- **Android Storage Access Framework (`TelegramDriveDocumentsProvider`)**:
  - Android sistem "Dosyalar" seçicisinde TelegramDrive kökünü sunar; `ParcelFileDescriptor.CreatePipe()` üzerinden akışlı okuma/yazma, klasör oluşturma, silme ve yeniden adlandırma işlemlerini sağlar.
- **Material 3 Açık / Koyu / Sistem Temaları (`SettingsPage`, `IMobileThemeService`)**:
  - `#2AABEE` Telegram mavisi ana rengiyle Light ve Dark Material 3 renk paleti (`Colors.xaml`, `Styles.xaml`) sunar; `IMobileThemeService` seçilen `System`, `Light` veya `Dark` temasını `Preferences` üzerinden kalıcı hale getirir ve `Application.UserAppTheme` değerini anlık günceller.
  - `SettingsPage` üzerinden tema seçimi, biyometrik kilit açma anahtarı, otomatik kilit zamanlayıcısı, küçük resim önbelleğini temizleme, anlık kasayı kilitleme ve `ITelegramRateLimiter` (`FLOOD_WAIT`) durum göstergesi yönetilebilir.

## Derleme ve Kurulum Gereksinimleri

> **Not:** Bu proje `.NET 10` MAUI Android iş yükünü (`maui-android`) gerektirir. Ana çözüm (`TelegramDrive.sln`) `maui-android` yüklü olmayan ortamlarda derlemeyi bozmamak için mobil projeyi içermez.

### 1. `maui-android` İş Yükünü Yükleme

```bash
dotnet workload install maui-android
```

Android SDK ve JDK kurulumlarını doğrulamak için:

```bash
dotnet workload list
```

### 2. Projeyi Derleme

```bash
dotnet build src/TelegramDrive.Mobile/TelegramDrive.Mobile.csproj -f net10.0-android
```

### 3. Android Cihaz / Emülatöre Dağıtım

```bash
dotnet build src/TelegramDrive.Mobile/TelegramDrive.Mobile.csproj -t:Run -f net10.0-android
```
