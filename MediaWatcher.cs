using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace LyricBridge
{
    internal static class Watcher
    {
        internal static volatile string PreferredPlayer = "";
        internal static object[] Sessions = Array.Empty<object>();
        internal static string[] PlayerIds = Array.Empty<string>();

        internal static string PlayerName(string id)
        {
            if (id.Contains("spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
            if (id.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)) return "Apple Music";
            if (id.Contains("foobar2000", StringComparison.OrdinalIgnoreCase)) return "foobar2000";
            if (id.Contains("cerumusic", StringComparison.OrdinalIgnoreCase) || id.Contains("ceru-music", StringComparison.OrdinalIgnoreCase)) return "Ceru Music（澜音）";
            return id;
        }

        internal static void NormalizeMetadata(string player, ref string title, ref string artist, ref string album)
        {
            // Apple Music for Windows puts "artist — album" in Artist and leaves AlbumTitle empty.
            if (PlayerName(player) == "Apple Music" && album.Length == 0)
            {
                const string separator = " — ";
                int split = artist.IndexOf(separator, StringComparison.Ordinal);
                if (split > 0 && split < artist.Length - separator.Length
                    && split == artist.LastIndexOf(separator, StringComparison.Ordinal))
                {
                    album = artist[(split + separator.Length)..].Trim();
                    artist = artist[..split].Trim();
                }
            }
            // Local players sometimes publish an artist-title filename without artist metadata.
            if (artist.Length == 0 && title.Contains(" - "))
            { int split = title.IndexOf(" - ", StringComparison.Ordinal); artist = title[..split].Trim(); title = title[(split + 3)..].Trim(); }
        }

        public static async Task RunAsync(PlayState state)
        {
            GlobalSystemMediaTransportControlsSessionManager manager = null;
            while (manager == null)
            {
                try { manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
                catch (Exception ex) { Console.WriteLine("[媒体初始化] " + ex.Message); await Task.Delay(2000); }
            }
            string previousKey = "";
            long lastTimestamp = 0;
            double lastPosition = -1, lastReport = -1;
            bool lastPlaying = false;
            int refreshRequested = 1, metadataRevision = 0, sessionsChanged = 0;
            double nextRefresh = 0, nextMetadataRead = 0;
            string lastPreferred = null, metadataPlayer = "";
            int cachedMetadataRevision = -1;
            GlobalSystemMediaTransportControlsSessionMediaProperties cachedProperties = null;
            var observed = new Dictionary<string, GlobalSystemMediaTransportControlsSession>();
            void MetadataChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
            { Interlocked.Increment(ref metadataRevision); Interlocked.Exchange(ref refreshRequested, 1); }
            void PlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
            { Interlocked.Exchange(ref refreshRequested, 1); }
            void TimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
            { Interlocked.Exchange(ref refreshRequested, 1); }
            manager.SessionsChanged += (sender, args) =>
            { Interlocked.Exchange(ref sessionsChanged, 1); Interlocked.Exchange(ref refreshRequested, 1); };
            manager.CurrentSessionChanged += (sender, args) => Interlocked.Exchange(ref refreshRequested, 1);
            while (true)
            {
                try
                {
                    // Keep local lyric timing running, without repeatedly querying other apps.
                    if (PlayState.Now >= nextRefresh || PreferredPlayer != lastPreferred
                        || Volatile.Read(ref refreshRequested) != 0)
                    {
                        Interlocked.Exchange(ref refreshRequested, 0);
                        nextRefresh = PlayState.Now + 5;
                        lastPreferred = PreferredPlayer;
                        var sessions = manager.GetSessions();
                        bool rebuildSubscriptions = Interlocked.Exchange(ref sessionsChanged, 0) != 0;
                        foreach (var id in observed.Keys.ToArray())
                            if (rebuildSubscriptions || !sessions.Any(s => s.SourceAppUserModelId == id))
                            {
                                var old = observed[id];
                                old.MediaPropertiesChanged -= MetadataChanged;
                                old.PlaybackInfoChanged -= PlaybackChanged;
                                old.TimelinePropertiesChanged -= TimelineChanged;
                                observed.Remove(id);
                            }
                        foreach (var session in sessions)
                            if (!observed.ContainsKey(session.SourceAppUserModelId))
                            {
                                session.MediaPropertiesChanged += MetadataChanged;
                                session.PlaybackInfoChanged += PlaybackChanged;
                                session.TimelinePropertiesChanged += TimelineChanged;
                                observed.Add(session.SourceAppUserModelId, session);
                            }
                        if (rebuildSubscriptions) { cachedProperties = null; Interlocked.Increment(ref metadataRevision); }
                        var current = manager.GetCurrentSession();
                        var playback = new Dictionary<string, GlobalSystemMediaTransportControlsSessionPlaybackInfo>();
                        GlobalSystemMediaTransportControlsSessionPlaybackInfo Playback(GlobalSystemMediaTransportControlsSession s)
                        {
                            string id = s.SourceAppUserModelId;
                            if (!playback.TryGetValue(id, out var info))
                            { info = s.GetPlaybackInfo(); playback[id] = info; }
                            return info;
                        }
                        bool Playing(GlobalSystemMediaTransportControlsSession s)
                        {
                            try { return Playback(s)?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
                            catch { return false; }
                        }
                        string preferred = PreferredPlayer;
                        var chosen = preferred.Length > 0
                            ? sessions.FirstOrDefault(s => s.SourceAppUserModelId == preferred)
                            : (current != null && Playing(current) ? current : sessions.FirstOrDefault(Playing) ?? current ?? sessions.FirstOrDefault());
                        string foobarTitle = sessions.Any(s => PlayerName(s.SourceAppUserModelId) == "foobar2000") ? null : FoobarBridge.ReadTitle();
                        if (foobarTitle != null) nextRefresh = PlayState.Now + 1;
                        bool foobarPlaying = foobarTitle != null && FoobarBridge.IsPlaying();
                        var available = sessions.GroupBy(s => s.SourceAppUserModelId).Select(g => new {
                            id = g.Key, name = PlayerName(g.Key), playing = g.Any(Playing), transport = "smtc"
                        }).ToList();
                        if (foobarTitle != null) available.Add(new { id = FoobarBridge.PlayerId, name = "foobar2000 · 窗口标题（无时间轴）", playing = foobarPlaying, transport = "window" });
                        PlayerIds = available.Select(s => s.id).ToArray();
                        Sessions = available.Cast<object>().ToArray();
                        bool foobar = FoobarBridge.Update(state, foobarTitle, foobarPlaying,
                            preferred == FoobarBridge.PlayerId, preferred.Length > 0 && preferred != FoobarBridge.PlayerId || chosen != null && Playing(chosen));
                        if (foobar) { BridgeMedia.Detach(); state.Mode = "estimated"; state.TimelineKnown = false; }
                        else if (chosen == null)
                        {
                            cachedProperties = null; metadataPlayer = "";
                            if (state.Key.Length > 0) state.Reset("", "", "", "", "");
                            state.SetPlaying(false); BridgeMedia.Detach();
                        }
                        else
                        {
                            int revision = Volatile.Read(ref metadataRevision);
                            if (cachedProperties == null || metadataPlayer != chosen.SourceAppUserModelId
                                || revision != cachedMetadataRevision || PlayState.Now >= nextMetadataRead)
                            {
                                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                                cachedProperties = await chosen.TryGetMediaPropertiesAsync().AsTask(timeout.Token);
                                metadataPlayer = chosen.SourceAppUserModelId;
                                cachedMetadataRevision = revision;
                                nextMetadataRead = PlayState.Now + 15;
                            }
                            var props = cachedProperties;
                            string title = props?.Title ?? "", artist = props?.Artist ?? "", album = props?.AlbumTitle ?? "", rawTitle = title;
                            NormalizeMetadata(chosen.SourceAppUserModelId, ref title, ref artist, ref album);
                            if (title.Length == 0)
                            {
                                if (state.Key.Length > 0) state.Reset("", "", "", "", "");
                                state.SetPlaying(false); BridgeMedia.Detach();
                            }
                            else
                            {
                                string key = chosen.SourceAppUserModelId + "|" + title + "|" + artist + "|" + album;
                                if (key != state.Key) state.Reset(key, chosen.SourceAppUserModelId, title, artist, album, rawTitle);
                                var pb = Playback(chosen);
                                bool playing = Playing(chosen);
                                state.SetPlaying(playing);
                                double rate = pb?.PlaybackRate ?? 1;
                                lock (state.Gate) state.Rate = double.IsFinite(rate) && rate > 0 && rate <= 4 ? rate : 1;
                                var timeline = chosen.GetTimelineProperties();
                                if (timeline != null)
                                {
                                    double duration = (timeline.EndTime - timeline.StartTime).TotalSeconds;
                                    double pos = Math.Max(0, (timeline.Position - timeline.StartTime).TotalSeconds);
                                    var stamp = timeline.LastUpdatedTime;
                                    bool known = stamp.Year > 2000 && (duration > 0 || pos > 0);
                                    state.TimelineKnown = known;
                                    state.SetDuration(duration);
                                    if (key != previousKey) { lastPosition = -1; lastTimestamp = 0; lastReport = -1; }
                                    if (known && (pos != lastPosition || stamp.UtcTicks != lastTimestamp || playing != lastPlaying))
                                    {
                                        double age = Math.Max(0, (DateTimeOffset.UtcNow - stamp).TotalSeconds);
                                        double lag = playing && age < 60 ? age * state.Rate : 0;
                                        if (lastReport >= 0) state.AddGap(PlayState.Now - lastReport);
                                        state.OnSample(Math.Min(duration > 0 ? duration : double.MaxValue, pos + lag), age * 1000, pos, lag);
                                        lastReport = PlayState.Now;
                                        lastPosition = pos; lastTimestamp = stamp.UtcTicks;
                                    }
                                    if (!known) state.Mode = "unavailable";
                                }
                                else { state.TimelineKnown = false; state.Mode = "unavailable"; }
                                previousKey = key; lastPlaying = playing;
                                BridgeMedia.Attach(chosen, state, props, pb);
                            }
                        }
                    }
                    Albums.Tick(state);
                    Artists.Tick(state);
                    // One loading path for SMTC and the foobar fallback; retry even after an outage.
                    lock (state.Gate)
                        if (!state.Lyr.Ok && !state.LyricBusy && state.Title.Length > 0
                            && PlayState.Now >= state.NextLyricTry && PlayState.Now - state.TrackStart > .6)
                        {
                            state.LyricAttempts++;
                            _ = LyricLoader.LoadAsync(state, state.Key, state.Title, state.Artist, state.Album, state.DurEstimated ? 0 : state.Dur);
                        }
                }
                catch (Exception ex) { Console.WriteLine("[媒体] " + ex); }
                state.Tick();
                await Task.Delay(350);
            }
        }
    }
}
