using Linkora.Repositories;

namespace Linkora.Services;

/// <summary>
/// One-time migration: converts legacy image files already stored on the server
/// (JPEG/PNG/BMP in /img/products and /img/avatars) to WebP, regenerates the
/// responsive variants, and rewrites the paths in the database.
///
/// This service is intentionally NOT registered by default. To run it once:
/// uncomment its AddHostedService registration in Program.cs, restart the
/// server, then comment it back out and restart again so it does not run
/// on every boot.
/// </summary>
public class LegacyImageMigrationService : BackgroundService
{
    private static readonly HashSet<string> LegacyExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".bmp" };

    private readonly ILogger<LegacyImageMigrationService> _logger;
    private readonly IServiceScopeFactory _serviceScopeFactory;

    public LegacyImageMigrationService(ILogger<LegacyImageMigrationService> logger, IServiceScopeFactory serviceScopeFactory)
    {
        _logger = logger;
        _serviceScopeFactory = serviceScopeFactory;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("LegacyImageMigrationService started");

        try
        {
            var productsFolder = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "img", "products");
            var avatarsFolder = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "img", "avatars");

            int converted = 0;
            converted += await ConvertFolderAsync(productsFolder, "/img/products/", (old, newPath) =>
                RewriteProductImagePathAsync(old, newPath), stoppingToken);
            converted += await ConvertFolderAsync(avatarsFolder, "/img/avatars/", (old, newPath) =>
                RewriteUserAvatarPathAsync(old, newPath), stoppingToken);

            _logger.LogInformation("LegacyImageMigrationService finished: converted {Count} legacy images to WebP", converted);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LegacyImageMigrationService failed");
        }
    }

    private async Task<int> ConvertFolderAsync(string folder, string urlPrefix, Func<string, string, Task> rewritePath, CancellationToken ct)
    {
        if (!Directory.Exists(folder))
        {
            _logger.LogWarning("Migration folder does not exist: {Folder}", folder);
            return 0;
        }

        // Pre-flight: verify the folder is writable before converting files.
        // A missing write permission is the most common cause of a migration
        // that converts nothing (see UnauthorizedAccessException on write).
        try
        {
            var probe = Path.Combine(folder, ".migration-write-test-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(probe, "test", ct);
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Migration folder is not writable: {Folder}. Skipping this folder - fix file permissions first.", folder);
            return 0;
        }

        int count = 0;
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            ct.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(file);
            if (!LegacyExtensions.Contains(ext)) continue;

            var oldName = Path.GetFileName(file);
            var newName = Path.GetFileNameWithoutExtension(oldName) + ".webp";
            var newPath = Path.Combine(folder, newName);
            if (File.Exists(newPath)) continue;

            try
            {
                var data = await File.ReadAllBytesAsync(file, ct);
                var webp = ProductThumbnails.ConvertToWebP(data, logger: _logger);
                if (webp == null)
                {
                    _logger.LogWarning("Skipping {File}: WebP conversion failed ({Length} bytes read)", oldName, data.Length);
                    continue;
                }

                var oldUrl = urlPrefix + oldName;
                var newUrl = urlPrefix + newName;

                await File.WriteAllBytesAsync(newPath, webp, ct);

                // Generate responsive variants for the new WebP file.
                await ProductThumbnails.GenerateAsync(newName, ct);

                // Keep the original until the database paths are updated.
                await rewritePath(oldUrl, newUrl);
                File.Delete(file);

                count++;
                _logger.LogInformation("Converted {Old} -> {New}", oldUrl, newUrl);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to convert {File}", oldName);
            }
        }
        return count;
    }

    private async Task RewriteProductImagePathAsync(string oldPath, string newPath)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IProductRepository>().RewriteImagePathAsync(oldPath, newPath);
    }

    private async Task RewriteUserAvatarPathAsync(string oldPath, string newPath)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IUserRepository>().RewriteAvatarPathAsync(oldPath, newPath);
    }
}
