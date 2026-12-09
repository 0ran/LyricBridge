using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LyricBridge
{
    internal sealed partial class WsServer
    {
        private async Task<bool> HandleLyricsCommand(Client client, JsonElement data)
        {
            string cmd = data.GetProperty("cmd").GetString();
            if (!new[] { "search", "apply", "import", "retry", "online", "player", "source" }.Contains(cmd)) return false;
            string requestId = data.TryGetProperty("requestId", out var request) ? request.GetString() : "";
            string Text(string name) => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "";
            bool Current() => Text("key") == _state.Key && data.TryGetProperty("revision", out var rev) && rev.TryGetInt64(out var n) && n == _state.LyricRevision;
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(client.Cancel.Token);
                budget.CancelAfter(TimeSpan.FromSeconds(18));
                if (cmd == "search")
                {
                    string key, preferred, album; long revision; bool allowShortPlayback;
                    lock (_state.Gate)
                    {
                        if (!LyricLoader.OnlineEnabled) throw new InvalidOperationException(I18n.T("err_online_off"));
                        key = _state.Key; revision = _state.LyricRevision;
                        preferred = LyricLoader.PreferredSource;
                        bool currentTrack = LyricLoader.Norm(Text("title")) == LyricLoader.Norm(_state.Title)
                            && LyricLoader.Norm(Text("artist")) == LyricLoader.Norm(_state.Artist);
                        album = data.TryGetProperty("album", out _) ? Text("album") : currentTrack ? _state.Album : "";
                        allowShortPlayback = currentTrack && LyricLoader.AllowsShortPlayback(_state.Player);
                    }
                    double duration = data.TryGetProperty("duration", out var d) && d.TryGetDouble(out var seconds) && double.IsFinite(seconds) ? Math.Clamp(seconds, 0, 86400) : 0;
                    var (candidates, trace) = await LyricLoader.SearchAsync(Text("title"), Text("artist"), duration, budget.Token, album, preferred, allowShortPlayback);
                    if (!LyricLoader.OnlineEnabled || preferred != LyricLoader.PreferredSource) throw new InvalidOperationException(I18n.T("err_settings_changed"));
                    client.Candidates = candidates.ToDictionary(c => c.Id);
                    client.SearchKey = key; client.SearchRevision = revision;
                    await SendAsync(client, JsonSerializer.Serialize(new { type = "search-result", requestId, key, revision, candidates = candidates.Select(c => c.Summary), trace }));
                    return true;
                }
                if (cmd == "online")
                {
                    LyricLoader.ApplySettings(_state, online: data.GetProperty("enabled").GetBoolean());
                }
                else if (cmd == "source")
                {
                    string source = Text("source");
                    if (!LyricLoader.IsSupportedSource(source)) throw new InvalidOperationException("不支持的歌词来源");
                    LyricLoader.ApplySettings(_state, source: source);
                    client.Candidates.Clear();
                }
                else if (cmd == "player")
                {
                    string id = Text("player");
                    if (id.Length > 0 && (!Watcher.CanSelectPlayer(id) || !Watcher.PlayerIds.Contains(id) && !Watcher.KnownPlayers.Contains(id))) throw new InvalidOperationException("无法识别所选播放器");
                    lock (_state.Gate) { Watcher.PreferredPlayer = id; _state.Reset("", "", "", "", ""); _state.SetPlaying(false); BridgeMedia.Detach(); }
                }
                else if (cmd == "apply")
                {
                    if (!client.Candidates.TryGetValue(Text("id"), out var candidate)) throw new InvalidOperationException("候选已失效，请重新搜索");
                    if (!LyricLoader.AllowsSource(candidate.Source, LyricLoader.PreferredSource)) throw new InvalidOperationException(I18n.T("err_fixed_source"));
                    string selectedSource = LyricLoader.PreferredSource;
                    var doc = await LyricLoader.FetchAsync(candidate, budget.Token);
                    if (!LyricLoader.OnlineEnabled || selectedSource != LyricLoader.PreferredSource) throw new InvalidOperationException(I18n.T("err_settings_changed"));
                    if (!doc.Ok) throw new InvalidOperationException("该来源没有可用歌词，请选择其他候选");
                    if (data.TryGetProperty("preview", out var preview) && preview.ValueKind == JsonValueKind.True)
                    {
                        await SendAsync(client, JsonSerializer.Serialize(new { type = "preview-result", requestId, candidate = candidate.Summary,
                            lyric = new { synced = doc.Synced, plain = doc.Plain, instrumental = doc.Instrumental, lines = doc.Lines.Select(l => new { t = l.T, x = l.Text }) } }));
                        return true;
                    }
                    lock (_state.Gate)
                    {
                        if (!Current() || client.SearchKey != _state.Key || client.SearchRevision != _state.LyricRevision || _state.Key.Length == 0)
                            throw new InvalidOperationException("歌曲或歌词已变化，请为当前歌曲重新搜索");
                        doc.Manual = true;
                        LyricLoader.Retry(_state); _state.SetLyric(doc);
                        LyricLoader.Save(_state.Title, _state.Artist, _state.Album, doc);
                    }
                }
                else if (cmd == "import")
                {
                    string content = Text("text");
                    if (content.Length == 0 || content.Length > 500_000) throw new ArgumentException("歌词文件必须为 1–500000 字符");
                    var doc = LyricLoader.FromText(content, "local");
                    if (!doc.Ok) throw new ArgumentException("未找到有效歌词");
                    doc.Manual = true; doc.Score = 1; doc.Note = I18n.T("note_manual");
                    lock (_state.Gate)
                    {
                        if (!Current() || _state.Key.Length == 0) throw new InvalidOperationException("请先播放歌曲；切歌后需要重新导入");
                        LyricLoader.Retry(_state); _state.SetLyric(doc);
                        LyricLoader.Save(_state.Title, _state.Artist, _state.Album, doc);
                    }
                }
                else if (cmd == "retry")
                {
                    lock (_state.Gate)
                    {
                        if (!Current()) throw new InvalidOperationException("歌曲已变化，请重试");
                        if (!LyricLoader.OnlineEnabled) throw new InvalidOperationException(I18n.T("err_online_off"));
                        if (_state.Lyr.Manual) throw new InvalidOperationException("当前歌曲已手动绑定歌词。可搜索后重新绑定，或导入其他歌词。");
                        if (_state.Key.Length > 0) LyricLoader.ClearAutomaticCache(_state.Title, _state.Artist, _state.Album);
                        LyricLoader.Retry(_state);
                    }
                }
                await SendAsync(client, JsonSerializer.Serialize(new { type = "command-result", cmd, requestId, ok = true }));
            }
            catch (Exception ex)
            {
                await SendAsync(client, JsonSerializer.Serialize(new { type = "command-result", cmd, requestId, ok = false,
                    message = ex is OperationCanceledException ? "请求超时，请重试" : ex.Message }));
            }
            return true;
        }
    }
}
