using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace OsmoMimo.Core.Hardware.Wifi;

/// <summary>
/// HTTP client for Pocket 3's internal lighttpd server (http://192.168.2.1/v2?storage={0|1}&amp;path=...).
/// Supports storage auto-detection, cached .scr JPEG thumbnails, .LRF proxy lookup, and resumable downloads.
/// </summary>
public sealed class Pocket3HttpMediaClient : IDisposable
{
    private const int MaxThumbCacheEntries = 120;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, byte[]> _thumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _thumbOrder = new();
    private readonly object _thumbLock = new();
    private string _cameraIp = Pocket3WifiService.DefaultCameraIp;
    private int? _detectedStorage;

    public Pocket3HttpMediaClient()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 4,
        })
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
    }

    public void Configure(string cameraIp)
    {
        if (!string.Equals(_cameraIp, cameraIp, StringComparison.OrdinalIgnoreCase))
        {
            _cameraIp = cameraIp;
            _detectedStorage = null;
            lock (_thumbLock)
            {
                _thumbCache.Clear();
                _thumbOrder.Clear();
            }
        }
    }

    public string BuildUrl(int storage, string path) =>
        $"http://{_cameraIp}/v2?storage={storage}&path={Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.Ordinal)}";

    public async Task<int> ResolveStorageAsync(Pocket3MediaItem sample, CancellationToken ct = default)
    {
        if (_detectedStorage.HasValue) return _detectedStorage.Value;
        // Pocket 3 single microSD store is typically storage=0; probe 0 then 1 cleanly via HEAD.
        foreach (int s in new[] { sample.Storage, sample.Storage == 0 ? 1 : 0 })
        {
            if (await ExistsAsync(BuildUrl(s, sample.Path), ct))
            {
                _detectedStorage = s;
                return s;
            }
            if (await ExistsAsync(BuildUrl(s, sample.ThumbPath), ct))
            {
                _detectedStorage = s;
                return s;
            }
        }
        return sample.Storage;
    }

    public async Task<string> ResolvePlaybackUrlAsync(Pocket3MediaItem item, bool preferProxy = true, CancellationToken ct = default)
    {
        int s = await ResolveStorageAsync(item, ct);
        if (preferProxy && item.IsVideo && !string.IsNullOrEmpty(item.ProxyPath))
        {
            string proxyUrl = BuildUrl(s, item.ProxyPath);
            if (await ExistsAsync(proxyUrl, ct))
                return proxyUrl;
        }
        return BuildUrl(s, item.Path);
    }

    public async Task<byte[]?> FetchThumbnailAsync(Pocket3MediaItem item, CancellationToken ct = default)
    {
        if (_thumbCache.TryGetValue(item.ThumbPath, out var cached))
            return cached;

        int s = await ResolveStorageAsync(item, ct);
        var url = BuildUrl(s, item.ThumbPath);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
            if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8) return null; // verify JPEG SOI
            lock (_thumbLock)
            {
                if (_thumbCache.TryAdd(item.ThumbPath, bytes))
                {
                    _thumbOrder.Enqueue(item.ThumbPath);
                    while (_thumbOrder.Count > MaxThumbCacheEntries)
                    {
                        var oldest = _thumbOrder.Dequeue();
                        _thumbCache.TryRemove(oldest, out _);
                    }
                }
            }
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    public async Task<byte[]?> FetchBytesAsync(Pocket3MediaItem item, int timeoutSeconds = 20, CancellationToken ct = default)
    {
        int s = await ResolveStorageAsync(item, ct);
        var url = BuildUrl(s, item.Path);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, cts.Token);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadAsByteArrayAsync(cts.Token);
    }

    public async Task DownloadToFileAsync(
        Pocket3MediaItem item,
        string localPath,
        IProgress<(long Done, long Total)>? progress = null,
        CancellationToken ct = default)
    {
        int s = await ResolveStorageAsync(item, ct);
        string url = BuildUrl(s, item.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(localPath) ?? ".");

        long total = item.SizeBytes;
        long existing = 0;
        if (File.Exists(localPath))
        {
            var info = new FileInfo(localPath);
            existing = info.Length;
            if (total <= 0 && existing > 0)
            {
                // Manifest did not include size: probe HEAD before sending Range to avoid HTTP 416 on already-complete files.
                long headLen = await GetContentLengthAsync(url, ct);
                if (headLen > 0) total = headLen;
            }
            if (total > 0 && existing == total)
            {
                progress?.Report((total, total));
                return;
            }
            if (total > 0 && existing > total)
            {
                File.Delete(localPath);
                existing = 0;
            }
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (existing > 0 && resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            long headLen = await GetContentLengthAsync(url, ct);
            if (headLen > 0 && existing >= headLen)
            {
                progress?.Report((existing, headLen));
                return;
            }
            // Stale partial file whose range no longer matches; restart cleanly
            File.Delete(localPath);
            existing = 0;
            using var retryResp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            retryResp.EnsureSuccessStatusCode();
            await CopyResponseToFileAsync(retryResp, localPath, 0, total, progress, ct);
            return;
        }
        if (existing > 0 && resp.StatusCode == HttpStatusCode.OK)
        {
            // Server ignored Range; restart cleanly
            existing = 0;
        }
        resp.EnsureSuccessStatusCode();
        await CopyResponseToFileAsync(resp, localPath, existing, total, progress, ct);
    }

    private async Task CopyResponseToFileAsync(
        HttpResponseMessage resp,
        string localPath,
        long existing,
        long total,
        IProgress<(long Done, long Total)>? progress,
        CancellationToken ct)
    {
        if (resp.Content.Headers.ContentRange?.Length is long crLen && crLen > 0)
            total = crLen;
        else if (resp.Content.Headers.ContentLength is long cl && cl > 0)
            total = existing + cl;

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(
            localPath,
            existing > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128 * 1024,
            useAsync: true);

        var buf = new byte[128 * 1024];
        long done = existing;
        int read;
        long lastEmit = 0;
        while ((read = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, read), ct);
            done += read;
            if (done - lastEmit >= 256 * 1024 || (total > 0 && done >= total))
            {
                lastEmit = done;
                progress?.Report((done, total));
            }
        }
        progress?.Report((done, Math.Max(done, total)));
    }

    private async Task<long> GetContentLengthAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return 0;
            return resp.Content.Headers.ContentLength ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private async Task<bool> ExistsAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose() => _http.Dispose();
}
