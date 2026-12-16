using comicsbox.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace comicsbox.Services;

public class ZipWorker : BackgroundService
{
    private readonly ILogger<ZipWorker> _logger;
    private readonly List<BookCategory> _categories;

    // Queue thread-safe
    private readonly ConcurrentQueue<(string category, string series)> _queue = new();
    private readonly ConcurrentDictionary<string, byte> _queuedZips = new();
    private readonly ConcurrentDictionary<string, byte> _failedZips = new();

    public ZipWorker(
        ILogger<ZipWorker> logger,
        IOptions<List<BookCategory>> categories)
    {
        _logger = logger;
        _categories = categories.Value;
    }

    /// <summary>
    /// Ajoute une série à la file de génération ZIP
    /// </summary>
    public void Enqueue(string category, string series)
    {
        if (string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(series))
            return;

        var zipPath = GetZipFilePath(category, series);
        if (_queuedZips.TryAdd(zipPath, 0))
        {
            _failedZips.TryRemove(zipPath, out _);
            _logger.LogInformation(
                "Series queued for ZIP: {Category} / {Series}",
                category, series);
            _queue.Enqueue((category, series));
        }
    }

    public bool HasFailed(string category, string series) =>
        _failedZips.ContainsKey(GetZipFilePath(category, series));

    public static string GetZipFilePath(string category, string series)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{category}\0{series}"));
        return Path.Combine(
            Directory.GetCurrentDirectory(),
            "wwwroot",
            "cache",
            "zip",
            $"{Convert.ToHexString(key)}.zip");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (_queue.TryDequeue(out var item))
            {
                var zipPath = GetZipFilePath(item.category, item.series);
                try
                {
                    if (!await GenerateZipAsync(item.category, item.series, stoppingToken))
                        _failedZips.TryAdd(zipPath, 0);
                }
                catch (OperationCanceledException)
                {
                    // arrêt normal
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Unhandled error generating ZIP for {Category}/{Series}",
                        item.category, item.series);
                    _failedZips.TryAdd(zipPath, 0);
                }
                finally
                {
                    _queuedZips.TryRemove(zipPath, out _);
                }
            }
            else
            {
                await Task.Delay(1000, stoppingToken);
            }
        }
    }

    private async Task<bool> GenerateZipAsync(
        string category,
        string series,
        CancellationToken ct)
    {
        // Résolution de la catégorie
        var cat = _categories.FirstOrDefault(c =>
            string.Equals(c.Name, category, StringComparison.OrdinalIgnoreCase));

        if (cat == null || !Directory.Exists(cat.Path))
        {
            _logger.LogWarning("Category not found or invalid: {Category}", category);
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var seriesPath = Directory.EnumerateDirectories(cat.Path)
            .FirstOrDefault(path =>
                string.Equals(Path.GetFileName(path), series, comparison));

        if (seriesPath == null)
        {
            _logger.LogWarning("Series folder not found: {Series} in {Category}", series, category);
            return false;
        }

        var pdfFiles = Directory
            .EnumerateFiles(seriesPath)
            .Where(file => string.Equals(
                Path.GetExtension(file),
                ".pdf",
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f)
            .ToList();

        if (!pdfFiles.Any())
        {
            _logger.LogWarning("No PDF files found: {SeriesPath}", seriesPath);
            return false;
        }

        // Dossier cache ZIP
        var zipDir = Path.Combine(
            Directory.GetCurrentDirectory(),
            "wwwroot", "cache", "zip");

        Directory.CreateDirectory(zipDir);

        var zipFinalPath = GetZipFilePath(cat.Name, Path.GetFileName(seriesPath)!);
        var zipTempPath  = zipFinalPath + ".tmp";

        // ZIP déjà généré
        if (File.Exists(zipFinalPath))
        {
            _logger.LogInformation("ZIP already exists: {Zip}", zipFinalPath);
            return true;
        }

        // Nettoyage d'un .tmp précédent
        if (File.Exists(zipTempPath))
            File.Delete(zipTempPath);

        _logger.LogInformation(
            "Generating ZIP (temp): {Category} / {Series}",
            category, series);

        try
        {
            using (var zipStream = new FileStream(
                zipTempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                foreach (var filePath in pdfFiles)
                {
                    ct.ThrowIfCancellationRequested();

                    var safeFileName = Path.GetFileName(filePath);
                    var entryName = $"{series} - {safeFileName}";

                    archive.CreateEntryFromFile(
                        filePath,
                        entryName,
                        CompressionLevel.Fastest);
                }
            }

            // Move atomique vers le nom final
            File.Move(zipTempPath, zipFinalPath, overwrite: true);

            _logger.LogInformation("ZIP created successfully: {Zip}", zipFinalPath);
            return true;
        }
        catch
        {
            // Nettoyage en cas d’erreur
            if (File.Exists(zipTempPath))
                File.Delete(zipTempPath);

            throw;
        }
    }
}
