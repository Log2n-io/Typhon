namespace Mmorpg.Asset;

/// <summary>Where the published files are read from: a local folder (offline generators) or an asset server.</summary>
public interface IAssetSource
{
    /// <summary>The bytes of one published file, by the name the catalogue gives (ASSET_FORMAT rule 6).</summary>
    Task<byte[]> ReadAsync(string fileName, CancellationToken ct = default);
}

/// <summary>A published folder on disk (<c>asset index</c>'s build/assets, or an unpacked Release).</summary>
public sealed class DirectoryAssetSource(string directory) : IAssetSource
{
    public string Directory { get; } = directory;

    public async Task<byte[]> ReadAsync(string fileName, CancellationToken ct = default)
    {
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(".."))
        {
            throw new AssetFormatException($"'{fileName}' is not a published file name (one flat folder, ASSET_FORMAT §3)");
        }

        var path = Path.Combine(Directory, fileName);
        try
        {
            return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new AssetFormatException($"{path}: {ex.Message}", ex);
        }
    }
}

/// <summary>An asset server (<c>asset serve</c> on 5300, later the CDN).</summary>
public sealed class HttpAssetSource(HttpClient http, Uri baseUri) : IAssetSource
{
    private readonly Uri _base = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");

    public async Task<byte[]> ReadAsync(string fileName, CancellationToken ct = default)
    {
        var uri = new Uri(_base, fileName);
        using var res = await http.GetAsync(uri, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            throw new AssetFormatException($"GET {uri}: HTTP {(int)res.StatusCode}");
        }

        return await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }
}
