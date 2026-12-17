using System.Diagnostics;
using CarShow.ApplicationService.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CarShow.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/image-diagnostics")]
public sealed class AdminImageDiagnosticsController(IConfiguration configuration) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var directory = CarService.GetImageDirectory(configuration);
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".avif", ".bmp" };
        var files = new List<FileInfo>();
        if (Directory.Exists(directory))
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (extensions.Contains(Path.GetExtension(path)))
                    files.Add(new FileInfo(path));
            }
        var entries = files.Select(f => new { name = f.Name, bytes = f.Length, extension = f.Extension.ToLowerInvariant() }).ToArray();
        var samples = new List<object>();
        foreach (var file in files.OrderByDescending(f => f.Length).Take(5))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var timer = Stopwatch.StartNew();
                await using var stream = file.OpenRead();
                await stream.CopyToAsync(Stream.Null, ct);
                timer.Stop();
                samples.Add(new { name = file.Name, bytes = file.Length, diskMs = timer.Elapsed.TotalMilliseconds, url = "/images/cars/" + Uri.EscapeDataString(file.Name) });
            }
            catch (IOException) { }
        }
        Response.Headers["Cache-Control"] = "no-store";
        return Ok(new {
            directoryExists = Directory.Exists(directory),
            count = entries.Length, totalBytes = entries.Sum(x => x.bytes),
            averageBytes = entries.Length == 0 ? 0 : entries.Average(x => x.bytes),
            minBytes = entries.Length == 0 ? 0 : entries.Min(x => x.bytes),
            maxBytes = entries.Length == 0 ? 0 : entries.Max(x => x.bytes),
            over100Kb = entries.Count(x => x.bytes > 100 * 1024),
            over500Kb = entries.Count(x => x.bytes > 500 * 1024),
            over1Mb = entries.Count(x => x.bytes > 1024 * 1024),
            formats = entries.GroupBy(x => x.extension).Select(g => new { extension = g.Key, count = g.Count(), bytes = g.Sum(x => x.bytes) }),
            largest = entries.OrderByDescending(x => x.bytes).Take(20),
            samples
        });
    }
}
