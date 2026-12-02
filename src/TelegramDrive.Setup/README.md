# TelegramDrive Windows x64 Kurulum Paketi (`TelegramDrive.Setup`)

Bu klasör, TelegramDrive masaüstü uygulamasının **Inno Setup 6** tabanlı Windows x64 kurulum sihirbazını (`TelegramDrive_Setup_x64.exe`) ve derleme otomasyonunu içerir.

## Gereksinimler

1. **.NET 10 SDK** (uygulamayı `win-x64` hedefi için yayınlamak üzere)
2. **Inno Setup 6** (`ISCC.exe`)
   ```powershell
   winget install JRSoftware.InnoSetup
   ```
   Veya resmi siteden indirebilirsiniz: https://jrsoftware.org/isdl.php

## `redist\` Klasörünün Hazırlanması

Kurulum paketi, hedef bilgisayarda eksik olan sistem bağımlılıklarını sessizce kurabilmesi için aşağıdaki üç yükleyiciyi `src/TelegramDrive.Setup/redist/` klasöründe bekler:

| Dosya Adı | Açıklama | İndirme Kaynağı |
| --- | --- | --- |
| `winfsp-x64.msi` | WinFsp sanal sürücü (`T:\`) sürücüsü | https://winfsp.dev/rel/ (indirilen `winfsp-*.msi` dosyasını `winfsp-x64.msi` olarak adlandırın) |
| `windowsdesktop-runtime-10-win-x64.exe` | .NET 10 Desktop Runtime (x64) | https://dotnet.microsoft.com/en-us/download/dotnet/10.0 |
| `VC_redist.x64.exe` | Microsoft Visual C++ 2015–2022 Redistributable (x64) | https://aka.ms/vs/17/release/vc_redist.x64.exe |

## Kurulum Paketini Derleme

### Seçenek 1: SetupBuilder Motoru ile Derleme (`Build-SetupBuilder.ps1`) — Önerilen (Inno Setup gerektirmez)

`D:\SetupBuilder` özel kurulum oluşturucu motoru (`InstallerEngine.exe` + Brotli payload) kullanarak doğrudan `artifacts/setup/TelegramDrive_Setup_x64.exe` üretir:

```powershell
.\src\TelegramDrive.Setup\Build-SetupBuilder.ps1
```

### Seçenek 2: Otomatik Inno Setup Derlemesi (`Build-Setup.ps1`)

Proje kökünden veya `src/TelegramDrive.Setup` klasöründen PowerShell ile çalıştırın:

```powershell
.\src\TelegramDrive.Setup\Build-Setup.ps1
```

İsteğe bağlı parametreler:

- `-Version "1.2.0"`: Kurulum sürüm numarasını belirler (varsayılan: `1.0.0`).
- `-Configuration "Release"`: MSBuild yapılandırması (varsayılan: `Release`).
- `-SkipPublish`: `dotnet publish` adımını atlar, mevcut `artifacts/publish/win-x64` çıktılarını kullanır.
- `-SkipRedistCheck`: `redist\` içindeki dosyalar eksikse hata vermek yerine uyarı verir ve mevcut olanları paketler (sadece geliştirme/UI testi için önerilir).
- `-IsccPath "C:\...\ISCC.exe"`: Özel bir `ISCC.exe` yolu belirtir.

### Manuel Derleme

1. Uygulamayı yayınlayın:
   ```powershell
   dotnet publish src\TelegramDrive.Desktop\TelegramDrive.Desktop.csproj -c Release -r win-x64 --self-contained false -o artifacts\publish\win-x64
   ```
2. Inno Setup derleyicisini çalıştırın:
   ```powershell
   & "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" src\TelegramDrive.Setup\TelegramDrive.iss
   ```

Derlenen kurulum dosyası şu konumda oluşturulur:
`artifacts/setup/TelegramDrive_Setup_x64.exe`

## Kurulum ve Kaldırma Özellikleri

- **Sistem Bağımlılığı Kontrolü (`DependencyPage`):** Kurulum başlamadan önce Kayıt Defteri üzerinden WinFsp, .NET 10 Desktop Runtime (x64) ve VC++ Redistributable (x64) durumlarını kontrol eder; her biri için **Yüklü** veya **Yüklenecek** bilgisini gösterir ve yalnızca eksik olanları sessizce kurar.
- **Telegram API Yapılandırması (`TelegramApiPage`):** `https://my.telegram.org` bağlantısı üzerinden alınan `API_ID` (pozitif tam sayı) ve `API_HASH` (32 karakterli hex) değerlerini doğrular ya da kullanıcının **"Daha sonra uygulama içinden gireceğim"** seçeneğini seçmesine izin verir. Girilen `API_HASH`, kurulum sonrasında Windows DPAPI (`ProtectedData`, `DataProtectionScope.CurrentUser`) ile şifrelenerek `%AppData%\TelegramDrive\config.json` dosyasına yazılır.
- **Windows ile Başlatma:** İsteğe bağlı görev seçilirse `HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\TelegramDrive` anahtarına `"<app>\TelegramDrive.Desktop.exe" --minimized` eklenir.
- **Güvenli Kaldırma:** Kaldırma (`usUninstall`) veya güncelleme sırasında `TelegramDrive.Desktop.exe` çalışıyorsa önce `--unmount-and-exit` parametresiyle sanal sürücünün (`T:\`) güvenli şekilde ayrılması beklenir (en fazla 10 saniye), uygulama kapanmazsa yalnızca son çare olarak `taskkill /F` uygulanır.
