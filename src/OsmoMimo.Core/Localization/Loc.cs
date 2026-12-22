using System.Globalization;

namespace OsmoMimo.Core.Localization;

public sealed record LanguageOption(string Code, string DisplayName);

/// <summary>
/// Runtime-switchable localization manager supporting zh-CN, zh-TW, en-US, ja-JP, and OS Auto.
/// Designed for unpackaged WinUI 3 apps where instant live language switching is needed without restart.
/// </summary>
public static partial class Loc
{
    public const string Auto = "auto";
    public const string ZhCn = "zh-CN";
    public const string ZhTw = "zh-TW";
    public const string EnUs = "en-US";
    public const string JaJp = "ja-JP";

    public static readonly IReadOnlyList<LanguageOption> Options = new[]
    {
        new LanguageOption(Auto, "跟随系统 / Auto"),
        new LanguageOption(ZhCn, "简体中文"),
        new LanguageOption(ZhTw, "繁體中文"),
        new LanguageOption(EnUs, "English"),
        new LanguageOption(JaJp, "日本語"),
    };

    public static event Action? LanguageChanged;

    private static string _configured = Auto;
    private static string _active = ResolveLanguage(Auto);

    public static string ConfiguredLanguage => _configured;
    public static string ActiveLanguage => _active;

    public static void SetLanguage(string? code, bool notify = true)
    {
        string norm = NormalizeOption(code);
        string resolved = ResolveLanguage(norm);
        bool changed = norm != _configured || resolved != _active;
        _configured = norm;
        _active = resolved;
        if (notify && changed)
            LanguageChanged?.Invoke();
    }

    public static string NormalizeOption(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return Auto;
        string c = code.Trim().ToLowerInvariant();
        return c switch
        {
            "zh-cn" or "zh-hans" or "zh-sg" => ZhCn,
            "zh-tw" or "zh-hant" or "zh-hk" or "zh-mo" => ZhTw,
            "en" or "en-us" or "en-gb" => EnUs,
            "ja" or "ja-jp" => JaJp,
            "auto" => Auto,
            _ when c.StartsWith("zh-tw") || c.StartsWith("zh-hk") || c.StartsWith("zh-hant") => ZhTw,
            _ when c.StartsWith("zh") => ZhCn,
            _ when c.StartsWith("ja") => JaJp,
            _ when c.StartsWith("en") => EnUs,
            _ => Auto,
        };
    }

    public static string ResolveLanguage(string? code)
    {
        string opt = NormalizeOption(code);
        if (opt != Auto) return opt;
        string sys = CultureInfo.CurrentUICulture.Name.ToLowerInvariant();
        if (sys.StartsWith("zh-tw") || sys.StartsWith("zh-hk") || sys.StartsWith("zh-mo") || sys.Contains("hant"))
            return ZhTw;
        if (sys.StartsWith("zh"))
            return ZhCn;
        if (sys.StartsWith("ja"))
            return JaJp;
        return EnUs;
    }

    public static string T(string key)
    {
        var table = _active switch
        {
            ZhTw => TableZhTw,
            EnUs => TableEnUs,
            JaJp => TableJaJp,
            _ => TableZhCn,
        };
        if (table.TryGetValue(key, out var val)) return val;
        if (TableZhCn.TryGetValue(key, out var fallbackCn)) return fallbackCn;
        if (TableEnUs.TryGetValue(key, out var fallbackEn)) return fallbackEn;
        return key;
    }

    public static string F(string key, params object[] args)
    {
        try { return string.Format(T(key), args); }
        catch { return T(key); }
    }

    /// <summary>Translates built-in default preset names without mutating user-renamed presets.</summary>
    public static string LocalizePresetName(string name) => name switch
    {
        "正中机位" => T("preset_center"),
        "桌面俯拍" => T("preset_desk"),
        "自拍机位" => T("preset_selfie"),
        "特写 2x" => T("preset_closeup"),
        _ => name,
    };
}
