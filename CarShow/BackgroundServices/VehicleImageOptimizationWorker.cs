using System.Security.Cryptography;
using System.Text;
using CarShow.ApplicationService.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace CarShow.BackgroundServices;

public sealed class VehicleImageOptimizationWorker(IConfiguration configuration, ILogger<VehicleImageOptimizationWorker> logger) : BackgroundService
{
    internal static bool Supported(string name) =>
        new[] { ".jpg", ".jpeg", ".png", ".webp" }.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    internal static string VariantName(FileInfo file)
    {
        var key = $"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|v1";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".webp";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Images:EnableStartupOptimization", true)) return;
        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        var directory = CarService.GetImageDirectory(configuration);
        try
        {
            if (!Directory.Exists(directory)) return;
            var target = Path.Combine(directory, "optimized");
            Directory.CreateDirectory(target);
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                stoppingToken.ThrowIfCancellationRequested();
                if (!Supported(path)) continue;
                try
                {
                    var file = new FileInfo(path);
                    var destination = Path.Combine(target, VariantName(file));
                    if (File.Exists(destination) || file.Length > 32L * 1024 * 1024) continue;
                    var info = await Image.IdentifyAsync(path, stoppingToken);
                    if ((long)info.Width * info.Height > 24_000_000) continue;
                    if (file.Extension.Equals(".webp", StringComparison.OrdinalIgnoreCase) && file.Length <= 120 * 1024 && Math.Max(info.Width, info.Height) <= 1280) continue;
                    using var image = await Image.LoadAsync(path, stoppingToken);
                    if (image.Frames.Count != 1) continue;
                    image.Mutate(x => x.AutoOrient());
                    if (Math.Max(image.Width, image.Height) > 1280)
                        image.Mutate(x => x.Resize(new ResizeOptions { Size = new Size(1280, 1280), Mode = ResizeMode.Max }));
                    var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        await image.SaveAsync(temporary, new WebpEncoder { Quality = 75 }, stoppingToken);
                        if (new FileInfo(temporary).Length < file.Length)
                            File.Move(temporary, destination, true);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Image optimization skipped for {Name}", Path.GetFileName(path));
                }
                await Task.Delay(100, stoppingToken);
            }
            logger.LogInformation("Startup vehicle image optimization completed");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "Startup image optimization failed; originals remain available"); }
    }
}
