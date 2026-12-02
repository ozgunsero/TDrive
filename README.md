<p align="center">
  <img src="src/TelegramDrive.Desktop/Assets/logo.png" alt="TelegramDrive Logo" width="128" />
</p>

<h1 align="center">TelegramDrive (TDrive)</h1>

<p align="center">
  Telegram altyapısı üzerinde çalışan, uçtan uca şifreli (<strong>Zero-Knowledge</strong>), Masaüstü ve Android uyumlu sınırsız bulut sürücüsü.<br />
  <strong>.NET 10 • C# 13 • WPF + WinFsp • .NET MAUI (Android)</strong>
</p>

---

## Temel Özellikler

### Çekirdek (`TelegramDrive.Core`)
- **Zero-Knowledge Şifreleme:** Tüm dosya adları, klasör yapısı, içerik parçaları ve küçük resimler **Argon2id** + **AES-256-GCM** ile cihazda yerel olarak şifrelenir; Telegram sunucuları dosya içeriklerini veya adlarını asla görmez.
- **32 MB Parçalama ve SHA-256 Tekilleştirme:** Büyük dosyalar 32 MB şifreli parçalara bölünür; aynı içeriğe sahip dosyalar yeniden yüklenmeden referanslanır.
- **Delta Log + Snapshot Senkronizasyonu:** Yerel SQLite dizini, `#TelegramDrive-Index` kanalındaki şifreli delta mesajları ve her 500 işlemde bir GZip + AES-256-GCM ile sabitlenen (pinned) snapshot ile senkronize edilir.
- **Çoklu Cihaz Ortak Salt (`TDINIT:`):** İlk açılışta oluşturulan Argon2id `salt` ve doğrulayıcı metadata `#TelegramDrive-Index` üzerinden paylaşılır; böylece Masaüstü ve Android cihazlar aynı kasa parolasıyla birebir aynı anahtarı türetir.
- **Merkezi `TelegramRateLimiter` (`FLOOD_WAIT_X` Koruması):**
  - En fazla 2 eşzamanlı parça yükleme/indirme sınırı ve metadata istekleri arası gecikme + jitter.
  - Herhangi bir istekte `FLOOD_WAIT_X` alındığında tüm kuyruklar global olarak duraklatılır, geri sayım UI'da gösterilir ve süre bitince işlem kaldığı yerden devam eder.
  - Yoğun işlemlerde delta mesajları gruplanarak (1,5 sn veya 20 işlem) tek mesajda gönderilir.

### Masaüstü Uygulaması (`TelegramDrive.Desktop`)
- **WinFsp 1 PB Sanal Sürücü (`T:\`):** Dosya Gezgini'nde yerel bir disk gibi görünür; doğrudan sürükle-bırak kopyalama, klasör oluşturma, yeniden adlandırma ve silme desteklenir.
- **Yerel HTTP 206 Streaming Proxy & LRU Önbellek:** Büyük videoları tamamen indirmeden ileri/geri sararak oynatma ve akıllı disk önbelleği.
- **15 Saniyelik Otomatik Senkronizasyon:** Kasa açıkken mobil veya diğer cihazlardan gelen değişiklikleri otomatik çeker.
- **Windows Entegrasyonu:** DPAPI korumalı ayarlar, sistem tepsisi (System Tray) geri sayımı, Windows ile otomatik başlatma (`--minimized`) ve Açık/Koyu tema desteği.
- **Uygulama İçi Güncelleme:** Ayarlar sekmesinden `ozgunsero/TDrive` GitHub Releases denetimi, Setup indirme ve tek tıkla kurulum.

### Mobil Uygulama (`TelegramDrive.Mobile` - Android)
- **Modern Material 3 Arayüzü:** .NET 10 MAUI (Android 8.0 / API 26+) ile sistem uyumlu Açık/Koyu tema.
- **Biyometrik Kasa Kilidi ve Otomatik Kilit:** Parmak izi / Yüz tanıma (`BiometricPrompt`) ve arka plan zaman aşımı ile otomatik kilit.
- **Dosya Gezgini, Hızlı Galeri ve Çevrimdışı Sabitleme:** `#TelegramDrive-Thumbs` üzerinden şifreli WebP küçük resim önbelleği, arama ve seçili dosyaları çevrimdışı indirme.
- **Streaming Video / Müzik Oynatıcı:** Yerel HTTP 206 sunucusu + `MediaElement` ile anında akış.
- **Arka Plan Otomatik Yedekleme (`WorkManager` + `ForegroundService`):** Wi-Fi / şarj / pil >%20 kurallarıyla DCIM/Ekran Görüntüleri yedekleme ve bildirim çubuğunda `FLOOD_WAIT_X` geri sayımı.
- **Android Sistem Entegrasyonu (`DocumentsProvider` - SAF):** Telefonun kendi **Dosyalar** uygulamasında ve diğer uygulamaların dosya seçicisinde doğrudan bulut sürücüsü olarak görünür.
- **Uygulama İçi Güncelleme:** Ayarlar sayfasından yeni APK sürümlerini denetleyip indirme ve kurulum başlatma.

---

## İndirme ve Kurulum (`v1.0.0`)

Hazır kurulum dosyalarını [GitHub Releases](https://github.com/ozgunsero/TDrive/releases/latest) sayfasından indirebilirsiniz:

| Platform / Paket | Dosya | Açıklama | Boyut |
| --- | --- | --- | --- |
| Windows x64 (Online) | `TelegramDrive_Setup_x64.exe` | Hafif kurulum (gerekli runtime bileşenlerini kurulumda indirir) | 53,37 MB |
| Windows x64 (Offline) | `TelegramDrive_Setup_x64_Offline.exe` | İnternetsiz tam kurulum (.NET 10 Desktop Runtime, VC++ Redist ve WinFsp dahil) | 137,67 MB |
| Android (API 26+) | `com.telegramdrive.mobile-Signed.apk` | İmzalı Android Release APK | 46,70 MB |

---

## Telegram'dan API Anahtarı (`API_ID` ve `API_HASH`) Alma Adımları

TelegramDrive, MTProto protokolüyle doğrudan kendi Telegram hesabınıza bağlandığı için her kullanıcının kendi kişisel `API_ID` ve `API_HASH` değerine ihtiyacı vardır. Bu işlem ücretsizdir ve yaklaşık 1 dakika sürer:

1. Tarayıcınızdan **[https://my.telegram.org](https://my.telegram.org)** adresine gidin.
2. Telegram hesabınıza kayıtlı telefon numaranızı uluslararası formatta girin (ör. Türkiye için `+905XXXXXXXXX`) ve **Next** butonuna tıklayın.
3. Doğrulama kodu SMS olarak değil, doğrudan **Telegram uygulaması** içindeki resmi **Telegram** sohbetinden gönderilecektir. Kodu web sayfasına girip **Sign In** deyin.
4. Açılan menüden **"API development tools"** bağlantısına tıklayın.
5. Uygulama oluşturma formunu doldurun:
   - **App title:** `TelegramDrive` *(veya dilediğiniz bir ad)*
   - **Short name:** `tdrive` *(yalnızca harf/rakam, boşluksuz kısa ad)*
   - **URL:** Boş bırakabilirsiniz *(veya `https://github.com/ozgunsero/TDrive`)*
   - **Platform:** `Desktop` seçin.
   - **Description:** İsteğe bağlı kısa açıklama (ör. `Personal encrypted drive`).
6. **"Create application"** butonuna tıklayın.
7. Açılan ekranda iki bilgi göreceksiniz:
   - **`App api_id`**: Sayısal kimlik (ör. `12345678`)
   - **`App api_hash`**: 32 karakterlik gizli anahtar (ör. `0123456789abcdef0123456789abcdef`)

> **Güvenlik Notu:** `API_ID` ve `API_HASH` bilgilerinizi üçüncü kişilerle paylaşmayın. Aldığınız aynı `API_ID` ve `API_HASH` bilgisini hem Windows Masaüstü uygulamasında hem Android uygulamasında kullanabilirsiniz.

---

## İlk Kurulum ve Çoklu Cihaz Senkronizasyonu

1. **API Bilgilerini Girin:** Masaüstünde *Hesap / Kasa* sekmesinden, mobilde ilk giriş ekranından `API_ID` ve `API_HASH` değerlerini kaydedin.
2. **Telegram Oturumu Açın:** Telefon numaranız + Telegram doğrulama kodu (+ varsa 2FA şifreniz) veya Masaüstündeki **QR Kod** ile giriş yapın.
3. **Ana Kasa Parolası Belirleyin:** Güçlü bir *Ana Kasa Parolası* girerek kasayı başlatın. Uygulama hesabınızda otomatik olarak 3 gizli kanal oluşturur:
   - `#TelegramDrive-Index` (Şifreli meta veri ve delta günlüğü)
   - `#TelegramDrive-Vault` (Şifreli 32 MB dosya parçaları)
   - `#TelegramDrive-Thumbs` (Şifreli WebP küçük resimler)
4. **Diğer Cihazları Bağlayın:** İkinci bir cihazda (ör. telefon veya başka bir PC) aynı Telegram hesabı ve **aynı Ana Kasa Parolası** ile oturum açtığınızda ortak `salt` otomatik alınır ve tüm klasör/dosyalarınız eşitlenir.
5. **Sanal Sürücüyü Bağlayın (Windows):** Masaüstü uygulamasında sürücü harfini seçip (varsayılan `T:\`) **Sürücüyü Bağla** butonuna tıklayın.

---

## Geliştiriciler İçin Derleme ve Test

### Gereksinimler
- [.NET 10 SDK](https://dotnet.microsoft.com/) (`10.0.400+`)
- Windows Masaüstü sürücü testi için [WinFsp](https://winfsp.dev/)
- Android APK derlemesi için `.NET MAUI Android` iş yükü (`dotnet workload install maui-android`), Android SDK (API 36) ve OpenJDK 21

### Çözümü Derleme ve Test Etme (Core + Desktop)
```powershell
dotnet build TelegramDrive.sln -c Release
dotnet test TelegramDrive.sln -c Release --no-build
```

### Masaüstü Kurulum Paketlerini Oluşturma ([ozgunsero/SetupBuilder](https://github.com/ozgunsero/SetupBuilder) ile)
```powershell
# Online Setup
.\src\TelegramDrive.Setup\Build-SetupBuilder.ps1 -Mode Online -SetupBuilderRoot "<SetupBuilder-klon-yolu>"

# Offline Setup
.\src\TelegramDrive.Setup\Build-SetupBuilder.ps1 -Mode Offline -SetupBuilderRoot "<SetupBuilder-klon-yolu>"
```

### Android İmzalı Release APK Yayınlama
```powershell
dotnet publish src/TelegramDrive.Mobile/TelegramDrive.Mobile.csproj `
  -f net10.0-android -c Release `
  -p:AndroidPackageFormat=apk `
  -p:AndroidKeyStore=true `
  -p:AndroidSigningKeyStore="<keystore-yolu>" `
  -p:AndroidSigningKeyAlias="<alias>" `
  -p:AndroidSigningKeyPass="<parola>" `
  -p:AndroidSigningStorePass="<parola>" `
  -o ./artifacts/android
```

---

## Proje Yapısı

```text
TelegramDrive/
├── src/
│   ├── TelegramDrive.Core/        # Paylaşılan çekirdek (MTProto, Argon2id/AES-GCM, Sync, RateLimiter, Updater)
│   ├── TelegramDrive.Desktop/     # Windows WPF uygulaması ve WinFsp sanal sürücü motoru
│   ├── TelegramDrive.Mobile/      # Android .NET 10 MAUI uygulaması (Galeri, Yedekleme, SAF, MediaElement)
│   └── TelegramDrive.Setup/       # SetupBuilder / Inno Setup kurulum betikleri ve paketleyici
├── tests/
│   ├── TelegramDrive.Core.Tests/  # Çekirdek kriptografi, sync, rate-limit ve güncelleme testleri
│   └── TelegramDrive.Desktop.Tests/ # WinFsp sanal sürücü, LRU önbellek, streaming ve ViewModel testleri
├── Directory.Build.props
└── TelegramDrive.sln
```
