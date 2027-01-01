namespace OsmoMimo.Core.Media;

/// <summary>Shared locator for ffmpeg.exe across bundled folder, PATH, and WinGet installs.</summary>
public static class FfmpegLocator
{
    private static readonly object LockObj = new();
    private static string? _cachedPath;
    private static bool _searched;

    public static string? Find(bool forceRefresh = false)
    {
        lock (LockObj)
        {
            if (_searched && !forceRefresh && (_cachedPath == null || File.Exists(_cachedPath)))
                return _cachedPath;

            _searched = true;
            _cachedPath = SearchCore();
            return _cachedPath;
        }
    }

    public static bool IsAvailable(bool forceRefresh = false) => Find(forceRefresh) != null;

    private static string? SearchCore()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(bundled)) return bundled;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim();
            if (trimmed.Length == 0) continue;
            try
            {
                var candidate = Path.Combine(trimmed, "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localData))
        {
            var wingetLink = Path.Combine(localData, "Microsoft", "WinGet", "Links", "ffmpeg.exe");
            if (File.Exists(wingetLink)) return wingetLink;

            var wingetPkgs = Path.Combine(localData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetPkgs))
            {
                try
                {
                    var found = Directory.EnumerateFiles(wingetPkgs, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (!string.IsNullOrEmpty(found)) return found;
                }
                catch { }
            }
        }
        return null;
    }
}
