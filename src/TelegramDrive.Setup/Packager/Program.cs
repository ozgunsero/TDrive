using System.Buffers.Binary;
using SetupBuilder.Core.Manifest;
using SetupBuilder.Core.Payload;
using SkiaSharp;

if (args.Length >= 4 && args[0] == "--make-icon")
{
    MakeIcons(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]));
    return 0;
}

if (args.Length >= 2 && args[0] == "--verify")
{
    using var pkg = PayloadPackage.Open(Path.GetFullPath(args[1]), verifyIntegrity: true);
    Console.WriteLine($"Verified OK: {pkg.Manifest.Product.Name} v{pkg.Manifest.Product.Version}, Compression={pkg.Manifest.Payload.Compression}, Files={pkg.Manifest.Payload.FileCount}, IconAsset={pkg.Manifest.Product.IconAssetName ?? "(none)"}");
    foreach (var p in pkg.Manifest.Prerequisites)
    {
        Console.WriteLine($"  Prereq: {p.Id} -> {p.InstallerRelativePath ?? "(none)"}");
    }
    return 0;
}

if (args.Length < 4)
{
    Console.Error.WriteLine("Kullanim: Packager <publishDir> <engineExe> <outputSetupExe> <version> [--online] [--icon <app.ico>] [--logo <logo.png>]");
    return 1;
}

string publishDir = Path.GetFullPath(args[0]);
string engineExe = Path.GetFullPath(args[1]);
string outputSetupExe = Path.GetFullPath(args[2]);
string version = args[3];
bool onlineOnly = args.Any(a => string.Equals(a, "--online", StringComparison.OrdinalIgnoreCase));
string? icoPath = GetOptionValue(args, "--icon");
string? logoPngPath = GetOptionValue(args, "--logo");

string prereqsDir = Path.Combine(publishDir, "prereqs");
bool hasPrereqs = !onlineOnly && Directory.Exists(prereqsDir) && Directory.EnumerateFiles(prereqsDir).Any();

var manifest = new InstallManifest
{
    Product = new ProductInfo
    {
        Name = "TelegramDrive",
        Publisher = "TelegramDrive",
        Version = version,
        ProductCode = Guid.Parse("7C8B9E12-4F3A-4B6C-9D1E-2A5F8C3D1E40"),
        Description = "Telegram-Native Sanal Disk Surucusu ve Zero-Knowledge Bulut Depolama",
        HelpLink = "https://my.telegram.org",
        IconAssetName = icoPath is not null && File.Exists(icoPath) ? "app.ico" : null
    },
    Install = new InstallOptions
    {
        DefaultInstallPath = @"{ProgramFiles}\{ProductName}",
        MainExecutable = "TelegramDrive.Desktop.exe",
        Scope = InstallScope.PerMachine,
        Architecture = TargetArchitecture.X64,
        RegisterInAddRemovePrograms = true,
        CreateUninstaller = true,
        CreateUninstallShortcut = true,
        OfferRunAfterInstall = true,
        OfferAutoStart = true,
        AutoStartDefaultChecked = true,
        AutoStartArguments = "--minimized",
        AutoStartRegistryValueName = "TelegramDrive",
        PreUninstallArguments = "--unmount-and-exit",
        PreUninstallProcessName = "TelegramDrive.Desktop",
        PreUninstallTimeoutSeconds = 10
    },
    Shortcuts = new ShortcutOptions
    {
        OfferDesktopShortcut = true,
        DesktopShortcutDefaultChecked = true,
        OfferStartMenuShortcut = true,
        StartMenuShortcutDefaultChecked = true,
        StartMenuFolderName = "TelegramDrive",
        ShortcutDisplayName = "TelegramDrive"
    },
    Ui = new UiOptions
    {
        WindowTitle = "TelegramDrive Kurulumu",
        AccentColor = "#2AABEE",
        Language = "tr"
    },
    Payload = new PayloadInfo
    {
        Compression = hasPrereqs ? CompressionMethod.Deflate : CompressionMethod.Brotli
    },
    Prerequisites =
    [
        new PrerequisiteItem
        {
            Id = "winfsp",
            DisplayName = "WinFsp (Windows Sanal Dosya Sistemi Surucusu)",
            RegistryHive = "HKLM",
            RegistryKeyPath = @"SOFTWARE\WinFsp",
            CheckWow6432Node = true,
            InstallerRelativePath = hasPrereqs && File.Exists(Path.Combine(prereqsDir, "winfsp-x64.msi"))
                ? @"prereqs\winfsp-x64.msi"
                : null,
            IsMsi = true,
            SilentArguments = "/qn /norestart"
        },
        new PrerequisiteItem
        {
            Id = "dotnet10",
            DisplayName = ".NET 10 Desktop Runtime (x64)",
            RegistryHive = "HKLM",
            RegistryKeyPath = @"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App",
            RegistryValuePrefix = "10.",
            CheckWow6432Node = true,
            InstallerRelativePath = hasPrereqs && File.Exists(Path.Combine(prereqsDir, "windowsdesktop-runtime-10-win-x64.exe"))
                ? @"prereqs\windowsdesktop-runtime-10-win-x64.exe"
                : null,
            IsMsi = false,
            SilentArguments = "/install /quiet /norestart"
        },
        new PrerequisiteItem
        {
            Id = "vcredist",
            DisplayName = "Microsoft Visual C++ 2015-2022 Redistributable (x64)",
            RegistryHive = "HKLM",
            RegistryKeyPath = @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64",
            RegistryValueName = "Installed",
            RegistryExpectedValue = "1",
            CheckWow6432Node = true,
            InstallerRelativePath = hasPrereqs && File.Exists(Path.Combine(prereqsDir, "VC_redist.x64.exe"))
                ? @"prereqs\VC_redist.x64.exe"
                : null,
            IsMsi = false,
            SilentArguments = "/install /quiet /norestart"
        }
    ],
    CustomConfig = new CustomConfigPageOptions
    {
        PageTitle = "Telegram API Yapılandırması",
        PageSubtitle = "TelegramDrive için API_ID ve API_HASH bilgilerinizi girin.",
        Description = "Telegram ağına bağlanmak için kendi geliştirici anahtarınıza ihtiyacınız vardır. Kendi API anahtarınızı buradan alabilirsiniz:",
        HelpLinkText = "https://my.telegram.org",
        HelpLinkUrl = "https://my.telegram.org",
        AllowSkip = true,
        SkipCheckboxText = "Daha sonra uygulama içinden gireceğim",
        TargetJsonPath = @"{AppData}\TelegramDrive\config.json",
        StaticDefaults = new Dictionary<string, string>
        {
            ["driveLetter"] = "T",
            ["cacheMaxBytes"] = "10737418240",
            ["theme"] = "Dark"
        },
        Fields =
        [
            new CustomConfigField
            {
                JsonKey = "apiId",
                Label = "API_ID (Sayısal değer):",
                Placeholder = "Örn: 12345678",
                Required = true,
                IsInteger = true,
                ValidationRegex = @"^[1-9]\d{0,9}$",
                ValidationErrorMessage = "API_ID pozitif bir tam sayı olmalıdır."
            },
            new CustomConfigField
            {
                JsonKey = "apiHashProtected",
                Label = "API_HASH (32 karakter hex):",
                Placeholder = "Örn: 0123456789abcdef0123456789abcdef",
                Required = true,
                ProtectWithDpapi = true,
                ValidationRegex = @"^[0-9a-fA-F]{32}$",
                ValidationErrorMessage = "API_HASH boşluksuz 32 karakterli hexadecimal değer olmalıdır."
            }
        ]
    }
};

List<PayloadAsset> assets = [];
if (icoPath is not null && File.Exists(icoPath))
{
    assets.Add(new PayloadAsset("app.ico", icoPath));
}

IconResourcePatcher.Rasterizer? rasterizer = null;
if (logoPngPath is not null && File.Exists(logoPngPath))
{
    byte[] logoBytes = File.ReadAllBytes(logoPngPath);
    using SKBitmap decoded = SKBitmap.Decode(logoBytes)
        ?? throw new InvalidOperationException($"Logo PNG okunamadi: {logoPngPath}");
    byte[] rawLogoCopy = logoBytes;
    rasterizer = (width, height) => RasterizeBgra(rawLogoCopy, width, height);
}

var request = new PayloadBuildRequest
{
    SourceDirectory = publishDir,
    EngineTemplatePath = engineExe,
    OutputSetupPath = outputSetupExe,
    Manifest = manifest,
    Assets = assets,
    ExcludePatterns = onlineOnly ? ["*.pdb", @"prereqs\*"] : ["*.pdb"],
    SetupIconRasterizer = rasterizer
};

PayloadBuildResult result = PayloadWriter.Build(request);
Console.WriteLine($"Setup paketi hazir: {result.SetupPath} ({result.TotalSetupBytes / (1024.0 * 1024.0):F2} MB, {result.FileCount} dosya)");
if (!string.IsNullOrWhiteSpace(result.IconMessage))
{
    Console.WriteLine($"Simge yamasi: {result.IconMessage}");
}
return 0;

static string? GetOptionValue(string[] args, string key)
{
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(args[i + 1]);
        }
    }
    return null;
}

static byte[] RasterizeBgra(byte[] pngBytes, int width, int height)
{
    using SKBitmap src = SKBitmap.Decode(pngBytes)!;
    var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
    using var dst = new SKBitmap(info);
    var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
    src.ScalePixels(dst, sampling);
    return dst.Bytes.ToArray();
}

static void MakeIcons(string sourcePngPath, string outLogoPngPath, string outIcoPath)
{
    Directory.CreateDirectory(Path.GetDirectoryName(outLogoPngPath)!);
    Directory.CreateDirectory(Path.GetDirectoryName(outIcoPath)!);

    using SKBitmap source = SKBitmap.Decode(sourcePngPath)
        ?? throw new InvalidDataException($"Kaynak gorsel acilamadi: {sourcePngPath}");

    const int logoSize = 512;
    var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

    using var surface = SKSurface.Create(new SKImageInfo(logoSize, logoSize, SKColorType.Bgra8888, SKAlphaType.Premul));
    SKCanvas canvas = surface.Canvas;
    canvas.Clear(SKColors.Transparent);

    float radius = logoSize * 0.22f;
    using (var clipPath = new SKPath())
    {
        clipPath.AddRoundRect(new SKRoundRect(new SKRect(0, 0, logoSize, logoSize), radius, radius));
        canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias: true);

        using var resized = new SKBitmap(new SKImageInfo(logoSize, logoSize, SKColorType.Bgra8888, SKAlphaType.Premul));
        source.ScalePixels(resized, sampling);
        canvas.DrawBitmap(resized, 0, 0);
    }

    using SKImage logoImage = surface.Snapshot();
    using SKData pngData = logoImage.Encode(SKEncodedImageFormat.Png, 100);
    File.WriteAllBytes(outLogoPngPath, pngData.ToArray());

    // Multi-size Windows ICO (PNG-compressed frames supported since Vista+)
    int[] sizes = [16, 24, 32, 48, 64, 128, 256];
    List<(int Size, byte[] PngBytes)> frames = [];

    using var logoBitmap = SKBitmap.FromImage(logoImage);
    foreach (int sz in sizes)
    {
        using var frameBitmap = new SKBitmap(new SKImageInfo(sz, sz, SKColorType.Bgra8888, SKAlphaType.Premul));
        logoBitmap.ScalePixels(frameBitmap, sampling);
        using SKData framePng = frameBitmap.Encode(SKEncodedImageFormat.Png, 100);
        frames.Add((sz, framePng.ToArray()));
    }

    using var icoStream = new FileStream(outIcoPath, FileMode.Create, FileAccess.Write, FileShare.None);
    using var bw = new BinaryWriter(icoStream);

    // ICONDIR header: reserved(2)=0, type(2)=1, count(2)
    bw.Write((ushort)0);
    bw.Write((ushort)1);
    bw.Write((ushort)frames.Count);

    int offset = 6 + (16 * frames.Count);
    foreach ((int size, byte[] png) in frames)
    {
        bw.Write((byte)(size >= 256 ? 0 : size));
        bw.Write((byte)(size >= 256 ? 0 : size));
        bw.Write((byte)0); // color count
        bw.Write((byte)0); // reserved
        bw.Write((ushort)1); // planes
        bw.Write((ushort)32); // bpp
        bw.Write((uint)png.Length);
        bw.Write((uint)offset);
        offset += png.Length;
    }

    foreach ((_, byte[] png) in frames)
    {
        bw.Write(png);
    }

    Console.WriteLine($"Olusturuldu: {outLogoPngPath} (512x512) & {outIcoPath} ({frames.Count} boyut)");
}
