// Additions to the user's original LyricBridge: thumbnail delivery and optional
// SMTC transport controls. Wallpaper Engine remains the primary metadata source.
using System;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace LyricBridge
{
    internal static class BridgeMedia
    {
        private static GlobalSystemMediaTransportControlsSession _session;
        private static string _key = "";
        public static string Cover = "";
        public static bool CanPlay;
        public static bool CanSeek;
        public static bool CanPrevious;
        public static bool CanNext;
        private static PlayState _state;
        private static Task _coverRead = Task.CompletedTask;
        private static double _nextCoverRead;
        private static long _coverGeneration;

        public static void Attach(GlobalSystemMediaTransportControlsSession session, PlayState state,
            GlobalSystemMediaTransportControlsSessionMediaProperties properties,
            GlobalSystemMediaTransportControlsSessionPlaybackInfo playback)
        {
            _session = session; _state = state;
            try
            {
                var controls = playback?.Controls;
                CanPlay = controls != null && (controls.IsPlayEnabled || controls.IsPauseEnabled);
                CanSeek = controls != null && controls.IsPlaybackPositionEnabled;
                CanPrevious = controls != null && controls.IsPreviousEnabled;
                CanNext = controls != null && controls.IsNextEnabled;
            }
            catch { CanPlay = CanSeek = CanPrevious = CanNext = false; }
            if (_key != state.Key)
            {
                _key = state.Key; Cover = ""; _nextCoverRead = 0;
                System.Threading.Interlocked.Increment(ref _coverGeneration);
            }
            // Some players publish artwork after the title, even when paused.
            if (Cover.Length == 0 && _coverRead.IsCompleted && PlayState.Now >= _nextCoverRead)
            {
                _nextCoverRead = PlayState.Now + 2;
                _coverRead = ReadCoverAsync(properties, _key, _coverGeneration);
            }
        }

        public static void Detach()
        {
            _session = null; _key = ""; Cover = ""; CanPlay = CanSeek = CanPrevious = CanNext = false;
            _nextCoverRead = 0;
            System.Threading.Interlocked.Increment(ref _coverGeneration);
        }

        private static async Task ReadCoverAsync(GlobalSystemMediaTransportControlsSessionMediaProperties props, string key, long generation)
        {
            try
            {
                if (props?.Thumbnail == null) return;
                using var stream = await props.Thumbnail.OpenReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                if (stream.Size == 0 || stream.Size > 4_000_000) return;
                using var reader = new DataReader(stream.GetInputStreamAt(0));
                await reader.LoadAsync((uint)stream.Size).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                var bytes = new byte[(int)stream.Size]; reader.ReadBytes(bytes);
                var type = stream.ContentType;
                if (type != "image/png" && type != "image/jpeg" && type != "image/webp") type = "image/png";
                if (_key == key && System.Threading.Interlocked.Read(ref _coverGeneration) == generation)
                    Cover = "data:" + type + ";base64," + Convert.ToBase64String(bytes);
            }
            catch { /* A missing thumbnail never blocks lyrics or metadata. */ }
        }

        private static string Norm(string value) => Regex.Replace(value ?? "", @"[\s\p{P}\p{S}]", "").ToLowerInvariant();
        public static async Task<bool> CommandAsync(JsonElement data)
        {
            try
            {
                var session = _session; var state = _state;
                if (session == null || state == null || !data.TryGetProperty("title", out var title)) return false;
                if (data.TryGetProperty("key", out var key) && key.GetString() != state.Key) return false;
                if (data.TryGetProperty("revision", out var revision) && (!revision.TryGetInt64(out var rev) || rev != state.LyricRevision)) return false;
                var artist = data.TryGetProperty("artist", out var a) ? a.GetString() : "";
                // A click must not control a different player if a track changed meanwhile.
                if (Norm(title.GetString()) != Norm(state.Title) || (Norm(artist).Length > 0 && Norm(state.Artist).Length > 0 && Norm(artist) != Norm(state.Artist))) return false;
                var cmd = data.GetProperty("cmd").GetString();
                if (cmd == "toggle" && CanPlay) return await session.TryTogglePlayPauseAsync();
                if (cmd == "previous" && CanPrevious) return await session.TrySkipPreviousAsync();
                if (cmd == "next" && CanNext) return await session.TrySkipNextAsync();
                if (cmd == "seek" && CanSeek && data.TryGetProperty("seconds", out var seconds) && seconds.TryGetDouble(out var pos)
                    && double.IsFinite(pos) && pos >= 0 && pos <= Math.Max(0, state.Dur))
                    return await session.TryChangePlaybackPositionAsync((long)(pos * TimeSpan.TicksPerSecond));
            }
            catch { }
            return false;
        }
    }
}
