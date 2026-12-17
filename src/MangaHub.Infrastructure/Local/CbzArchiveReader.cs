using System.IO.Compression;
using MangaHub.Core.Services;

namespace MangaHub.Infrastructure.Local;

public sealed class CbzArchiveReader : IArchiveReader
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".avif"
    };

    public int CountPages(string archivePath)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        return archive.Entries.Count(IsImage);
    }

    public Task<ArchivePage?> ReadPageAsync(string archivePath, int pageIndex, CancellationToken cancellationToken)
        => ReadPageAsync(archivePath, pageIndex, long.MaxValue, cancellationToken);

    public static async Task<ArchivePage?> ReadPageAsync(string archivePath, int pageIndex, long maxBytes, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var entry = archive.Entries.Where(IsImage).OrderBy(x => x.FullName, StringComparer.OrdinalIgnoreCase).Skip(pageIndex).FirstOrDefault();
        if (entry is null)
        {
            return null;
        }

        if (entry.Length > maxBytes) throw new InvalidDataException("Page exceeds diagnostic size limit.");
        await using var stream = entry.Open();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return new ArchivePage(entry.Name, GetContentType(entry.Name), buffer.ToArray());
    }

    public static async Task<Dictionary<int, string>> PageHashesAsync(string path, IReadOnlySet<int> indices,
        long maxBytes, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(path);
        var hashes = new Dictionary<int, string>();
        var index = -1;
        foreach (var entry in archive.Entries.Where(IsImage).OrderBy(x => x.FullName, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!indices.Contains(++index) || entry.Length > maxBytes) continue;
            await using var stream = entry.Open();
            hashes[index] = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct));
        }
        return hashes;
    }

    private static bool IsImage(ZipArchiveEntry entry) => ImageExtensions.Contains(Path.GetExtension(entry.FullName));

    private static string GetContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".avif" => "image/avif",
        _ => "image/jpeg"
    };
}
