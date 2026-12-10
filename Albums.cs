using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LyricBridge
{
    internal sealed record AlbumTrack(int number, string title, string artist, double duration);
    internal sealed record AlbumInfo(string title, string artist, string source, AlbumTrack[] tracks);

    // Album catalog requests are independent of lyric matching. Publish only
    // after album, artist and a track in the release match the playing session.
    internal static class Albums
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 2_000_000 };
        private static readonly Dictionary<string, AlbumInfo> Cache = new();
        private static string Requested = "";
        private static CancellationTokenSource Pending;
        private static double RetryAt;
        private static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "")[..Math.Min(300, (v.GetString() ?? "").Length)] : "";
        private static double Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : 0;
        private static string Artists(JsonElement e, string field) => e.TryGetProperty(field, out var a) && a.ValueKind == JsonValueKind.Array ? string.Join(" / ", a.EnumerateArray().Select(x => Text(x, "name"))) : "";
        private static bool ArtistMatches(string a, string b)
        {
            a = LyricLoader.Norm(a); b = LyricLoader.Norm(b);
            return a.Length > 0 && b.Length > 0 && (a == b || a.Contains(b) || b.Contains(a));
        }
        // A track credit is optional: compilations often leave it empty, and the
        // album artist of a compilation is "Various Artists", never the performer.
        private static bool TrackMatches(AlbumTrack track, string title, string artist) =>
            LyricLoader.Norm(track.title) == LyricLoader.Norm(title)
            && (LyricLoader.Norm(track.artist).Length == 0 || ArtistMatches(track.artist, artist));
        internal static bool Matches(AlbumInfo data, string title, string artist, string album) => data != null
            && LyricLoader.Norm(data.title) == LyricLoader.Norm(album)
            && data.tracks.Any(t => TrackMatches(t, title, artist));

        public static void Tick(PlayState state)
        {
            string key, title, artist, album;
            lock (state.Gate) { key = state.Key; title = state.Title; artist = state.Artist; album = state.Album; }
            if (key != Requested) { Pending?.Cancel(); Pending?.Dispose(); Pending = null; Requested = key; RetryAt = 0; }
            if (!LyricLoader.OnlineEnabled || title.Length == 0 || artist.Length == 0 || album.Length == 0 || PlayState.Now < RetryAt) return;
            RetryAt = PlayState.Now + 20;
            Pending = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            _ = Load(state, key, title, artist, album, Pending.Token);
        }
        private static async Task Load(PlayState state, string key, string title, string artist, string album, CancellationToken token)
        {
            try
            {
                var data = await Find(title, artist, album, token);
                lock (state.Gate) if (!token.IsCancellationRequested && state.Key == key && LyricLoader.OnlineEnabled) state.AlbumInfo = data;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is JsonException || ex is InvalidOperationException)
            { /* Unavailable catalog data must not interrupt playback or lyrics. */ }
        }
        private static async Task<JsonDocument> Get(string url, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("TidalRoom/2.0");
            using var response = await Http.SendAsync(request, token); response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(token);
            var document = JsonDocument.Parse(text);
            // 网易云以 HTTP 200 返回 {"code":405,"msg":"操作频繁"} / {"code":-462,...}，
            // 必须当成失败重试，否则会被缓存成“没有专辑目录”。
            if (document.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number
                && code.TryGetInt32(out var value) && value != 200)
            { document.Dispose(); throw new InvalidOperationException("provider code " + value); }
            return document;
        }
        public static async Task<AlbumInfo> Find(string title, string artist, string album, CancellationToken token)
        {
            string cacheKey = LyricLoader.Norm(artist) + "|" + LyricLoader.Norm(album);
            lock (Cache) if (Cache.TryGetValue(cacheKey, out var saved) && Matches(saved, title, artist, album)) return saved;
            foreach (string source in new[] { "netease", "itunes" })
            {
                try
                {
                    var data = source == "netease" ? await Netease(title, artist, album, token) : await ITunes(title, artist, album, token);
                    if (!Matches(data, title, artist, album)) continue;
                    lock (Cache) { if (Cache.Count >= 128) Cache.Clear(); Cache[cacheKey] = data; }
                    return data;
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is JsonException || ex is InvalidOperationException)
                { token.ThrowIfCancellationRequested(); }
            }
            return null;
        }
        private static async Task<AlbumInfo> Netease(string title, string artist, string album, CancellationToken token)
        {
            // 带 /web 的搜索接口会被随机限流（405），不带 /web 的同一接口仍然可用。
            using var search = await Get("https://music.163.com/api/search/get?s=" + Uri.EscapeDataString(album + " " + artist) + "&type=10&limit=8", token);
            if (!search.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("albums", out var albums) || albums.ValueKind != JsonValueKind.Array) return null;
            foreach (var candidate in albums.EnumerateArray().Take(8))
            {
                string name = Text(candidate, "name"), singer = Artists(candidate, "artists");
                if (singer.Length == 0 && candidate.TryGetProperty("artist", out var ar)) singer = Text(ar, "name");
                // 只核对专辑名：合辑（Various Artists / 群星）的专辑歌手永远不等于曲目歌手，
                // 真正判断是不是这张专辑交给 Matches()——专辑里必须真的有这首歌。
                if (LyricLoader.Norm(name) != LyricLoader.Norm(album)) continue;
                double id = Num(candidate, "id"); if (id <= 0) continue;
                // /api/album 会随机返回 -462 验证码；/api/v1/album 同样的数据没有验证。
                using var detail = await Get("https://music.163.com/api/v1/album/" + id.ToString("0", System.Globalization.CultureInfo.InvariantCulture), token);
                JsonElement songs;
                if (!detail.RootElement.TryGetProperty("songs", out songs) && !(detail.RootElement.TryGetProperty("album", out var al) && al.TryGetProperty("songs", out songs))) continue;
                if (songs.ValueKind != JsonValueKind.Array) continue;
                var tracks = songs.EnumerateArray().Take(100).Select((s, i) => new AlbumTrack(i + 1, Text(s, "name"), Artists(s, "artists") is var a && a.Length > 0 ? a : Artists(s, "ar"), Math.Max(Num(s, "duration"), Num(s, "dt")) / 1000)).ToArray();
                var data = new AlbumInfo(name, singer, "网易云音乐", tracks);
                if (Matches(data, title, artist, album)) return data;
            }
            // 合辑（群星 / Various Artists）常常在专辑名搜索里排不进前 8：查询词里带着
            // 曲目歌手，而专辑署名是"群星"。改成先用这首歌反查它所属的专辑。
            return await NeteaseBySong(title, artist, album, token);
        }
        private static async Task<AlbumInfo> NeteaseBySong(string title, string artist, string album, CancellationToken token)
        {
            using var search = await Get("https://music.163.com/api/search/get?s="
                + Uri.EscapeDataString(title + " " + artist) + "&type=1&limit=10", token);
            if (!search.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array) return null;
            foreach (var song in songs.EnumerateArray().Take(10))
            {
                if (LyricLoader.Norm(Text(song, "name")) != LyricLoader.Norm(title)) continue;
                string credit = Artists(song, "artists") is var a && a.Length > 0 ? a : Artists(song, "ar");
                if (!ArtistMatches(credit, artist)) continue;
                if (!song.TryGetProperty("album", out var release)) continue;
                string name = Text(release, "name");
                double id = Num(release, "id");
                if (id <= 0 || !MatchesRelease(name, album)) continue;
                using var detail = await Get("https://music.163.com/api/v1/album/" + id.ToString("0", System.Globalization.CultureInfo.InvariantCulture), token);
                JsonElement list;
                if (!detail.RootElement.TryGetProperty("songs", out list) && !(detail.RootElement.TryGetProperty("album", out var al) && al.TryGetProperty("songs", out list))) continue;
                if (list.ValueKind != JsonValueKind.Array) continue;
                var tracks = list.EnumerateArray().Take(100).Select((s, i) => new AlbumTrack(i + 1, Text(s, "name"), Artists(s, "artists") is var t && t.Length > 0 ? t : Artists(s, "ar"), Math.Max(Num(s, "duration"), Num(s, "dt")) / 1000)).ToArray();
                string credited = credit;
                if (detail.RootElement.TryGetProperty("album", out var meta))
                {
                    string who = Artists(meta, "artists");
                    if (who.Length == 0) who = Text(meta, "artist");
                    if (who.Length > 0) credited = who;
                }
                var data = new AlbumInfo(name.Length > 0 ? name : album, credited, "网易云音乐", tracks);
                if (Matches(data, title, artist, album)) return data;
            }
            return null;
        }
        private static bool MatchesRelease(string name, string album) => LyricLoader.Norm(name) == LyricLoader.Norm(album);
        private static async Task<AlbumInfo> ITunes(string title, string artist, string album, CancellationToken token)
        {
            using var search = await Get("https://itunes.apple.com/search?entity=album&limit=8&term=" + Uri.EscapeDataString(album + " " + artist), token);
            if (!search.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return null;
            foreach (var candidate in results.EnumerateArray().Take(8))
            {
                string name = Text(candidate, "collectionName"), singer = Text(candidate, "artistName");
                if (LyricLoader.Norm(name) != LyricLoader.Norm(album)) continue;
                double id = Num(candidate, "collectionId"); if (id <= 0) continue;
                using var detail = await Get("https://itunes.apple.com/lookup?entity=song&id=" + id.ToString("0", System.Globalization.CultureInfo.InvariantCulture), token);
                if (!detail.RootElement.TryGetProperty("results", out var songs) || songs.ValueKind != JsonValueKind.Array) continue;
                var tracks = songs.EnumerateArray().Where(s => Text(s, "wrapperType") == "track").Take(100)
                    .Select(s => new AlbumTrack((int)Num(s, "trackNumber"), Text(s, "trackName"), Text(s, "artistName"), Num(s, "trackTimeMillis") / 1000)).ToArray();
                var data = new AlbumInfo(name, singer, "Apple Music", tracks);
                if (Matches(data, title, artist, album)) return data;
            }
            return null;
        }
    }
}
