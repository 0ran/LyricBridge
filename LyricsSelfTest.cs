using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LyricBridge
{
    internal static class LyricsSelfTest
    {
        public static void Run()
        {
            int checks = 0;
            void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL: " + name); checks++; }
            Check(Watcher.PlayerName("com.cerumusic.app") == "Ceru Music（澜音）"
                && Watcher.PlayerName("ceru-music.exe") == "Ceru Music（澜音）", "Ceru Music native and browser session names");
            string mediaTitle = "Mehr", mediaArtist = "Kira — Mehr", mediaAlbum = "";
            Watcher.NormalizeMetadata("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App", ref mediaTitle, ref mediaArtist, ref mediaAlbum);
            Check(mediaTitle == "Mehr" && mediaArtist == "Kira" && mediaAlbum == "Mehr", "Apple Music combined artist and album from real local playback");
            mediaArtist = "Singer — Band"; mediaAlbum = "Release";
            Watcher.NormalizeMetadata("AppleMusic.exe", ref mediaTitle, ref mediaArtist, ref mediaAlbum);
            Check(mediaArtist == "Singer — Band" && mediaAlbum == "Release", "explicit Apple album metadata is preserved");
            mediaAlbum = "";
            Watcher.NormalizeMetadata("Spotify.exe", ref mediaTitle, ref mediaArtist, ref mediaAlbum);
            Check(mediaArtist == "Singer — Band" && mediaAlbum == "", "Apple-specific format never splits other players' artists");
            mediaArtist = "A — B — C";
            Watcher.NormalizeMetadata("AppleMusic.exe", ref mediaTitle, ref mediaArtist, ref mediaAlbum);
            Check(mediaArtist == "A — B — C" && mediaAlbum == "", "ambiguous Apple metadata remains intact");
            var foobarTitle = FoobarBridge.CleanTitle("大欢 - [化风行万里] 化风行万里  [foobar2000] [paused]");
            FoobarBridge.SplitTitle(foobarTitle, out var foobarSong, out var foobarArtist);
            Check(foobarSong == "化风行万里" && foobarArtist == "大欢", "foobar fallback parses observed title without album or pause marker");
            Check(FoobarBridge.CleanTitle("foobar2000 v2.1") == null, "empty foobar title never becomes a song");
            var album = new AlbumInfo("Release", "Singer", "fixture", new[] { new AlbumTrack(1, "Song", "Singer", 180) });
            Check(Albums.Matches(album,"Song","Singer","Release"), "album matches current song, artist and release");
            Check(!Albums.Matches(album,"Different song","Singer","Release") && !Albums.Matches(album,"Song","Other","Release") && !Albums.Matches(album,"Song","Singer","Live"), "unrelated album catalog rejected");
            Check(Artists.SameArtist("陈 粒", "陈粒") && !Artists.SameArtist("陈粒", "陈粒翻唱") && !Artists.SameArtist("", ""), "artist identity rejects partial-name matches");
            var catalogue = Artists.Unique(new[] { new AlbumTrack(8, "Song", "Singer", 180), new AlbumTrack(9, " song ", "Singer", 181), new AlbumTrack(1, "Song (Live)", "Singer", 190), new AlbumTrack(2, "", "Singer", 0) });
            Check(catalogue.Length == 2 && catalogue[1].number == 2 && catalogue[1].title == "Song (Live)", "artist catalogue deduplicates recordings while retaining named live editions");
            var lines = Lrc.Parse("[offset: 500]\n[00:01.000]Original\n[00:01.000]译文\n[00:05.50]\n[00:60.01]invalid\n[00:10.20][00:20:200]<00:10.20>Repeat", out var offset);
            Check(offset == .5 && lines.Count == 4, "LRC offset, repeat, invalid seconds and empty gaps");
            Check(lines[0].T == .5 && lines[0].Text == "Original\n译文", "merge bilingual timestamps");
            Check(lines[1].Text == "" && lines[2].Text == "Repeat", "empty instrumental gap and enhanced LRC tags");
            Check(LyricLoader.Score("Wrong", "Artist", "Song", "Artist", 200, 200) == 0, "duration cannot match a different title");
            Check(LyricLoader.Score("Song", "Wrong artist", "Song", "Singer", 200, 200) == 0, "wrong artist rejected");
            Check(LyricLoader.Score("Song (Live)", "Artist", "Song", "Artist", 200, 200) == 0, "live version rejected");
            Check(LyricLoader.LiveAlbum("超时代演唱会") && !LyricLoader.LiveAlbum("Studio album"), "album identifies live versions");
            Check(LyricLoader.Score("Song", "Artist", "Song", "Artist", 204, 200) > .84, "small duration discrepancy accepted");
            Check(LyricLoader.Score("Song", "Artist", "Song", "Artist", 230, 200) == 0, "large duration discrepancy rejected");
            const string reportedTitle = "Gimme More (Album Version) (PO Clean Edit)";
            const string providerTitle = "Gimme More (PO Clean Edit|Album Version)";
            Check(LyricLoader.Score(providerTitle, "Britney Spears", reportedTitle, "Britney Spears", 248, 248) >= .99,
                "same edition with reordered/merged labels must auto-match");
            Check(LyricLoader.Score(reportedTitle, "Britney Spears", providerTitle, "Britney Spears", 248, 248) >= .99,
                "edition comparison is symmetric");
            Check(LyricLoader.Score("Gimme More（PO Clean Edit｜Album Version）", "Britney Spears", reportedTitle, "Britney Spears", 248, 248) >= .99,
                "fullwidth label punctuation is equivalent");
            Check(LyricLoader.Score("Gimme More [Album Version] [PO Clean Edit]", "Britney Spears", providerTitle, "Britney Spears", 248, 248) >= .99,
                "square and round edition brackets are equivalent");
            Check(LyricLoader.Score(providerTitle, "Other singer", reportedTitle, "Britney Spears", 248, 248) == 0,
                "edition normalization never bypasses artist identity");
            Check(LyricLoader.Score(providerTitle, "Britney Spears", reportedTitle, "Britney Spears", 290, 248) == 0,
                "edition normalization never bypasses duration");
            Check(LyricLoader.Score("Gimme More", "Britney Spears", reportedTitle, "Britney Spears", 248, 248) == 0,
                "clean edit must not silently use the unlabelled recording");
            const string longTitle = "This is a very long song title with many words";
            Check(LyricLoader.Score(longTitle + " (Clean)", "Singer", longTitle, "Singer", 200, 200) == 0,
                "small clean suffix remains a distinct version even for long titles");
            Check(LyricLoader.Score(longTitle + " (Remix)", "Singer", longTitle + " (Live)", "Singer", 200, 200) == 0,
                "live and remix labels remain distinct");
            Check(LyricLoader.Score("Song (Part 1)", "Singer", "Song (Part 2)", "Singer", 200, 200) == 0,
                "meaningful parenthetical title text is preserved");
            var plain = LyricLoader.FromText("first line\nsecond line", "local");
            Check(plain.Ok && !plain.Synced && plain.Lines.Count == 0, "plain lyrics never get fabricated timestamps");
            var translated = LyricLoader.FromText("[00:01]Hello", "local", "[00:01]你好");
            Check(translated.Lines[0].Text == "Hello\n你好", "provider translation merged");
            var state = new PlayState(); state.Reset("A", "test", "A", "test", "album");
            long old = state.LyricRevision;
            var cancel = state.LyricCancel = new CancellationTokenSource();
            state.Reset("B", "test", "B", "test", "album");
            state.Reset("A", "test", "A", "test", "album");
            Check(cancel.IsCancellationRequested && state.LyricRevision > old, "A-B-A invalidates old request even when track key repeats");
            cancel.Dispose(); state.Reset("C", "test", "C", "test", "album");
            Check(state.LyricCancel == null, "finished old cancellation source cannot break the next track");
            state.SetPlaying(false); state.OnSample(10, 0, 10, 0); var frozen = state.Position(); Thread.Sleep(30);
            Check(Math.Abs(state.Position() - frozen) < .001, "pause freezes timeline");
            state.OnSample(50, 0, 50, 0); Check(state.Position() == 50, "seek while paused");
            string title = "self-test-" + Guid.NewGuid().ToString("N");
            try
            {
                plain.Manual = true; LyricLoader.Save(title, "test", "", plain);
                var cached = LyricLoader.ResolveForTest(title, "test", 0).GetAwaiter().GetResult();
                Check(cached.Plain == plain.Plain && cached.Manual, "persistent cache round trip");
            }
            finally { LyricLoader.ClearCache(title, "test", ""); }
            var report = JsonSerializer.Serialize(new { passed = checks });
            Console.WriteLine(report);
            if (Program.Argument("--report").Length > 0) File.WriteAllText(Program.Argument("--report"), report);
        }

        public static async Task Probe(string title, string artist, double duration)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            var (candidates, trace) = await LyricLoader.SearchAsync(title, artist, duration, cancel.Token);
            var results = await Task.WhenAll(new[] { "lrclib", "netease", "qq", "kugou" }.Select(async source =>
            {
                var c = candidates.FirstOrDefault(x => x.Source == source);
                try
                {
                    var doc = c == null ? null : await LyricLoader.FetchAsync(c, cancel.Token);
                    return new { source, candidates = candidates.Count(x => x.Source == source), title = c?.Title, artist = c?.Artist, duration = c?.Duration,
                        score = c?.Score, synced = doc?.Synced, lines = doc?.Lines.Count, plain = doc?.Plain.Length, error = "" };
                }
                catch (Exception ex) { return new { source, candidates = 0, title = (string)null, artist = (string)null, duration = (double?)null, score = (double?)null, synced = (bool?)null, lines = (int?)null, plain = (int?)null, error = ex.Message }; }
            }));
            var report = JsonSerializer.Serialize(new { title, artist, duration, trace, results }, new JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine(report);
            if (Program.Argument("--report").Length > 0) File.WriteAllText(Program.Argument("--report"), report);
        }
    }
}
