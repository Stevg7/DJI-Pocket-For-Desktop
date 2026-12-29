using System.Buffers.Binary;
using System.Text;

namespace OsmoMimo.Core.Hardware.Wifi;

public sealed record Pocket3MediaItem(
    string Path,
    string ThumbPath,
    string? ProxyPath,
    string FileName,
    string Extension,
    bool IsVideo,
    int Storage,
    uint Handle,
    long SizeBytes,
    int DurationSec,
    string? Resolution,
    string? FpsLabel,
    bool Starred)
{
    public string SizeLabel => SizeBytes <= 0
        ? "--"
        : SizeBytes >= 1024L * 1024 * 1024
            ? $"{SizeBytes / (1024.0 * 1024 * 1024):F2} GB"
            : SizeBytes >= 1024L * 1024
                ? $"{SizeBytes / (1024.0 * 1024):F1} MB"
                : $"{SizeBytes / 1024.0:F0} KB";

    public string DurationLabel => !IsVideo || DurationSec <= 0
        ? ""
        : $"{DurationSec / 60:00}:{DurationSec % 60:00}";

    public string MetaLabel => string.Join(" · ",
        new[] { IsVideo ? DurationLabel : "照片", Resolution, FpsLabel, SizeLabel }
            .Where(s => !string.IsNullOrEmpty(s)));
}

public sealed record Pocket3MediaPage(
    List<Pocket3MediaItem> Items,
    bool HasMore,
    uint? NextSdCursor,
    string DiagnosticSummary);

/// <summary>
/// Structural decoder for DJI CompositePack 00/27 media manifests (ported from Osmosis CameraSession.kt).
/// Handles Pocket 3 video/photo/panorama records including f6/c7 still guard bytes and 4A 01 chunk reassembly.
/// </summary>
public static class Pocket3MediaManifest
{
    public enum StreamAnswer { Silent, Waiting, Empty, Streaming, Done }

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase) { "MP4", "MOV", "OSV", "INSV" };
    private static readonly HashSet<string> PhotoExts = new(StringComparer.OrdinalIgnoreCase) { "JPG", "JPEG", "DNG", "HEIC" };
    private static readonly HashSet<string> ProxyExts = new(StringComparer.OrdinalIgnoreCase) { "LRF", "LRV", "XRF" };
    private static readonly byte[] StarSignature = { 0x1B, 0x0A, 0x00, 0x00, 0x00, 0x02, 0x02, 0x01, 0x14, 0x02, 0x15, 0x03 };

    public static StreamAnswer EvaluateAnswer(IReadOnlyList<byte[]> payloads, byte counter)
    {
        bool start = false, state = false, data = false, closed = false;
        foreach (var pl in payloads)
        {
            if (pl.Length < 10 || pl[0] != 0x4A || pl[4] != counter) continue;
            switch (pl[1])
            {
                case 0x04: start = true; break;
                case 0x03: state = true; break;
                case 0x01:
                    data = true;
                    if ((pl[3] & 0x10) != 0) closed = true;
                    break;
            }
        }
        if (data) return closed ? StreamAnswer.Done : StreamAnswer.Streaming;
        if (start) return StreamAnswer.Empty;
        if (state) return StreamAnswer.Waiting;
        return StreamAnswer.Silent;
    }

    public static byte[] ReassembleChunks(IReadOnlyList<byte[]> payloads, byte counter)
    {
        using var ms = new MemoryStream();
        foreach (var pl in payloads)
        {
            if (pl.Length <= 10 || pl[0] != 0x4A || pl[1] != 0x01 || pl[4] != counter) continue;
            ms.Write(pl, 10, pl.Length - 10);
        }
        return ms.ToArray();
    }

    public static bool HasEndMarker(byte[] bytes)
    {
        for (int i = 0; i + 2 < bytes.Length; i++)
        {
            if (bytes[i] == 0x0C && bytes[i + 1] == 0x01 && bytes[i + 2] == 0x0D)
                return true;
        }
        return false;
    }

    public static int CountMediaPaths(byte[] bytes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int i = 0;
        while (i < bytes.Length)
        {
            if (TryReadPathField(bytes, i, 1, "DCIM/", out var val, out var end))
            {
                seen.Add(val);
                i = end;
            }
            else i++;
        }
        return seen.Count;
    }

    public static List<Pocket3MediaItem> Decode(byte[] manifest, int storage = 0)
    {
        if (manifest.Length == 0) return new List<Pocket3MediaItem>();
        var medias = new List<(int Pos, int End, string Path)>();
        int i = 0;
        while (i < manifest.Length)
        {
            if (TryReadPathField(manifest, i, 1, "DCIM/", out var val, out var end))
            {
                medias.Add((i, end, val));
                i = end;
            }
            else i++;
        }
        if (medias.Count == 0) return new List<Pocket3MediaItem>();

        var result = new List<Pocket3MediaItem>(medias.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int k = 0; k < medias.Count; k++)
        {
            var m = medias[k];
            int lo = k > 0 ? medias[k - 1].End : 0;
            int hi = k + 1 < medias.Count ? medias[k + 1].Pos : manifest.Length;
            var item = ResolveRecord(manifest, m.Path, lo, hi, m.Pos, storage);
            if (seen.Add(item.Path))
                result.Add(item);
        }
        return result;
    }

    private static Pocket3MediaItem ResolveRecord(byte[] bytes, string mediaDir, int lo, int hi, int selfPos, int storage)
    {
        int slash = mediaDir.LastIndexOf('/');
        string baseName = slash >= 0 ? mediaDir[(slash + 1)..] : mediaDir;

        // Thumbnail path: 1A <len> 00 00 00 02 MISC/...
        string? thumb = null;
        for (int t = lo; t < hi; t++)
        {
            if (TryReadPathField(bytes, t, 2, "MISC/", out var val, out _) && val.EndsWith(baseName, StringComparison.Ordinal))
            {
                thumb = val;
                break;
            }
        }

        // Extension from 0D <len> <base>.<ext>
        string ext = "";
        string? proxyExt = null;
        for (int n = lo; n < hi - 2; n++)
        {
            if (bytes[n] != 0x0D) continue;
            int len = bytes[n + 1];
            if (len <= baseName.Length || n + 2 + len > bytes.Length) continue;
            string v = Encoding.Latin1.GetString(bytes, n + 2, len);
            if (v.Length > baseName.Length + 1 && v.StartsWith(baseName, StringComparison.Ordinal) && v[baseName.Length] == '.')
            {
                string e = v[(baseName.Length + 1)..].ToUpperInvariant();
                if (VideoExts.Contains(e) || PhotoExts.Contains(e)) ext = e;
                else if (ProxyExts.Contains(e)) proxyExt = e;
            }
        }

        bool isVideo = VideoExts.Contains(ext);
        int markerEnd = (selfPos > lo && selfPos <= hi) ? selfPos : hi;

        // Locate [03|00] [FF|FE] 19 06 header marker strictly before this record's own media path
        int head = -1;
        for (int m = lo; m < markerEnd - 4; m++)
        {
            byte kind = bytes[m], star = bytes[m + 1];
            if ((kind is 0x03 or 0x00) && (star is 0xFF or 0xFE)
                && bytes[m + 2] == 0x19 && bytes[m + 3] == 0x06 && m >= 8)
            {
                head = m - 8;
                break;
            }
        }
        if (head < 0 && isVideo && selfPos >= 21 && selfPos <= bytes.Length
            && bytes[selfPos - 7] == 0x19 && bytes[selfPos - 6] == 0x06 && bytes[selfPos - 9] == 0x03)
        {
            head = selfPos - 17;
        }

        bool hasMarker = head >= 0;
        long sizeBytes = 0;
        string? photoRes = null;

        if (!isVideo)
        {
            int fixedTag = selfPos - 7;
            if (selfPos >= 21 && fixedTag + 1 < bytes.Length && bytes[fixedTag] == 0x19 && bytes[fixedTag + 1] == 0x06)
            {
                sizeBytes = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(fixedTag - 14, 4));
                if (baseName.StartsWith("DJI_", StringComparison.Ordinal) && fixedTag + 66 <= bytes.Length)
                {
                    uint w = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(fixedTag + 58, 4));
                    uint h = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(fixedTag + 62, 4));
                    if (w is >= 1 and <= 60000 && h is >= 1 and <= 60000) photoRes = $"{w}×{h}";
                }
            }
            for (int q = lo; sizeBytes == 0 && q < markerEnd - 3; q++)
            {
                if ((bytes[q] is 0xFF or 0xFE) && bytes[q + 1] == 0x19 && bytes[q + 2] == 0x06)
                {
                    int mk = q + 1;
                    if (mk >= 14) sizeBytes = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(mk - 14, 4));
                    if (baseName.StartsWith("DJI_", StringComparison.Ordinal) && mk + 66 <= bytes.Length)
                    {
                        uint w = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(mk + 58, 4));
                        uint h = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(mk + 62, 4));
                        if (w is >= 1 and <= 60000 && h is >= 1 and <= 60000) photoRes = $"{w}×{h}";
                    }
                    break;
                }
            }
        }
        else if (hasMarker && head >= 4)
        {
            sizeBytes = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(head - 4, 4));
        }

        uint handle = 0;
        if (hasMarker)
            handle = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(head, 4));
        else if (selfPos >= 17 && selfPos <= bytes.Length && bytes[selfPos - 7] == 0x19 && bytes[selfPos - 6] == 0x06)
            handle = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(selfPos - 17, 4));

        int durationSec = (isVideo && hasMarker && head + 6 <= bytes.Length)
            ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(head + 4, 2))
            : 0;
        int fpsCode = (isVideo && hasMarker && head + 6 < bytes.Length) ? bytes[head + 6] : -1;
        int resCode = (isVideo && hasMarker && head + 7 < bytes.Length) ? bytes[head + 7] : -1;

        string? fpsLabel = fpsCode switch
        {
            1 => "24fps", 2 => "25fps", 3 => "30fps", 4 => "48fps", 5 => "50fps",
            6 => "60fps", 7 => "120fps", 8 => "240fps", 10 => "100fps", 11 => "96fps", 29 => "15fps",
            _ => null,
        };
        string? resolution = resCode >= 0 ? MapResolution(resCode) : photoRes;

        bool starred = CheckStarSignature(bytes, Math.Max(0, selfPos >= 0 ? selfPos : lo), hi);

        string fullPath = ext.Length > 0 ? $"{mediaDir}.{ext}" : mediaDir;
        string fileName = ext.Length > 0 ? $"{baseName}.{ext}" : baseName;
        string thumbPath = (thumb ?? (mediaDir.StartsWith("DCIM/", StringComparison.Ordinal)
            ? "MISC/THM/" + mediaDir[5..]
            : mediaDir)) + ".scr";

        // Pocket 3 never lists .LRF in the manifest; derive candidate proxy path for videos so HTTP can try it first.
        string? proxyPath = proxyExt != null
            ? $"{mediaDir}.{proxyExt}"
            : (isVideo ? $"{mediaDir}.LRF" : null);

        return new Pocket3MediaItem(
            Path: fullPath,
            ThumbPath: thumbPath,
            ProxyPath: proxyPath,
            FileName: fileName,
            Extension: ext,
            IsVideo: isVideo,
            Storage: storage,
            Handle: handle,
            SizeBytes: sizeBytes,
            DurationSec: durationSec,
            Resolution: resolution,
            FpsLabel: isVideo ? fpsLabel : null,
            Starred: starred);
    }

    private static bool CheckStarSignature(byte[] bytes, int lo, int hi)
    {
        int end = Math.Min(hi, bytes.Length - StarSignature.Length - 1);
        for (int i = lo; i <= end; i++)
        {
            if (bytes[i] != StarSignature[0]) continue;
            if (bytes.AsSpan(i, StarSignature.Length).SequenceEqual(StarSignature))
                return bytes[i + StarSignature.Length] == 0x01;
        }
        return false;
    }

    private static bool TryReadPathField(byte[] bytes, int i, byte sub, string prefix, out string value, out int end)
    {
        value = "";
        end = i;
        if (i + 6 > bytes.Length || bytes[i] != 0x1A) return false;
        if (bytes[i + 2] != 0 || bytes[i + 3] != 0 || bytes[i + 4] != 0 || bytes[i + 5] != sub) return false;
        int slen = bytes[i + 1] - 6;
        if (slen < prefix.Length || i + 6 + slen > bytes.Length) return false;
        string s = Encoding.Latin1.GetString(bytes, i + 6, slen);
        if (!s.StartsWith(prefix, StringComparison.Ordinal)) return false;
        foreach (char c in s)
        {
            if (c < 0x20 || c > 0x7E) return false;
        }
        value = s;
        end = i + 6 + slen;
        return true;
    }

    private static string? MapResolution(int code) => code switch
    {
        10 => "1080p",
        12 => "1080p 4:3",
        16 => "4K",
        45 => "2.7K",
        66 => "1080p 9:16",
        67 => "2.7K 9:16",
        95 => "2.7K 4:3",
        103 => "4K 4:3",
        105 => "1080p 1:1",
        106 => "2160p 1:1",
        107 => "3K 1:1",
        108 => "3K 9:16",
        125 => "4K 1:1",
        _ => null,
    };
}
