using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LyricBridge
{
    /// <summary>
    /// 界面语言：与壁纸页面共用同一套 <c>locales/*.json</c>，构建时内嵌进 exe。
    /// 托盘菜单、气泡提示、消息框和调试页都从这里取文案；选择结果写入
    /// <c>data/ui-settings.json</c>（与歌词设置分开保存，互不覆盖）。
    /// </summary>
    internal static class I18n
    {
        internal const string SystemValue = "system";
        internal const string DefaultCode = "zh-chs";
        private const string FallbackCode = "en-us";

        /// <summary>支持的语言，顺序与壁纸的 36 种一致。</summary>
        internal static readonly string[] Codes =
        {
            "ar-sa", "be-by", "bg-bg", "cs-cz", "da-dk", "de-de", "el-gr", "en-us", "es-es", "eu-es",
            "fa-ir", "fi-fi", "fr-fr", "he-il", "hu-hu", "id-id", "it-it", "ja-jp", "ko-kr", "lt-lt",
            "nb-no", "nl-nl", "pl-pl", "pt-br", "pt-pt", "ro-ro", "ru-ru", "sk-sk", "sl-si", "sv-se",
            "th-th", "tr-tr", "uk-ua", "vi-vn", "zh-chs", "zh-cht"
        };

        private static readonly Dictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["zh"] = "zh-chs", ["zh-cn"] = "zh-chs", ["zh-sg"] = "zh-chs", ["zh-hans"] = "zh-chs",
            ["zh-tw"] = "zh-cht", ["zh-hk"] = "zh-cht", ["zh-mo"] = "zh-cht", ["zh-hant"] = "zh-cht",
            ["no"] = "nb-no", ["nb"] = "nb-no", ["nn"] = "nb-no", ["pt"] = "pt-pt"
        };

        private static readonly object Gate = new object();
        private static Dictionary<string, Dictionary<string, string>> _catalogs;
        private static string _current = DefaultCode;
        private static string _preference = DefaultCode;
        private static bool _loaded;

        private static string SettingsFile => Path.Combine(Program.DataDir, "ui-settings.json");

        /// <summary>当前生效的语言代码（一定是 36 种之一，不会是 "system"）。</summary>
        internal static string Current { get { EnsureLoaded(); return _current; } }

        /// <summary>用户的选择，可能是 "system"。</summary>
        internal static string Preference { get { EnsureLoaded(); return _preference; } }

        internal static bool IsRtl => Current.StartsWith("ar-", StringComparison.Ordinal)
            || Current.StartsWith("fa-", StringComparison.Ordinal)
            || Current.StartsWith("he-", StringComparison.Ordinal);

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            lock (Gate)
            {
                if (_loaded) return;
                LoadCatalogs();
                _preference = ReadPreference();
                _current = Resolve(_preference == SystemValue ? SystemLanguage() : _preference);
                _loaded = true;
            }
        }

        private static void LoadCatalogs()
        {
            _catalogs = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var assembly = typeof(I18n).Assembly;
            foreach (var code in Codes)
            {
                try
                {
                    using var stream = assembly.GetManifestResourceStream("LyricBridge.locales." + code + ".json");
                    if (stream == null) continue;
                    using var reader = new StreamReader(stream);
                    var map = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd());
                    if (map != null && map.Count > 0) _catalogs[code] = map;
                }
                catch { }
            }
        }

        internal static bool IsSupported(string code) => Array.IndexOf(Codes, Normalize(code)) >= 0;

        /// <summary>把任意语言标签归一化成 36 种之一；无法识别时回退英文。</summary>
        internal static string Normalize(string value)
        {
            var code = (value ?? "").Trim().ToLowerInvariant().Replace('_', '-');
            if (code.Length == 0) return FallbackCode;
            if (Array.IndexOf(Codes, code) >= 0) return code;
            if (Aliases.TryGetValue(code, out var alias)) return alias;
            if (code.StartsWith("zh-hant", StringComparison.Ordinal)) return "zh-cht";
            if (code.StartsWith("zh-hans", StringComparison.Ordinal)) return "zh-chs";
            string lang = code.Split('-')[0];
            if (lang == "zh") return DefaultCode;
            foreach (var supported in Codes)
            {
                if (supported.Split('-')[0] == lang) return supported;
            }
            return FallbackCode;
        }

        private static string Resolve(string value)
        {
            var code = Normalize(value);
            if (_catalogs == null || _catalogs.Count == 0 || _catalogs.ContainsKey(code)) return code;
            return _catalogs.ContainsKey(DefaultCode) ? DefaultCode : FallbackCode;
        }

        private static string SystemLanguage()
        {
            try
            {
                return CultureInfo.CurrentUICulture?.Name ?? DefaultCode;
            }
            catch { return DefaultCode; }
        }

        /// <summary>切换语言并保存；传 "system" 表示跟随系统。</summary>
        internal static void SetPreference(string preference)
        {
            EnsureLoaded();
            string stored = preference == SystemValue ? SystemValue : Resolve(preference);
            if (stored != SystemValue && !IsSupported(stored)) stored = DefaultCode;
            lock (Gate)
            {
                _preference = stored;
                _current = Resolve(stored == SystemValue ? SystemLanguage() : stored);
                try
                {
                    string file = SettingsFile;
                    string temp = file + ".tmp";
                    File.WriteAllText(temp, JsonSerializer.Serialize(new { language = stored }));
                    File.Move(temp, file, overwrite: true);
                }
                catch { }
            }
        }

        /// <summary>只切换当前文案语言，不改写设置文件（自检与 --dump-ui 用）。</summary>
        internal static void Preview(string code)
        {
            EnsureLoaded();
            lock (Gate) { _current = Resolve(code); }
        }

        private static string ReadPreference()
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(SettingsFile));
                if (document.RootElement.TryGetProperty("language", out var value) && value.ValueKind == JsonValueKind.String)
                {
                    string stored = value.GetString() ?? "";
                    if (stored == SystemValue) return SystemValue;
                    if (IsSupported(stored)) return Normalize(stored);
                }
            }
            catch { }
            return DefaultCode;
        }

        /// <summary>按当前语言取文案；缺键回退英文、再回退中文，最后返回键名。</summary>
        internal static string T(string key, params (string Name, object Value)[] args)
        {
            EnsureLoaded();
            string raw = Lookup(_current, key) ?? Lookup(FallbackCode, key) ?? Lookup(DefaultCode, key) ?? key;
            if (args == null || args.Length == 0) return raw;
            return Regex.Replace(raw, @"\{(\w+)\}", match =>
            {
                foreach (var (name, value) in args)
                {
                    if (name == match.Groups[1].Value) return value?.ToString() ?? "";
                }
                return match.Value;
            });
        }

        private static string Lookup(string code, string key)
        {
            if (_catalogs != null && _catalogs.TryGetValue(code, out var map) && map.TryGetValue(key, out var text)) return text;
            return null;
        }

        /// <summary>语言的母语名称（菜单里显示，保证任何界面语言下都能找到自己的语言）。</summary>
        internal static string NativeName(string code)
        {
            EnsureLoaded();
            return Lookup(code, "_name") ?? code;
        }

        /// <summary>RTL 语言的消息框选项。</summary>
        internal static System.Windows.Forms.MessageBoxOptions BoxOptions =>
            IsRtl ? System.Windows.Forms.MessageBoxOptions.RtlReading | System.Windows.Forms.MessageBoxOptions.RightAlign
                  : default;
    }
}
