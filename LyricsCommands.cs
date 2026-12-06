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
            if (!new[] { "search", "apply", "import", "retry", "online", "player" }.Contains(cmd)) return false;
            string requestId = data.TryGetProperty("requestId", out var request) ? request.GetString() : "";
            string Text(string name) => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "";
            bool Current() => Text("key") == _state.Key && data.TryGetProperty("revision", out var rev) && rev.TryGetInt64(out var n) && n == _state.LyricRevision;
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(client.Cancel.Token);
                budget.CancelAfter(TimeSpan.FromSeconds(18));
                if (cmd == "search")
                {
                    if (!LyricLoader.OnlineEnabled) throw new InvalidOperationException("请先开启在线检索");
                    string key; long revision;
                    lock (_state.Gate) { key = _state.Key; revision = _state.LyricRevision; }
                    double duration = data.TryGetProperty("duration", out var d) && d.TryGetDouble(out var seconds) && double.IsFinite(seconds) ? Math.Clamp(seconds, 0, 86400) : 0;
                    var (candidates, trace) = await LyricLoader.SearchAsync(Text("title"), Text("artist"), duration, budget.Token);
                    client.Candidates = candidates.ToDictionary(c => c.Id);
                    client.SearchKey = key; client.SearchRevision = revision;
                    await SendAsync(client, JsonSerializer.Serialize(new { type = "search-result", requestId, key, revision, candidates = candidates.Select(c => c.Summary), trace }));
                    return true;
                }
                if (cmd == "online")
                {
                    LyricLoader.SetOnline(data.GetProperty("enabled").GetBoolean());
                    LyricLoader.Retry(_state);
                }
                else if (cmd == "player")
                {
                    string id = Text("player");
                    if (id.Length > 0 && !Watcher.PlayerIds.Contains(id)) throw new InvalidOperationException("播放器已退出，请重新选择");
                    Watcher.PreferredPlayer = id;
                    lock (_state.Gate) { _state.Reset("", "", "", "", ""); _state.SetPlaying(false); BridgeMedia.Detach(); }
                }
                else if (cmd == "apply")
                {
                    if (!client.Candidates.TryGetValue(Text("id"), out var candidate)) throw new InvalidOperationException("候选已失效，请重新搜索");
                    var doc = await LyricLoader.FetchAsync(candidate, budget.Token);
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
                    doc.Manual = true; doc.Score = 1; doc.Note = "手动导入";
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
                        if (_state.Key.Length > 0) LyricLoader.ClearCache(_state.Title, _state.Artist, _state.Album);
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
