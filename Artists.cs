using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LyricBridge
{
    internal sealed record ArtistInfo(string artist, string name, string source, bool complete, AlbumTrack[] tracks);

    // Artist catalogues are separate from albums and never gate lyrics or playback.
    internal static class Artists
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 4_000_000 };
        private static readonly Dictionary<string, (ArtistInfo Info, double At)> Cache = new();
        private static string Requested = "";
        private static CancellationTokenSource Pending;
        private static double RetryAt;
        private static string Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "")[..Math.Min(300, (v.GetString() ?? "").Length)] : "";
        private static double Num(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : 0;
        internal static bool SameArtist(string a, string b) => LyricLoader.Norm(a).Length > 0 && (LyricLoader.Norm(a) == LyricLoader.Norm(b) || LyricLoader.ArtistAlias(a,b));
        internal static AlbumTrack[] Unique(IEnumerable<AlbumTrack> songs) => songs.Where(s => !string.IsNullOrWhiteSpace(s.title))
            .DistinctBy(s => LyricLoader.Norm(s.title)).Select((s, i) => s with { number = i + 1 }).ToArray();

        public static void Tick(PlayState state)
        {
            string artist;
            lock (state.Gate) artist = state.Artist;
            string key = LyricLoader.Norm(artist);
            if (!LyricLoader.OnlineEnabled || key.Length == 0)
            {
                Pending?.Cancel(); Pending?.Dispose(); Pending = null; Requested = ""; RetryAt = 0;
                lock (state.Gate) state.ArtistInfo = null;
                return;
            }
            if (key != Requested) { Pending?.Cancel(); Pending?.Dispose(); Pending = null; Requested = key; RetryAt = 0; }
            lock (Cache) if (Cache.TryGetValue(key, out var cached) && PlayState.Now - cached.At < 21600)
            {
                lock (state.Gate) if (SameArtist(state.Artist, artist)) state.ArtistInfo = cached.Info;
                return;
            }
            if (PlayState.Now < RetryAt) return;
            RetryAt = PlayState.Now + 20;
            Pending?.Dispose(); Pending = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            _ = Load(state, artist, key, Pending.Token);
        }
        private static async Task Load(PlayState state, string artist, string key, CancellationToken token)
        {
            try
            {
                var info = await Find(artist, token);
                if (info == null || token.IsCancellationRequested || !LyricLoader.OnlineEnabled) return;
                lock (Cache) { if (Cache.Count >= 64) Cache.Clear(); Cache[key] = (info, PlayState.Now); }
                lock (state.Gate) if (!token.IsCancellationRequested && SameArtist(state.Artist, artist)) state.ArtistInfo = info;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is JsonException || ex is InvalidOperationException) { }
        }
        private static async Task<JsonDocument> Get(string url, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("TidalRoom/2.0");
            using var response = await Http.SendAsync(request, token); response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(token);
            var document = JsonDocument.Parse(text);
            // HTTP 200 也可能是 {"code":405,"msg":"操作频繁"}，按失败重试而不是当成空目录。
            if (document.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number
                && code.TryGetInt32(out var value) && value != 200)
            { document.Dispose(); throw new InvalidOperationException("provider code " + value); }
            return document;
        }
        public static async Task<ArtistInfo> Find(string artist, CancellationToken token)
        {
            // Try the full credit first (e.g. AC/DC), then the first collaborator.
            var names = new[] { artist, LyricLoader.Credits(artist).FirstOrDefault() ?? artist }.Distinct();
            foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)))
                foreach (var source in new[] { "netease", "itunes" })
                {
                    try
                    {
                        var info = source == "netease" ? await Netease(artist, name, token) : await ITunes(artist, name, token);
                        if (info?.tracks.Length > 0) return info;
                    }
                    catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is JsonException || ex is InvalidOperationException) { token.ThrowIfCancellationRequested(); }
                }
            return null;
        }
        private static async Task<ArtistInfo> Netease(string credit, string name, CancellationToken token)
        {
            using var search = await Get("https://music.163.com/api/search/get?s=" + Uri.EscapeDataString(name) + "&type=100&limit=8", token);
            if (!search.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array) return null;
            foreach (var artist in artists.EnumerateArray().Where(a => SameArtist(Text(a, "name"), name)))
            {
                long id = (long)Num(artist, "id"); if (id <= 0) continue;
                var tracks = new List<AlbumTrack>(); var ids = new HashSet<long>(); bool more = true;
                // Bound provider work; a partial response is explicitly marked incomplete.
                for (int offset = 0; offset < 2000 && more; offset += 100)
                {
                    using var page = await Get($"https://music.163.com/api/v1/artist/songs?id={id}&order=hot&limit=100&offset={offset}", token);
                    if (!page.RootElement.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array) break;
                    int added = 0;
                    foreach (var song in songs.EnumerateArray())
                    {
                        long songId = (long)Num(song, "id");
                        if (songId <= 0 || !ids.Add(songId)) continue;
                        JsonElement performers;
                        if (!song.TryGetProperty("artists", out performers)) song.TryGetProperty("ar", out performers);
                        if (performers.ValueKind != JsonValueKind.Array || !performers.EnumerateArray().Any(a => (long)Num(a, "id") == id)) continue;
                        tracks.Add(new AlbumTrack(0, Text(song, "name"), Text(artist, "name"), Math.Max(Num(song, "duration"), Num(song, "dt")) / 1000)); added++;
                    }
                    more = page.RootElement.TryGetProperty("more", out var remaining) ? remaining.ValueKind == JsonValueKind.True : songs.GetArrayLength() == 100;
                    if (added == 0) break;
                }
                if (tracks.Count > 0) return new ArtistInfo(credit, Text(artist, "name"), "NETEASE MUSIC", !more, Unique(tracks));
            }
            return null;
        }
        private static async Task<ArtistInfo> ITunes(string credit, string name, CancellationToken token)
        {
            using var search = await Get("https://itunes.apple.com/search?entity=musicArtist&limit=8&term=" + Uri.EscapeDataString(name), token);
            if (!search.RootElement.TryGetProperty("results", out var artists) || artists.ValueKind != JsonValueKind.Array) return null;
            foreach (var artist in artists.EnumerateArray().Where(a => SameArtist(Text(a, "artistName"), name)))
            {
                long id = (long)Num(artist, "artistId"); if (id <= 0) continue;
                using var detail = await Get($"https://itunes.apple.com/lookup?id={id}&entity=song&limit=200", token);
                if (!detail.RootElement.TryGetProperty("results", out var songs) || songs.ValueKind != JsonValueKind.Array) continue;
                var tracks = songs.EnumerateArray().Where(s => Text(s, "kind") == "song" && (long)Num(s, "artistId") == id)
                    .Select(s => new AlbumTrack(0, Text(s, "trackName"), Text(s, "artistName"), Num(s, "trackTimeMillis") / 1000));
                var unique = Unique(tracks);
                if (unique.Length > 0) return new ArtistInfo(credit, Text(artist, "artistName"), "APPLE MUSIC", false, unique);
            }
            return null;
        }
    }
}
