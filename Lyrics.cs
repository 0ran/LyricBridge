using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LyricBridge
{
    internal sealed class LyricCandidate
    {
        public string Id = Guid.NewGuid().ToString("N");
        public string Source = "", RemoteId = "", AccessKey = "";
        public long QqSongId;
        public string Title = "", Artist = "", Album = "";
        public double Duration, Score;
        public LyricDoc Document;
        public object Summary => new { id = Id, source = Source, title = Title, artist = Artist,
            album = Album, duration = Duration, score = Math.Round(Score, 2), synced = Document?.Synced };
    }

    internal static class LyricLoader
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { IncludeFields = true };
        private static readonly string SettingsFile = Path.Combine(Program.DataDir, "lyrics-settings.json");
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 2_000_000 };
        private static readonly (bool Online, string Source) InitialSettings = ReadSettings();
        internal static volatile bool OnlineEnabled = InitialSettings.Online;
        internal static volatile string PreferredSource = InitialSettings.Source;
        internal static bool IsSupportedSource(string source) => source is "" or "netease" or "qq" or "lrclib";
        internal static string SourceName(string source) => source switch {
            "spotify" => I18n.T("brand_spotify"), "apple" => I18n.T("brand_apple"), "qq" => I18n.T("brand_qq"),
            "netease" => I18n.T("brand_netease"), "kugou" => I18n.T("brand_kugou"), "lrclib" => I18n.T("brand_lrclib"),
            _ => I18n.T("name_selected_source") };
        internal static string UnavailableSource(string source) => source is "spotify" or "apple"
            ? I18n.T("note_native_missing", ("source", SourceName(source))) : "";
        internal static bool AllowsSource(string source, string fixedSource) => fixedSource.Length == 0 || source == fixedSource;

        private static (bool Online, string Source) ReadSettings()
        {
            try
            {
                using var settings = JsonDocument.Parse(File.ReadAllText(SettingsFile));
                var root = settings.RootElement;
                bool online = !root.TryGetProperty("online", out var enabled) || enabled.ValueKind != JsonValueKind.False;
                string source = root.TryGetProperty("source", out var provider) && provider.ValueKind == JsonValueKind.String
                    ? provider.GetString() : "";
                return (online, IsSupportedSource(source) ? source : "");
            }
            catch { return (true, ""); }
        }
        internal static void ApplySettings(PlayState state, bool? online = null, string source = null)
        {
            lock (state.Gate)
            {
                bool enabled = online ?? OnlineEnabled;
                string preferred = source ?? PreferredSource;
                if (enabled == OnlineEnabled && preferred == PreferredSource) return;

                string tempFile = SettingsFile + ".tmp";
                File.WriteAllText(tempFile, JsonSerializer.Serialize(new { online = enabled, source = preferred }));
                File.Move(tempFile, SettingsFile, overwrite: true);
                OnlineEnabled = enabled;
                PreferredSource = preferred;
                Retry(state);
            }
        }
        // 繁 → 简先折叠：Spotify 给繁体，网易云 / QQ 存简体，不折叠会「有数据却匹配不上」。
        public static string Norm(string value) => Regex.Replace(HanVariants.Apply(value).Normalize(NormalizationForm.FormKC).ToLowerInvariant(), @"[^\p{L}\p{Nd}]", "");
        private static string Version(string value) => string.Join("|", Regex.Matches(value ?? "", @"(?i)\b(?:live|concert|remix|instrumental|acoustic|clean|explicit|radio\s+edit|DJ)\b|演唱会|演唱會|伴奏|现场|翻唱|加速|慢速").Select(m => Regex.Replace(m.Value.ToLowerInvariant(), @"\s+", " ")).Distinct().OrderBy(x => x));
        private static string TitleIdentity(string value)
        {
            // Providers reorder/merge trailing edition labels. Preserve every
            // label (especially Clean/Live/Remix); only their grouping is cosmetic.
            string title = WebUtility.HtmlDecode(value ?? "").Normalize(NormalizationForm.FormKC).Trim();
            var labels = new List<string>();
            Match suffix;
            while ((suffix = Regex.Match(title, @"(?:\(([^()]*)\)|\[([^\[\]]*)\])\s*$")).Success)
            {
                string content = suffix.Groups[1].Success ? suffix.Groups[1].Value : suffix.Groups[2].Value;
                labels.AddRange(content.Split('|').Select(Norm).Where(x => x.Length > 0));
                title = title[..suffix.Index].TrimEnd();
            }
            return Norm(title) + (labels.Count == 0 ? "" : "|" + string.Join("|", labels.Distinct().OrderBy(x => x, StringComparer.Ordinal)));
        }
        internal static bool LiveAlbum(string value) => Regex.IsMatch(value ?? "", @"(?i)\blive\b|concert|演唱会|演唱會|现场");
        internal static bool AllowsShortPlayback(string player) => (player ?? "").Contains("splayer", StringComparison.OrdinalIgnoreCase);
        private static bool ShortPlayback(double candidateDuration, double duration) => duration > 0 && candidateDuration > duration + Math.Max(8, duration * .04);
        internal static double Score(LyricCandidate candidate, string title, string artist, string album, double duration, bool allowShortPlayback = false)
        {
            bool sameAlbum = Norm(album).Length > 0 && Norm(candidate.Album) == Norm(album);
            if (Norm(album).Length > 0 && Norm(candidate.Album).Length > 0 && !sameAlbum) return 0;
            if (Norm(artist).Length == 0 && (!sameAlbum || duration <= 0 || candidate.Duration <= 0)) return 0;
            double score = Score(candidate.Title, candidate.Artist, title, artist, candidate.Duration, duration, allowShortPlayback && sameAlbum);
            if (LiveAlbum(candidate.Album) != LiveAlbum(album) && candidate.Album.Length > 0 && !LiveAlbum(title)) return 0;
            return score;
        }
        public static double Score(string candidateTitle, string candidateArtist, string title, string artist, double candidateDuration, double duration, bool allowShortPlayback = false)
        {
            string a = Norm(candidateTitle), b = Norm(title), ca = Norm(candidateArtist), ar = Norm(artist);
            if (a.Length == 0 || b.Length == 0 || Version(candidateTitle) != Version(title)) return 0;
            // Title/artist identity is mandatory; duration alone can never make a match.
            double titleScore = a == b || TitleIdentity(candidateTitle) == TitleIdentity(title) ? 1
                : a.Contains(b) || b.Contains(a) ? (double)Math.Min(a.Length, b.Length) / Math.Max(a.Length, b.Length) : 0;
            if (titleScore < .85) return 0;
            double artistScore = ar.Length == 0 ? .4 : ca == ar ? 1 : ca.Length > 0 && (ca.Contains(ar) || ar.Contains(ca)) ? .85 : 0;
            if (ar.Length > 0 && artistScore == 0) return 0;
            double durationScore = .5;
            if (duration > 0 && candidateDuration > 0)
            {
                double delta = Math.Abs(candidateDuration - duration);
                if (delta > Math.Max(8, duration * .04))
                {
                    // SPlayer may report the playable excerpt length instead of the catalogue duration.
                    // Only exact title, full artist credit and album identities may relax this check.
                    if (!allowShortPlayback || !ShortPlayback(candidateDuration, duration) || titleScore != 1 || ca != ar || ar.Length == 0) return 0;
                }
                else durationScore = Math.Max(0, 1 - delta / 12);
            }
            return .65 * titleScore + .25 * artistScore + .1 * durationScore;
        }

        private static string CachePath(string title, string artist, string album) => Path.Combine(Program.DataDir, "cache",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Norm(title) + "|" + Norm(artist) + "|" + Norm(album)))) + ".json");
        public static void ClearCache(string title, string artist, string album) => File.Delete(CachePath(title, artist, album));
        internal static void ClearAutomaticCache(string title, string artist, string album)
        {
            var path = CachePath(title, artist, album);
            if (!File.Exists(path)) return;
            var cached = JsonSerializer.Deserialize<LyricDoc>(File.ReadAllText(path), Json);
            if (cached?.Manual == true) throw new InvalidOperationException("当前歌曲已手动绑定歌词。可搜索后重新绑定，或导入其他歌词。");
            File.Delete(path);
        }
        public static void Save(string title, string artist, string album, LyricDoc doc)
        {
            if (!doc.Ok) return;
            try
            {
                string target = CachePath(title, artist, album);
                doc.MatchVersion = 1;
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(doc, Json));
                File.Move(temp, target, true);
            }
            catch (Exception ex) { Console.WriteLine("[缓存] " + ex.Message); }
        }
        private static LyricDoc Local(string title, string artist, string album, double duration, string fixedSource, bool allowShortPlayback)
        {
            try
            {
                var doc = JsonSerializer.Deserialize<LyricDoc>(File.ReadAllText(CachePath(title, artist, album)), Json);
                if (doc?.Ok == true && (doc.Manual || doc.Source == "local" || doc.MatchVersion == 1) && AllowsSource(doc.Source, fixedSource) && (doc.Manual || duration <= 0 || doc.Duration <= 0 || Math.Abs(duration - doc.Duration) <= 8
                    || allowShortPlayback && Norm(artist).Length > 0 && Norm(album).Length > 0 && ShortPlayback(doc.Duration, duration)))
                {
                    if (!doc.Note.StartsWith("本地缓存 · ", StringComparison.Ordinal)) doc.Note = "本地缓存 · " + doc.Note;
                    if (fixedSource.Length > 0) doc.Trace = new List<string> { "本次读取" + SourceName(fixedSource) + "的本地缓存歌词，未请求其他平台。" };
                    return doc;
                }
            }
            catch { }
            if (fixedSource.Length > 0) return null;
            // Only exact filenames: fuzzy local matches used to override better online versions.
            var dirs = new List<string> { Path.Combine(Program.DataDir, "lyrics"), Path.Combine(AppContext.BaseDirectory, "lyrics") };
            foreach (var folder in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
                try { foreach (var dir in Directory.EnumerateDirectories(Environment.GetFolderPath(folder), "foobar2000*"))
                    { dirs.Add(Path.Combine(dir, "lyrics")); dirs.Add(Path.Combine(dir, "eslyric-data", "lyrics")); } } catch { }
            var names = new[] { artist + " - " + title, title + " - " + artist, title };
            foreach (var dir in dirs)
                foreach (var name in names)
                    foreach (var ext in new[] { ".lrc", ".txt" })
                    {
                        string safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                        string file = Path.Combine(dir, safe + ext);
                        try
                        {
                            if (!File.Exists(file) || new FileInfo(file).Length > 500_000) continue;
                            var doc = FromText(File.ReadAllText(file), "local");
                            if (doc.Ok) { doc.Note = Path.GetFileName(file); doc.Score = 1; return doc; }
                        }
                        catch { }
                    }
            return null;
        }

        public static LyricDoc FromText(string text, string source, string translation = "")
        {
            text = WebUtility.HtmlDecode(text ?? "");
            var doc = new LyricDoc { Source = source, Lines = Lrc.Parse(text, out _) };
            doc.Synced = doc.Lines.Count > 0;
            if (!doc.Synced) doc.Plain = text.Trim();
            if (doc.Synced && !string.IsNullOrWhiteSpace(translation))
                foreach (var line in Lrc.Parse(WebUtility.HtmlDecode(translation), out _))
                {
                    var original = doc.Lines.FirstOrDefault(x => Math.Abs(x.T - line.T) < .06);
                    if (original != null && !original.Text.Split('\n').Contains(line.Text)) original.Text += "\n" + line.Text;
                }
            return doc;
        }

        public static void Retry(PlayState state)
        {
            lock (state.Gate)
            {
                state.LyricCancel?.Cancel(); state.LyricCancel = null; state.LyricRevision++;
                state.LyricBusy = false; state.LyricAttempts = 0; state.NextLyricTry = 0;
                state.Lyr = new LyricDoc();
            }
        }

        public static async Task LoadAsync(PlayState state, string key, string title, string artist, string album, double duration)
        {
            CancellationTokenSource cancel; long revision; string fixedSource; bool allowShortPlayback;
            lock (state.Gate)
            {
                if (state.Key != key || state.LyricBusy) return;
                state.LyricBusy = true;
                state.LyricCancel?.Cancel();
                cancel = state.LyricCancel = new CancellationTokenSource(TimeSpan.FromSeconds(22));
                revision = ++state.LyricRevision;
                fixedSource = PreferredSource;
                allowShortPlayback = AllowsShortPlayback(state.Player);
                state.Lyr = new LyricDoc { Source = "searching", Note = I18n.T("note_searching") };
            }
            try
            {
                var doc = await ResolveAsync(title, artist, album, duration, cancel.Token, fixedSource, allowShortPlayback);
                lock (state.Gate)
                    if (state.Key == key && state.LyricRevision == revision && !cancel.IsCancellationRequested)
                    { state.SetLyric(doc); Save(title, artist, album, doc); }
            }
            catch (OperationCanceledException)
            {
                lock (state.Gate) if (state.Key == key && state.LyricRevision == revision)
                    state.SetLyric(new LyricDoc { Source = "error", Note = I18n.T("note_timeout") });
            }
            catch (Exception ex)
            {
                lock (state.Gate) if (state.Key == key && state.LyricRevision == revision)
                    state.SetLyric(new LyricDoc { Source = "error", Note = ex.Message });
            }
            finally
            {
                lock (state.Gate) if (state.LyricRevision == revision)
                { state.LyricBusy = false; state.NextLyricTry = PlayState.Now + (state.LyricAttempts < 3 ? 12 : 120); state.LyricCancel = null; }
                cancel.Dispose();
            }
        }
        public static Task<LyricDoc> ResolveForTest(string title, string artist, double duration) => ResolveAsync(title, artist, "", duration, CancellationToken.None);
        internal static async Task<LyricDoc> ResolveAsync(string title, string artist, string album, double duration, CancellationToken token, string fixedSource = "", bool allowShortPlayback = false)
        {
            string unavailable = UnavailableSource(fixedSource);
            if (unavailable.Length > 0) return new LyricDoc { Source = "none", Note = unavailable };
            if (fixedSource == "unsupported") return new LyricDoc { Source = "none", Note = "所选播放器尚无可用的固定歌词接口，或不能确定内部音源；不会搜索其他平台。可手动导入歌词。" };
            void ExplainShortPlayback(LyricDoc doc)
            {
                if (allowShortPlayback && ShortPlayback(doc.Duration, duration))
                {
                    string note = "播放器上报 " + duration.ToString("0.#", CultureInfo.InvariantCulture) + " 秒，歌词版本 " + doc.Duration.ToString("0.#", CultureInfo.InvariantCulture)
                        + " 秒；歌名、完整歌手署名及专辑一致，按短片段匹配；保留原始歌词时间戳，进度仍跟随播放器。";
                    if (!doc.Trace.Contains(note)) doc.Trace.Add(note);
                }
            }
            var local = Local(title, artist, album, duration, fixedSource, allowShortPlayback);
            if (local != null) { ExplainShortPlayback(local); return local; }
            if (!OnlineEnabled) return new LyricDoc { Source = "local-only", Note = I18n.T("note_online_off") };
            var (candidates, trace) = await SearchAsync(title, artist, duration, token, album, fixedSource, allowShortPlayback);
            LyricDoc plain = null;
            foreach (var candidate in candidates.Where(c => c.Score >= .84).GroupBy(c => c.Source).SelectMany(g => g.Take(2)).OrderByDescending(c => c.Score))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var doc = await FetchAsync(candidate, token);
                    if (!doc.Ok) continue;
                    doc.Trace = trace;
                    if (doc.Synced || doc.Instrumental) { ExplainShortPlayback(doc); return doc; }
                    plain ??= doc;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { trace.Add(candidate.Source + " 歌词读取失败: " + ex.Message); }
            }
            if (plain != null) { ExplainShortPlayback(plain); return plain; }
            return new LyricDoc { Source = "none", Trace = trace,
                Note = fixedSource.Length > 0 ? I18n.T("note_fixed_miss", ("source", SourceName(fixedSource)))
                    : candidates.Count > 0 ? I18n.T("note_no_match") : I18n.T("note_nothing") };
        }

        private static string Str(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
        private static double Num(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? n : 0;
        private static string Artists(JsonElement e, string key) => e.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array ? string.Join(" / ", arr.EnumerateArray().Select(x => Str(x, "name"))) : "";
        private static string Esc(string s) => Uri.EscapeDataString(s ?? "");
        private static async Task<JsonDocument> Get(string url, CancellationToken token)
        {
            if (!OnlineEnabled) throw new InvalidOperationException("在线查询已关闭");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("TidalRoomLyrics/2.0");
            req.Headers.Referrer = new Uri(url.Contains("qq.com") ? "https://y.qq.com/" : url.Contains("163.com") ? "https://music.163.com/" : "https://lrclib.net/");
            using var response = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, token);
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        }

        public static async Task<(List<LyricCandidate> Candidates, List<string> Trace)> SearchAsync(string title, string artist, double duration, CancellationToken token, string album = "", string fixedSource = "", bool allowShortPlayback = false)
        {
            string unavailable = UnavailableSource(fixedSource);
            if (unavailable.Length > 0) throw new InvalidOperationException(unavailable);
            if (fixedSource == "unsupported") throw new InvalidOperationException("所选播放器尚无可用的固定歌词接口，或不能确定内部音源；不会搜索其他平台。可手动导入歌词。");
            if (string.IsNullOrWhiteSpace(title) || title.Length > 300 || artist.Length > 300 || album.Length > 300) throw new ArgumentException(I18n.T("err_track_info"));
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(12));
            var tasks = new[] { "lrclib", "netease", "qq" }.Where(source => AllowsSource(source, fixedSource)).Select(async source =>
            {
                try
                {
                    var result = await SearchSource(source, title, artist, album, duration, budget.Token);
                    return (Items: result, Trace: source + "：" + result.Count + " 个候选");
                }
                catch (Exception ex) { return (Items: new List<LyricCandidate>(), Trace: source + "：" + (ex is OperationCanceledException ? "超时或取消" : ex.Message)); }
            });
            var results = await Task.WhenAll(tasks);
            token.ThrowIfCancellationRequested();
            var all = results.SelectMany(r => r.Items).ToList();
            foreach (var c in all)
            {
                c.Score = Score(c, title, artist, album, duration, allowShortPlayback);
            }
            var trace = results.Select(r => r.Trace).ToList();
            foreach (var source in new[] { "lrclib", "netease", "qq" })
            {
                var best = all.Where(c => c.Source == source).OrderByDescending(c => c.Score).FirstOrDefault();
                if (best != null) trace.Add(source + "：自动匹配 " + all.Count(c => c.Source == source && c.Score >= .84)
                    + " 个；最佳候选「" + best.Title + "」 / " + best.Artist + " / " + best.Duration.ToString("0.#", CultureInfo.InvariantCulture)
                    + " 秒 / 得分 " + best.Score.ToString("0.00", CultureInfo.InvariantCulture));
            }
            return (all.OrderByDescending(c => c.Score).Take(40).ToList(), trace);
        }

        private static async Task<List<LyricCandidate>> SearchSource(string source, string title, string artist, string album, double duration, CancellationToken token)
        {
            var result = new List<LyricCandidate>();
            string query = Esc(string.Join(" ", new[] { title, artist, album }.Where(x => !string.IsNullOrWhiteSpace(x))));
            if (source == "lrclib")
            {
                using var json = await Get("https://lrclib.net/api/search?track_name=" + Esc(title) + (artist.Length > 0 ? "&artist_name=" + Esc(artist) : "") + (album.Length > 0 ? "&album_name=" + Esc(album) : ""), token);
                foreach (var e in json.RootElement.EnumerateArray().Take(12))
                {
                    var doc = FromText(Str(e, "syncedLyrics"), source);
                    if (!doc.Ok) doc = FromText(Str(e, "plainLyrics"), source);
                    doc.Instrumental = e.TryGetProperty("instrumental", out var flag) && flag.ValueKind == JsonValueKind.True;
                    result.Add(new LyricCandidate { Source = source, Title = Str(e, "trackName"), Artist = Str(e, "artistName"), Album = Str(e, "albumName"), Duration = Num(e, "duration"), Document = doc });
                }
            }
            else if (source == "netease")
            {
                using var json = await Get("https://music.163.com/api/search/get?s=" + query + "&type=1&limit=10", token);
                if (json.RootElement.TryGetProperty("code", out var code) && code.GetInt32() != 200)
                    throw new InvalidOperationException("网易云搜索接口返回错误 " + code.GetInt32());
                if (json.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("songs", out var songs))
                    foreach (var e in songs.EnumerateArray().Take(10))
                        result.Add(new LyricCandidate { Source = source, RemoteId = Num(e, "id").ToString("0", CultureInfo.InvariantCulture), Title = Str(e, "name"), Artist = Artists(e, "artists"), Album = e.TryGetProperty("album", out var al) ? Str(al, "name") : "", Duration = Num(e, "duration") / 1000 });
            }
            else if (source == "qq")
            {
                using var json = await Get("https://c.y.qq.com/soso/fcgi-bin/client_search_cp?format=json&p=1&n=10&w=" + query, token);
                foreach (var e in json.RootElement.GetProperty("data").GetProperty("song").GetProperty("list").EnumerateArray().Take(10))
                    result.Add(new LyricCandidate { Source = source, RemoteId = Str(e, "songmid"), QqSongId = (long)Num(e, "songid"),
                        Title = Str(e, "songname"), Artist = Artists(e, "singer"), Album = Str(e, "albumname"), Duration = Num(e, "interval") });
            }
            else
            {
                using var json = await Get("https://lyrics.kugou.com/search?ver=1&man=yes&client=pc&keyword=" + query + (duration > 0 ? "&duration=" + Math.Round(duration * 1000).ToString(CultureInfo.InvariantCulture) : ""), token);
                foreach (var e in json.RootElement.GetProperty("candidates").EnumerateArray().Take(8))
                    result.Add(new LyricCandidate { Source = source, RemoteId = Str(e, "id"), AccessKey = Str(e, "accesskey"), Title = Str(e, "song"), Artist = Str(e, "singer"), Duration = Num(e, "duration") / 1000 });
            }
            return result;
        }

        internal static LyricDoc ParseQqLyrics(JsonElement root, long songId)
        {
            var request = root.GetProperty("req_0");
            var data = request.GetProperty("data");
            if (root.GetProperty("code").GetInt32() != 0 || request.GetProperty("code").GetInt32() != 0
                || data.GetProperty("crypt").GetInt32() != 0 || data.GetProperty("songID").GetInt64() != songId)
                throw new InvalidDataException("QQ 音乐未返回对应歌曲的明文歌词");

            static string Decode(string text) => Encoding.UTF8.GetString(Convert.FromBase64String(text));
            var original = Decode(Str(data, "lyric"));
            string translation = "";
            try { translation = Decode(Str(data, "trans")); }
            catch (FormatException) { /* 译文损坏时保留原文。 */ }
            return FromText(original, "qq", translation);
        }

        private static async Task<LyricDoc> FetchQqAsync(LyricCandidate c, CancellationToken token)
        {
            // 搜索同时提供 songid 和 songmid。优先取包含译文的版本，保留旧接口作回退。
            if (c.QqSongId > 0)
            {
                var request = new {
                    comm = new { ct = 24, cv = 4747474 },
                    req_0 = new { module = "music.musichallSong.PlayLyricInfo", method = "GetPlayLyricInfo",
                        param = new { songID = c.QqSongId, crypt = 0, trans = 1, qrc = 0 } }
                };
                try
                {
                    using var json = await Get("https://u.y.qq.com/cgi-bin/musicu.fcg?format=json&data=" + Esc(JsonSerializer.Serialize(request)), token);
                    var doc = ParseQqLyrics(json.RootElement, c.QqSongId);
                    if (doc.Ok) return doc;
                }
                catch (Exception ex) when (!token.IsCancellationRequested && c.RemoteId.Length > 0 &&
                    ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException
                        or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    // 部分曲目仅在旧接口提供歌词。
                }
            }
            token.ThrowIfCancellationRequested();
            if (c.RemoteId.Length == 0) throw new InvalidDataException("QQ 音乐缺少歌曲标识");
            using var legacy = await Get("https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?format=json&nobase64=1&songmid=" + Esc(c.RemoteId), token);
            return FromText(Str(legacy.RootElement, "lyric"), c.Source, Str(legacy.RootElement, "trans"));
        }

        public static async Task<LyricDoc> FetchAsync(LyricCandidate c, CancellationToken token)
        {
            var doc = c.Document;
            if (doc == null && c.Source == "netease")
            {
                using var json = await Get("https://music.163.com/api/song/lyric?id=" + Esc(c.RemoteId) + "&lv=-1&tv=-1&rv=-1", token);
                var e = json.RootElement;
                doc = FromText(e.TryGetProperty("lrc", out var l) ? Str(l, "lyric") : "", c.Source, e.TryGetProperty("tlyric", out var t) ? Str(t, "lyric") : "");
                doc.Instrumental = e.TryGetProperty("nolyric", out var no) && no.ValueKind == JsonValueKind.True;
            }
            if (doc == null && c.Source == "qq") doc = await FetchQqAsync(c, token);
            if (doc == null && c.Source == "kugou")
            {
                using var json = await Get("https://lyrics.kugou.com/download?ver=1&client=pc&fmt=lrc&charset=utf8&id=" + Esc(c.RemoteId) + "&accesskey=" + Esc(c.AccessKey), token);
                doc = FromText(Encoding.UTF8.GetString(Convert.FromBase64String(Str(json.RootElement, "content"))), c.Source);
            }
            doc ??= new LyricDoc();
            doc.Score = c.Score; doc.Duration = c.Duration; doc.Note = c.Title + " — " + c.Artist;
            c.Document = doc;
            return doc;
        }
    }
}
