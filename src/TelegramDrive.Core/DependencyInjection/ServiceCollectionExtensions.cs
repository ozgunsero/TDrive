using Microsoft.Extensions.DependencyInjection;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Crypto;
using TelegramDrive.Core.Persistence;
using TelegramDrive.Core.Queue;
using TelegramDrive.Core.Services;
using TelegramDrive.Core.Telegram;

namespace TelegramDrive.Core.DependencyInjection;

/// <summary>
/// Dependency injection registration helpers for TelegramDrive.Core.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddTelegramDriveCore(
        this IServiceCollection services,
        Action<TelegramDriveOptions>? configure = null)
    {
        var options = new TelegramDriveOptions();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddSingleton<ICryptoService, AesGcmCryptoService>();
        services.AddSingleton<IDriveRepository, SqliteDriveRepository>();
        services.AddSingleton<ITelegramRateLimiter, TelegramRateLimiter>();
        services.AddSingleton<ITelegramTransport, WTelegramTransport>();
        services.AddSingleton<ITransferQueue, PriorityTransferQueue>();
        services.AddSingleton<TelegramChannelProvisioner>();
        services.AddSingleton<IChunkTransferService, ChunkTransferService>();
        services.AddSingleton<ISyncEngine, SyncEngine>();
        services.AddSingleton<IThumbnailService, ThumbnailService>();
        services.AddSingleton<IDriveService, DriveService>();
        services.AddSingleton<IAppUpdateService>(_ => new GitHubUpdateService());

        return services;
    }
}
