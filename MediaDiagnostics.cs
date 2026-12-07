using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using Windows.Media.Control;

namespace LyricBridge
{
    // Read-only evidence collection. Audio sessions identify output processes, not music providers.
    internal static class MediaDiagnostics
    {
        internal static async Task<object> CaptureAsync(PlayState state, string requestId, CancellationToken token)
        {
            var startedAt = DateTimeOffset.Now;
            var frame = JsonSerializer.Deserialize<JsonElement>(state.ToJson());
            string startKey = frame.GetProperty("key").GetString();
            var bridge = new { key = startKey, player = frame.GetProperty("player"), playerName = frame.GetProperty("playerName"),
                preferredPlayer = frame.GetProperty("preferredPlayer"), title = frame.GetProperty("title"),
                artist = frame.GetProperty("artist"), album = frame.GetProperty("album"),
                playing = frame.GetProperty("playing"), timelineKnown = frame.GetProperty("timelineKnown"),
                position = frame.GetProperty("pos"), duration = frame.GetProperty("dur"),
                lyricSource = frame.GetProperty("lyr").GetProperty("source"),
                lyricNote = frame.GetProperty("lyr").GetProperty("note"),
                lyricTrace = frame.GetProperty("lyr").GetProperty("trace") };
            var sessions = new List<object>();
            var audio = new List<object>();
            var errors = new List<string>();
            string systemCurrentPlayer = "";
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(budget.Token);
                systemCurrentPlayer = manager.GetCurrentSession()?.SourceAppUserModelId ?? "";
                foreach (var session in manager.GetSessions())
                {
                    string id = session.SourceAppUserModelId;
                    object metadata = null, playback = null, timeline = null;
                    var failures = new List<string>();
                    try
                    {
                        using var read = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                        read.CancelAfter(TimeSpan.FromSeconds(2));
                        var p = await session.TryGetMediaPropertiesAsync().AsTask(read.Token);
                        metadata = new { p.Title, p.Artist, p.AlbumTitle, p.AlbumArtist, p.Subtitle,
                            p.TrackNumber, p.AlbumTrackCount, playbackType = p.PlaybackType?.ToString() };
                    }
                    catch (Exception ex) { failures.Add("metadata: " + ex.Message); }
                    try
                    {
                        var p = session.GetPlaybackInfo();
                        playback = new { status = p.PlaybackStatus.ToString(), rate = p.PlaybackRate };
                    }
                    catch (Exception ex) { failures.Add("playback: " + ex.Message); }
                    try
                    {
                        var t = session.GetTimelineProperties();
                        timeline = new { start = t.StartTime.TotalSeconds, end = t.EndTime.TotalSeconds,
                            position = t.Position.TotalSeconds, updatedAt = t.LastUpdatedTime };
                    }
                    catch (Exception ex) { failures.Add("timeline: " + ex.Message); }
                    sessions.Add(new { id, name = Watcher.PlayerName(id), transport = "smtc",
                        systemCurrent = id == systemCurrentPlayer, metadata, playback, timeline, errors = failures });
                    if (budget.IsCancellationRequested) break;
                }
            }
            catch (Exception ex) { errors.Add("Windows media sessions: " + ex.Message); }
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                foreach (var device in devices)
                {
                    using (device)
                    {
                        try
                        {
                            var outputs = device.AudioSessionManager.Sessions;
                            for (int i = 0; i < outputs.Count; i++)
                            {
                                using var output = outputs[i];
                                try
                                {
                                    uint pid = output.GetProcessID;
                                    string process = "", windowTitle = "", processError = "";
                                    try
                                    {
                                        using var p = Process.GetProcessById((int)pid);
                                        process = p.ProcessName; windowTitle = p.MainWindowTitle;
                                    }
                                    catch (Exception ex) { processError = ex.Message; }
                                    string name = pid == 0 ? "系统声音" : Watcher.PlayerName(process);
                                    if (name == process) name = process.Equals("steam", StringComparison.OrdinalIgnoreCase) ? "Steam（游戏平台）"
                                        : process.Equals("LEDKeeper2", StringComparison.OrdinalIgnoreCase) ? "微星灯效服务" : "其他应用（名称未识别）";
                                    audio.Add(new { device = device.FriendlyName, pid, process, name, windowTitle,
                                        state = output.State.ToString(), peak = output.AudioMeterInformation.MasterPeakValue,
                                        processError });
                                }
                                catch (Exception ex) { errors.Add("Audio session: " + ex.Message); }
                            }
                        }
                        catch (Exception ex) { errors.Add("Audio device: " + ex.Message); }
                    }
                }
            }
            catch (Exception ex) { errors.Add("Windows audio output: " + ex.Message); }
            var fallbackTitle = FoobarBridge.ReadTitle();
            return new { type = "diagnostics-result", requestId, schemaVersion = 1, startedAt,
                capturedAt = DateTimeOffset.Now, systemCurrentPlayer, bridge,
                trackChangedDuringCapture = startKey != state.Key,
                mediaSessions = sessions, audioOutputs = audio,
                foobarFallback = new { title = fallbackTitle, audioActive = fallbackTitle != null && FoobarBridge.IsPlaying() },
                musicSource = new { status = "unknown", provider = (string)null,
                    reason = "当前实现未采集播放器内部音源 ID、曲目平台 ID 或媒体 URL。应用标识、音频输出进程及歌词检索来源均不能证明实际音源。" },
                errors };
        }
    }
}
