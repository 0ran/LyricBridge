using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Media.Control;
using NAudio.CoreAudioApi;

namespace LyricBridge
{
    /* ==========================================================================
       LyricBridge
       位置：系统媒体会话（按播放器差异分别处理）
       歌词：本地文件 / 缓存 → LRCLIB / 网易云 / QQ 音乐 / 酷狗
       输出：本机 WebSocket，供测试台与壁纸页面消费
       ========================================================================== */
    internal static class Program
    {
        // Keep the discovery order in sync with src/js/media.js.
        private static readonly int[] DiscoveryPorts = { 8765, 18765, 28765, 38765, 48765 };
        private static int Port = int.TryParse(Argument("--port"), out var port) && port > 1024 && port < 65536 ? port : DiscoveryPorts[0];
        internal static string Argument(string name) { var args = Environment.GetCommandLineArgs(); int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : ""; }

        // Keep writable settings, caches and logs beside the portable executable, outside the wallpaper package.
        internal static readonly string DataDir = ResolveDataDir();

        private static string ResolveDataDir()
        {
            try
            {
                var p = Path.Combine(
                    AppContext.BaseDirectory, "data");
                if (!string.IsNullOrWhiteSpace(Argument("--data-dir"))) p = Path.GetFullPath(Argument("--data-dir"));
                Directory.CreateDirectory(p);
                return p;
            }
            catch { return AppContext.BaseDirectory; }
        }

        private static async Task Main(string[] args)
        {
            // WinExe 没有控制台；只有调试参数才把输出接回调用它的命令行窗口
            bool cli = args.Length > 0 && (args[0] == "--test" || args[0] == "--foobar" || args[0] == "--self-test" || args[0] == "--probe" || args[0] == "--album-probe" || args[0] == "--artist-probe" || args[0] == "--dump-ui");
            if (cli) AttachToParentConsole();
            else { try { Console.OutputEncoding = Encoding.UTF8; } catch { } }

            // 由持有监听端口的进程打开页面。重复启动不改写运行日志，也无需猜测当前端口。
            bool fixture = args.Contains("--test-server");
            bool first = true;
            using var openRequest = cli ? null : new EventWaitHandle(false, EventResetMode.AutoReset,
                @"Local\TidalRoom.LyricBridge.Open." + (fixture ? "Test." : "") + Port, out first);
            if (openRequest != null && !first)
            {
                openRequest.Set();
                return;
            }

            // 日志同时落盘到用户数据目录的 run.log，下次出问题不用再靠截图抄控制台
            try
            {
                var logPath = Path.Combine(DataDir, "run.log");
                var fs = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                Console.SetOut(new DualWriter(Console.Out, new StreamWriter(fs) { AutoFlush = true }));
            }
            catch { }

            if (args.Contains("--dump-ui")) { DumpUi(); return; }
            if (args.Contains("--self-test")) { LyricsSelfTest.Run(); return; }
            if (args.Length >= 2 && args[0] == "--artist-probe")
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                Console.WriteLine(JsonSerializer.Serialize(await Artists.Find(args[1], timeout.Token)));
                return;
            }
            if (args.Length >= 4 && args[0] == "--album-probe")
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                Console.WriteLine(JsonSerializer.Serialize(await Albums.Find(args[1], args[2], args[3], timeout.Token)));
                return;
            }

            if (args.Length >= 3 && args[0] == "--probe") { double.TryParse(args.Length > 3 ? args[3] : "0", out var duration); await LyricsSelfTest.Probe(args[1], args[2], duration); return; }

            // 调试用：不依赖任何播放器，直接验证某个歌名能不能取到歌词
            //   LyricBridge.exe --test "歌名" "歌手" [时长秒]
            if (args.Length >= 2 && args[0] == "--test")
            {
                double d = 0;
                if (args.Length > 3) double.TryParse(args[3], out d);
                var doc = await LyricLoader.ResolveForTest(args[1], args.Length > 2 ? args[2] : "", d);
                Console.WriteLine($"来源={doc.Source}  得分={doc.Score:F2}  行数={doc.Lines.Count}  备注={doc.Note}");
                Console.WriteLine("路径: " + string.Join(" / ", doc.Trace));
                foreach (var l in doc.Lines.GetRange(0, Math.Min(5, doc.Lines.Count)))
                    Console.WriteLine($"  [{l.T,7:F2}] {l.Text}");
                return;
            }

            // 调试用：foobar 旁路自检（窗口标题 + 音频会话状态）
            //   LyricBridge.exe --foobar
            if (args.Length >= 1 && args[0] == "--foobar")
            {
                Console.WriteLine("foobar 进程: " + (Process.GetProcessesByName("foobar2000").Length > 0 ? "在运行" : "未运行"));
                Console.WriteLine("窗口标题  : " + (FoobarBridge.ReadTitle() ?? "(读不到，可能没加载曲目)"));
                Console.WriteLine("音频会话  : " + (FoobarBridge.IsPlaying() ? "Active（正在出声）" : "Inactive（暂停/停止）"));
                return;
            }

            if (fixture && (Port == 8765 || Argument("--data-dir").Length == 0))
                throw new ArgumentException("Test server requires isolated port and data directory");
            var ports = fixture || args.Contains("--port") ? new[] { Port } : DiscoveryPorts;
            using var listener = Bind(ports);
            if (listener == null)
            {
                var message = "LyricBridge 无法监听本机端口 " + string.Join(", ", ports) + "。请检查端口占用或使用 --port 指定其他端口。";
                Console.WriteLine(message);
                if (!fixture && !args.Contains("--headless")) MessageBox.Show(message, "LyricBridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Environment.ExitCode = 1;
                return;
            }
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var state = new PlayState();
            var server = new WsServer(Port, state);
            if (fixture)
            {
                LyricLoader.ApplySettings(state, online: false, source: "");
                state.Reset("fixture|Test song", "test-fixture", "Test song", "Test artist", "Test album");
                state.SetPlaying(false); state.SetDuration(180); state.TimelineKnown = true;
                state.SetLyric(LyricLoader.FromText("[00:00]Test line\n[00:05]Second line", "local"));
                await server.RunAsync(listener); return;
            }
            var registration = ThreadPool.RegisterWaitForSingleObject(openRequest, (_, _) => OpenPage(Port), null, Timeout.Infinite, false);

            Console.WriteLine("潮汐歌词 2.0.1 · 跟随 Windows 系统媒体播放器");
            Console.WriteLine("  播放器：Spotify / Apple Music / foobar2000 等，功能取决于媒体会话能力");
            Console.WriteLine("  歌词来源：网易云音乐 / QQ 音乐 / 酷狗音乐 / 汽水音乐 / LRCLIB");
            Console.WriteLine($"  测试台: http://127.0.0.1:{Port}");
            Console.WriteLine();

            _ = Task.Run(() => Watcher.RunAsync(state));

            // 常驻托盘：无窗口、无控制台，双击 exe 也只是多个图标
            if (!args.Contains("--headless")) StartTray(Port, state);

            try { await server.RunAsync(listener); }
            finally { registration.Unregister(null); }
        }

        internal static TcpListener Bind(IEnumerable<int> ports)
        {
            foreach (int port in ports)
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    listener.ExclusiveAddressUse = true;
                    listener.Start();
                    return listener;
                }
                catch (SocketException ex)
                {
                    listener.Stop();
                    Console.WriteLine($"端口 {port} 不可用 ({ex.SocketErrorCode})");
                }
            }
            return null;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint dwProcessId);

        /// <summary>WinExe 没有控制台，调试参数下把输出接回调用它的 cmd 窗口。</summary>
        private static void AttachToParentConsole()
        {
            try
            {
                if (!AttachConsole(0xFFFFFFFF)) return; // ATTACH_PARENT_PROCESS
                var w = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                Console.SetOut(w);
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch { }
        }

        internal static void OpenPage(int port)
        {
            try { Process.Start(new ProcessStartInfo($"http://127.0.0.1:{port}/") { UseShellExecute = true }); }
            catch { }
        }

        /// <summary>调试用：逐语言打印托盘菜单文案，确认 36 种语言都能建出菜单（不写设置）。</summary>
        internal static void DumpUi()
        {
            string dump = "";
            var thread = new Thread(() =>
            {
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    var tray = new TrayContext(Port, new PlayState());
                    var lines = new List<string>();
                    foreach (var code in I18n.Codes)
                    {
                        I18n.Preview(code);
                        tray.RefreshMenu();
                        var menu = tray.Menu;
                        var items = menu.Items.Cast<ToolStripItem>()
                            .Select(item => item is ToolStripSeparator ? "---" : item.Text)
                            .Where(text => text.Length > 0);
                        lines.Add("[" + code + "] " + I18n.NativeName(code) + " · " + tray.TooltipText);
                        lines.Add("  " + string.Join(" | ", items));
                    }
                    dump = string.Join("\n", lines);
                    tray.Close();
                }
                catch (Exception ex) { dump = "ERROR " + ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            thread.Join();
            Console.WriteLine(dump);
        }

        private static void StartTray(int port, PlayState state)
        {
            var t = new Thread(() =>
            {
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new TrayContext(port, state));
                }
                catch { }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }
    }

    /* ---------------------------------------------------------------- 托盘常驻 */

    internal sealed class TrayContext : ApplicationContext
    {
        private readonly NotifyIcon _icon;
        private readonly int _port;
        private readonly PlayState _state;
        private readonly List<ToolStripMenuItem> _lyricItems = new List<ToolStripMenuItem>();
        private readonly List<ToolStripMenuItem> _languageItems = new List<ToolStripMenuItem>();

        public TrayContext(int port, PlayState state)
        {
            _port = port;
            _state = state;
            _icon = new NotifyIcon { Icon = LoadIcon(), Visible = false };
            RebuildMenu();
            _icon.Visible = true;
            _icon.ShowBalloonTip(4000, I18n.T("tray_balloon_title"), I18n.T("tray_balloon_text"), ToolTipIcon.None);
        }

        /// <summary>按当前界面语言重建整份菜单；切换语言后立即调用。</summary>
        private void RebuildMenu()
        {
            var menu = new ContextMenuStrip
            {
                RightToLeft = I18n.IsRtl ? RightToLeft.Yes : RightToLeft.No
            };

            var open = new ToolStripMenuItem(I18n.T("tray_open"));
            open.Click += (s, e) => Program.OpenPage(_port);
            menu.Items.Add(open);
            menu.Items.Add(new ToolStripSeparator());

            var lyricModes = new (string Label, string Source)[]
            {
                (I18n.T("tray_source_auto"), ""),
                (I18n.T("brand_netease"), "netease"),
                (I18n.T("brand_qq"), "qq"),
                (I18n.T("brand_kugou"), "kugou"),
                (I18n.T("brand_soda"), "soda"),
                (I18n.T("brand_lrclib"), "lrclib"),
                (I18n.T("tray_source_local"), null)
            };
            _lyricItems.Clear();
            foreach (var (label, source) in lyricModes)
            {
                string mode = source;
                var item = new ToolStripMenuItem(label) { Tag = source };
                item.Click += (s, e) => ApplyLyricMode(mode);
                menu.Items.Add(item);
                _lyricItems.Add(item);
            }

            menu.Items.Add(new ToolStripSeparator());
            var aboutSources = new ToolStripMenuItem(I18n.T("tray_about"));
            aboutSources.Click += (s, e) => ShowAbout();
            menu.Items.Add(aboutSources);

            var autoStart = new ToolStripMenuItem(I18n.T("tray_autostart")) { CheckOnClick = true, Checked = AutoStart.Enabled };
            autoStart.Click += (s, e) => AutoStart.SetEnabled(autoStart.Checked);
            menu.Items.Add(autoStart);

            var language = new ToolStripMenuItem(I18n.T("tray_language"));
            var system = new ToolStripMenuItem(I18n.T("tray_language_system")) { Tag = I18n.SystemValue };
            system.Click += (s, e) => ApplyLanguage(I18n.SystemValue);
            language.DropDownItems.Add(system);
            language.DropDownItems.Add(new ToolStripSeparator());
            _languageItems.Clear();
            foreach (var code in I18n.Codes.OrderBy(I18n.NativeName, StringComparer.CurrentCulture))
            {
                string target = code;
                var item = new ToolStripMenuItem(I18n.NativeName(code)) { Tag = code };
                item.Click += (s, e) => ApplyLanguage(target);
                language.DropDownItems.Add(item);
                _languageItems.Add(item);
            }
            menu.Items.Add(language);

            menu.Items.Add(new ToolStripSeparator());
            var quit = new ToolStripMenuItem(I18n.T("tray_quit"));
            quit.Click += (s, e) =>
            {
                _icon.Visible = false;
                _icon.Dispose();
                Environment.Exit(0);
            };
            menu.Items.Add(quit);

            menu.Opening += (s, e) =>
            {
                lock (_state.Gate)
                {
                    string selected = LyricLoader.OnlineEnabled ? LyricLoader.PreferredSource : null;
                    foreach (var item in _lyricItems) item.Checked = Equals(item.Tag, selected);
                }
                foreach (var item in _languageItems)
                    item.Checked = I18n.Preference != I18n.SystemValue && Equals(item.Tag, I18n.Current);
                system.Checked = I18n.Preference == I18n.SystemValue;
            };

            var previous = _icon.ContextMenuStrip;
            _icon.ContextMenuStrip = menu;
            previous?.Dispose();
            string tooltip = I18n.T("tray_tooltip", ("port", _port));
            _icon.Text = tooltip.Length > 63 ? tooltip.Substring(0, 60) + "…" : tooltip;
        }

        private void ApplyLyricMode(string source)
        {
            try { LyricLoader.ApplySettings(_state, online: source != null, source: source ?? ""); }
            catch (Exception ex)
            {
                MessageBox.Show(I18n.T("tray_save_failed", ("error", ex.Message)), I18n.T("tray_app"),
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ApplyLanguage(string preference)
        {
            I18n.SetPreference(preference);
            RebuildMenu();
            string detail = I18n.Preference == I18n.SystemValue
                ? I18n.T("tray_language_system") + " · " + I18n.NativeName(I18n.Current)
                : I18n.NativeName(I18n.Current);
            _icon.ShowBalloonTip(2500, I18n.T("tray_app"), detail, ToolTipIcon.None);
        }

        private static void ShowAbout()
        {
            try
            {
                MessageBox.Show(I18n.T("about_body"), I18n.T("about_title"),
                    MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, I18n.BoxOptions);
            }
            catch
            {
                MessageBox.Show(I18n.T("about_body"), I18n.T("about_title"),
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        internal ContextMenuStrip Menu => _icon.ContextMenuStrip;
        internal string TooltipText => _icon.Text;
        internal void RefreshMenu() => RebuildMenu();

        internal void Close()
        {
            try
            {
                _icon.Visible = false;
                _icon.ContextMenuStrip = null;
                _icon.Dispose();
                Dispose();
            }
            catch { }
        }

        private static Icon LoadIcon()
        {
            try
            {
                using var s = typeof(TrayContext).Assembly.GetManifestResourceStream("LyricBridge.note.ico");
                if (s != null) return new Icon(s);
            }
            catch { }
            return SystemIcons.Application;
        }

    }

    internal static class AutoStart
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "TidalRoom.LyricBridge";

        public static bool Enabled
        {
            get
            {
                try
                {
                    using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                    return k?.GetValue(ValueName) != null;
                }
                catch { return false; }
            }
        }

        public static void SetEnabled(bool on)
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                if (k == null) return;
                if (on) k.SetValue(ValueName, "\"" + (Environment.ProcessPath ?? "") + "\"");
                else k.DeleteValue(ValueName, false);
            }
            catch { }
        }
    }

    /* ---------------------------------------------------------------- 日志双写 */

    internal sealed class DualWriter : TextWriter
    {
        private readonly TextWriter _a, _b;
        public DualWriter(TextWriter a, TextWriter b) { _a = a; _b = b; }
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string value)
        {
            _a.WriteLine(value);
            _b.WriteLine(value);
            _b.Flush();
        }
        public override void Write(string value) { _a.Write(value); _b.Write(value); }
        public override void Write(char value) { _a.Write(value); _b.Write(value); }
    }

    /* ---------------------------------------------------------------- 歌词模型 */

    internal sealed class LyricLine
    {
        public double T;
        public string Text = "";
    }

    internal sealed class LyricDoc
    {
        public string Source = "none";
        public double Score;
        public double DurDiff = 0;
        public string Note = "";
        public List<string> Trace = new List<string>();
        public List<LyricLine> Lines = new List<LyricLine>();
        public string Plain = "";
        public bool Synced = true, Instrumental, Manual;
        public int MatchVersion;
        public double Duration;
        public bool Ok => Lines.Count > 0 || !string.IsNullOrWhiteSpace(Plain) || Instrumental;
    }

    /* ---------------------------------------------------------------- 播放状态 */

    internal sealed class PlayState
    {
        private static readonly Stopwatch Sw = Stopwatch.StartNew();
        public static double Now => Sw.Elapsed.TotalSeconds;

        // 每个播放器各自的固定滞后：手动调一次就记住，重启不丢
        // （Spotify 这类播放器的 SMTC 位置常比实际声音慢几秒，且每次都一样）
        private static readonly string OffsetFile =
            Path.Combine(Program.DataDir, "player-offsets.json");
        private static readonly Dictionary<string, double> PlayerOffsets = LoadOffsets();

        private static Dictionary<string, double> LoadOffsets()
        {
            var d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
                // 老版本把偏移存在 exe 同目录，第一次升级时顺手搬过来，
                // 用户手调过的 Spotify 补偿不能因为换目录就丢
                var legacy = Path.Combine(AppContext.BaseDirectory, "player-offsets.json");
                if (!File.Exists(OffsetFile) && File.Exists(legacy))
                {
                    try { File.Copy(legacy, OffsetFile); } catch { }
                }
                if (File.Exists(OffsetFile))
                {
                    using var j = JsonDocument.Parse(File.ReadAllText(OffsetFile));
                    foreach (var p in j.RootElement.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.Number) d[p.Name] = p.Value.GetDouble();
                }
            }
            catch { }
            return d;
        }

        private static void SaveOffsets()
        {
            try { File.WriteAllText(OffsetFile, JsonSerializer.Serialize(PlayerOffsets)); }
            catch { }
        }

        public readonly object Gate = new object();

        public string Key = "";
        public string Player = "";
        public string Title = "";
        public string RawTitle = "";   // SMTC 原样标题（本地播放器常是「歌手 - 歌名」整串）
        public string Artist = "";
        public string Album = "";
        public AlbumInfo AlbumInfo;
        public ArtistInfo ArtistInfo;
        public double Dur;
        public bool DurEstimated;
        public double Raw = -1;
        public double Rate = 1.0;
        public string Mode = "pending";
        public double StaleMs;
        public double LagSec;

        public LyricDoc Lyr = new LyricDoc();
        public double OffsetMs;
        public int LineIdx = -1;
        public int LyricAttempts;
        public bool LyricBusy;
        public long LyricRevision;
        public CancellationTokenSource LyricCancel;
        public double NextLyricTry;
        public bool TimelineKnown;
        public double TrackStart => _trackStart;

        private bool _playing = true;
        private double _frozen;
        private double _anchorPos;
        private double _anchorAt;
        private double _slew;
        private bool _anchored;

        private double _gapSum;
        private int _gapN;
        private double _gapMax;
        private double _errSum;
        private double _errMax;
        private int _errN;
        private double _trackStart;
        private int _sampleCount;
        private int _errStreak;
        private int _errSign;

        public void Reset(string key, string player, string title, string artist, string album, string rawTitle = null)
        {
            lock (Gate)
            {
                LyricCancel?.Cancel(); LyricCancel = null; LyricRevision++; NextLyricTry = 0; TimelineKnown = false;
                Key = key; Player = player; Title = title; Artist = artist; Album = album;
                AlbumInfo = null;
                ArtistInfo = null;
                RawTitle = string.IsNullOrEmpty(rawTitle) ? (title ?? "") : rawTitle;
                Dur = 0; Raw = -1; Rate = 1; Mode = "pending"; StaleMs = 0; LagSec = 0;
                DurEstimated = false;
                Lyr = new LyricDoc();
                OffsetMs = PlayerOffsets.TryGetValue(player ?? "", out var saved) ? saved : 0;
                LineIdx = -1;
                LyricAttempts = 0; LyricBusy = false;
                _anchorPos = 0; _anchorAt = Now; _slew = 0; _anchored = true;
                _playing = true; _frozen = 0;
                _gapSum = 0; _gapN = 0; _gapMax = 0;
                _errSum = 0; _errMax = 0; _errN = 0;
                _errStreak = 0; _errSign = 0;
                _trackStart = Now; _sampleCount = 0;
            }
        }

        /// <summary>暂停/继续。暂停时必须冻结时钟，否则进度条会自己往前爬。</summary>
        public void SetPlaying(bool playing)
        {
            lock (Gate)
            {
                if (playing == _playing) return;
                if (!playing)
                {
                    _frozen = PredictLocked();
                    _playing = false;
                }
                else
                {
                    _anchorPos = _frozen; _anchorAt = Now; _slew = 0; _anchored = true;
                    _playing = true;
                }
            }
        }

        public double GetDuration()
        {
            lock (Gate) return Dur;
        }

        public void SetDuration(double d)
        {
            if (d > 0 && Math.Abs(d - Dur) > 0.05)
            {
                lock (Gate) { Dur = d; DurEstimated = false; }
            }
        }

        /// <summary>收到一次「新的」位置采样。判定 seek / 微调 slew。</summary>
        public void OnSample(double pos, double staleMs, double rawPos, double lagSec)
        {
            lock (Gate)
            {
                // 暂停状态下位置只跟播放器走：它报多少就是多少，绝不外推
                if (!_playing)
                {
                    _frozen = pos;
                    Raw = rawPos; StaleMs = staleMs; LagSec = lagSec; _sampleCount++;
                    TrackLineLocked();
                    return;
                }

                double predicted = PredictLocked();
                double err = pos - predicted;

                if (!_anchored || Math.Abs(err) > 1.8)
                {
                    // 跳变：拖进度条 / 换曲 / 播放器刚启动
                    _anchorPos = pos; _anchorAt = Now; _slew = 0; _anchored = true;
                }
                else
                {
                    // 系统性滞后：连续 3 次同向、每次偏差都超过 0.5s，就不是抖动了，
                    // 而是播放器上报的位置本身就慢（Spotify 常见 1~2s）。slew 上限
                    // 0.35s/s 永远追不上，结果就是歌词固定慢几秒。直接对齐到实测位置。
                    int sign = err > 0 ? 1 : -1;
                    if (sign == _errSign && Math.Abs(err) > 0.5) _errStreak++;
                    else { _errSign = sign; _errStreak = 1; }

                    if (_errStreak >= 3)
                    {
                        _anchorPos = pos; _anchorAt = Now; _slew = 0; _errStreak = 0;
                    }
                    else
                    {
                        _slew += err * 0.3;
                        if (_slew > 0.35) _slew = 0.35;
                        if (_slew < -0.35) _slew = -0.35;
                    }
                }

                if (_sampleCount > 1 && Math.Abs(err) < 1.8)
                {
                    _errSum += Math.Abs(err); _errN++;
                    if (Math.Abs(err) > _errMax) _errMax = Math.Abs(err);
                }

                Raw = rawPos;
                StaleMs = staleMs;
                LagSec = lagSec;
                _sampleCount++;

                TrackLineLocked();
            }
        }

        public void AddGap(double gapSec)
        {
            lock (Gate)
            {
                if (gapSec <= 0 || gapSec > 30) return;
                _gapSum += gapSec; _gapN++;
                if (gapSec > _gapMax) _gapMax = gapSec;

                double avg = _gapSum / _gapN;
                if (_gapN < 3) Mode = "pending";
                else if (Dur <= 0 && _sampleCount <= 1) Mode = "none";
                else if (avg < 0.6) Mode = "live";
                else Mode = "event";
            }
        }

        private double PredictLocked()
        {
            if (!_playing) return _frozen;
            if (!_anchored) return 0;
            return _anchorPos + (Now - _anchorAt) * Rate + _slew;
        }

        public double Position()
        {
            lock (Gate)
            {
                double p = PredictLocked() + OffsetMs / 1000.0;
                if (Dur > 0 && p > Dur) p = Dur;
                return p < 0 ? 0 : p;
            }
        }

        public void Nudge(double ms)
        {
            lock (Gate)
            {
                OffsetMs += ms;
                if (OffsetMs > 5000) OffsetMs = 5000;
                if (OffsetMs < -5000) OffsetMs = -5000;
                PlayerOffsets[Player ?? ""] = OffsetMs;
                SaveOffsets();
                TrackLineLocked();
            }
        }

        public void ResetOffset()
        {
            lock (Gate)
            {
                OffsetMs = 0;
                PlayerOffsets[Player ?? ""] = 0;
                SaveOffsets();
                TrackLineLocked();
            }
        }

        /// <summary>没有新采样时也要让歌词行跟着本地时钟往前走。</summary>
        public void Tick()
        {
            lock (Gate) { TrackLineLocked(); }
        }

        public void SetLyric(LyricDoc doc)
        {
            lock (Gate)
            {
                Lyr = doc ?? new LyricDoc();
                // foobar2000 / 酷狗 / 汽水常把 EndTime 报成 0。没有时长就没法算进度条，
                // 也没法做时长校验；用歌词末行 + 12s 给一个可用的估算时长。
                if (Dur <= 0 && Lyr.Duration > 0) { Dur = Lyr.Duration; DurEstimated = true; }
                if (Dur <= 0 && Lyr.Lines.Count > 0)
                {
                    Dur = Math.Max(Lyr.Lines[Lyr.Lines.Count - 1].T + 12, Raw + 30);
                    DurEstimated = true;
                }
                TrackLineLocked();
            }
        }

        private void TrackLineLocked()
        {
            var lines = Lyr?.Lines;
            if (lines == null || lines.Count == 0) { LineIdx = -1; return; }
            double p = PredictLocked() + OffsetMs / 1000.0;
            int lo = 0, hi = lines.Count - 1, idx = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (lines[mid].T <= p + 1e-6) { idx = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            LineIdx = idx;
        }

        public string ToJson(bool includeCover = false)
        {
            lock (Gate)
            {
                // 推送前刷新当前行：即使播放器一个位置都不报，本地时钟也要把歌词往前推
                TrackLineLocked();
                double pos = PredictLocked() + OffsetMs / 1000.0;
                if (Dur > 0 && pos > Dur) pos = Dur;
                if (pos < 0) pos = 0;

                var lines = new List<object>(Lyr?.Lines?.Count ?? 0);
                if (Lyr != null)
                    foreach (var l in Lyr.Lines) lines.Add(new { t = Math.Round(l.T, 3), x = l.Text });

                // 有的播放器（例如部分版本的 QQ 音乐）根本不上报 SMTC 时间轴：位置、时长、
                // LastUpdatedTime 全是零值。这时 pos 其实是本地时钟：从识别到这首歌并开始
                // 播放时计时，暂停冻结、切歌归零。对外仍同时给出 timelineKnown=true（消费方
                // 如壁纸据此使用进度）和 timelineEstimated=true（标明是估算而非播放器实测）。
                bool timelineEstimated = !TimelineKnown && Key.Length > 0 && Title.Length > 0;

                var o = new
                {
                    t = Math.Round(Now, 3),
                    key = Key,
                    revision = LyricRevision,
                    online = LyricLoader.OnlineEnabled,
                    preferredPlayer = Watcher.PreferredPlayer,
                    playerOptions = Watcher.KnownPlayers.Select(id => new { id, name = Watcher.PlayerName(id) }).ToArray(),
                    fixedLyricSource = LyricLoader.PreferredSource,
                    language = I18n.Current,
                    sessions = Watcher.Sessions,
                    timelineKnown = TimelineKnown || timelineEstimated,
                    timelineEstimated,
                    player = Player,
                    playerName = Watcher.PlayerName(Player),
                    title = Title,
                    artist = Artist,
                    album = Album,
                    albumInfo = AlbumInfo,
                    artistInfo = ArtistInfo,
                    cover = includeCover ? BridgeMedia.Cover : null,
                    capabilities = new { play = BridgeMedia.CanPlay, seek = BridgeMedia.CanSeek, previous = BridgeMedia.CanPrevious, next = BridgeMedia.CanNext },
                    dur = Math.Round(Dur, 2),
                    durEstimated = DurEstimated,
                    pos = Math.Round(pos, 3),
                    playing = _playing,
                    raw = Math.Round(Raw < 0 ? 0 : Raw, 3),
                    rate = Math.Round(Rate, 3),
                    mode = Mode,
                    gapAvg = _gapN > 0 ? Math.Round(_gapSum / _gapN, 2) : 0,
                    gapMax = Math.Round(_gapMax, 2),
                    stale = Math.Round(StaleMs, 0),
                    lag = Math.Round(LagSec, 3),
                    off = Math.Round(OffsetMs, 0),
                    idx = LineIdx,
                    errMae = _errN > 0 ? Math.Round(_errSum / _errN * 1000, 1) : 0,
                    errMax = Math.Round(_errMax * 1000, 1),
                    errN = _errN,
                    lyr = new
                    {
                        source = Lyr?.Source ?? "none",
                        synced = Lyr?.Synced ?? false,
                        plain = Lyr?.Plain ?? "",
                        instrumental = Lyr?.Instrumental ?? false,
                        score = Math.Round(Lyr?.Score ?? 0, 2),
                        durDiff = Math.Round(Lyr?.DurDiff ?? 0, 2),
                        note = Lyr?.Note ?? "",
                        trace = Lyr?.Trace ?? new List<string>(),
                        n = Lyr?.Lines?.Count ?? 0,
                        lines
                    }
                };
                return JsonSerializer.Serialize(o);
            }
        }
    }

    /* ---------------------------------------------------------------- 会话监听 */

    /* ---------------------------------------------------------------- foobar 旁路 */

    /// <summary>
    /// 未启用 SMTC 组件的 foobar2000 使用窗口标题和音频会话旁路。
    /// 旁路没有可靠时间轴，只提供曲目和播放状态；不能据此同步歌词或 seek。
    /// </summary>
    internal static class FoobarBridge
    {
        private const string ProcName = "foobar2000";
        internal const string PlayerId = "foobar2000:window";
        private static readonly StringBuilder Sb = new StringBuilder(512);
        private static string _pending = "";
        private static int _stable;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        /// <summary>foobar 主窗口标题；没开 / 没加载曲目时返回 null。</summary>
        public static string ReadTitle()
        {
            var pids = new HashSet<uint>();
            try
            {
                foreach (var p in Process.GetProcessesByName(ProcName))
                {
                    pids.Add((uint)p.Id);
                    p.Dispose();
                }
            }
            catch { }
            if (pids.Count == 0) return null;

            string best = null;
            try
            {
                EnumWindows((h, l) =>
                {
                    try
                    {
                        GetWindowThreadProcessId(h, out uint pid);
                        if (!pids.Contains(pid)) return true;

                        int len = GetWindowText(h, Sb, Sb.Capacity);
                        if (len <= 0) return true;

                        string t = Sb.ToString().Trim();
                        if (!t.Contains("foobar2000", StringComparison.OrdinalIgnoreCase)) return true;
                        // 主窗口标题最长，其它是工具栏/浮动面板
                        if (t.Length > 0 && (best == null || t.Length > best.Length)) best = t;
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { return null; }

            return CleanTitle(best);
        }

        internal static string CleanTitle(string t)
        {
            if (string.IsNullOrWhiteSpace(t)) return null;
            t = t.Trim();
            t = Regex.Replace(t, @"\s*\[(?:paused|暂停|已暂停)\]\s*", " ", RegexOptions.IgnoreCase).Trim();

            // 主题/主程序会在尾部追加的东西，全剥掉
            foreach (var suffix in new[] { " - foobar2000", "- foobar2000", " [foobar2000]", "[foobar2000]", " – foobar2000" })
            {
                if (t.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    t = t.Substring(0, t.Length - suffix.Length).Trim();
                    break;
                }
            }
            if (Regex.IsMatch(t, @"^foobar2000(?:\s+v?\d[\w. -]*)?$", RegexOptions.IgnoreCase)) return null;

            // 有些主题用 "foobar2000 - 曲目" 这种前缀
            if (t.StartsWith("foobar2000 - ", StringComparison.OrdinalIgnoreCase))
                t = t.Substring("foobar2000 - ".Length).Trim();

            return t.Length >= 2 ? t : null;
        }

        /// <summary>播放器是否真的在出声（暂停 = 音频会话 Inactive）。</summary>
        public static bool IsPlaying()
        {
            try
            {
                var pids = new HashSet<uint>();
                foreach (var p in Process.GetProcessesByName(ProcName)) { pids.Add((uint)p.Id); p.Dispose(); }
                if (pids.Count == 0) return false;

                using var en = new MMDeviceEnumerator();
                using var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var sessions = dev.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    try
                    {
                        var s = sessions[i];
                        // AudioSessionState: Inactive=0, Active=1, Expired=2
                        if (pids.Contains(s.GetProcessID) && (int)s.State == 1)
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        /// <summary>把 foobar 的曲目写进共享状态。返回 true 表示这轮由 foobar 接管。</summary>
        internal static bool Update(PlayState st, string t, bool playing, bool selected, bool blocked)
        {
            if (blocked || t == null) { _pending = ""; _stable = 0; return false; }
            bool owns = st.Player == PlayerId;
            // 自动选择不能让已暂停的 foobar 抢走另一个播放器；手动选择允许读取暂停曲目。
            if (!playing && !selected && !owns) return false;
            if (st.Key != PlayerId + "|" + t)
            {
                if (!playing && owns) { st.SetPlaying(false); return true; }
                // 换曲/缓冲时标题会闪动，连续两次读到同一个新标题才认。
                if (t == _pending) _stable++;
                else { _pending = t; _stable = 1; }
                if (_stable < 2) return owns;
                SplitTitle(t, out string title, out string artist);
                st.Reset(PlayerId + "|" + t, PlayerId, title, artist, "", t);
                Console.WriteLine($"[曲目] foobar2000  {title} — {artist}  (标题旁路，无时间轴)");
            }
            st.SetPlaying(playing);
            return true;
        }

        internal static void SplitTitle(string t, out string title, out string artist)
        {
            title = t; artist = "";
            int sep = t.IndexOf(" - ", StringComparison.Ordinal);
            if (sep > 0 && sep < t.Length - 3)
            {
                string a = t.Substring(0, sep).Trim();
                string n = t.Substring(sep + 3).Trim();
                if (a.Length > 0 && n.Length > 0)
                {
                    artist = a;
                    // 默认标题格式：歌手 - [专辑 #曲号] 歌名。保留歌名末尾的版本标签。
                    title = Regex.Replace(n, @"^\[[^\]]+\]\s+(?=\S)", "");
                }
            }
        }
    }

    /* ---------------------------------------------------------------- 歌词解析 */

    internal static class Lrc
    {
        private static readonly Regex TagRx = new Regex(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
        private static readonly Regex OffRx = new Regex(@"\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<LyricLine> Parse(string text, out double offsetSec)
        {
            offsetSec = 0;
            var lines = new List<LyricLine>();
            if (string.IsNullOrWhiteSpace(text)) return lines;

            var om = OffRx.Match(text);
            if (om.Success && double.TryParse(om.Groups[1].Value, out var off)) offsetSec = off / 1000.0;

            foreach (var raw in text.Replace("\r", "").Split('\n'))
            {
                var ms = TagRx.Matches(raw);
                if (ms.Count == 0) continue;

                string content = TagRx.Replace(raw, "").Trim();
                content = Regex.Replace(content, @"<\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?>", "");

                foreach (Match m in ms)
                {
                    int min = int.Parse(m.Groups[1].Value);
                    int sec = int.Parse(m.Groups[2].Value);
                    if (sec >= 60) continue;
                    double frac = 0;
                    if (m.Groups[3].Success)
                    {
                        string f = m.Groups[3].Value;
                        frac = f.Length == 3 ? int.Parse(f) / 1000.0
                             : f.Length == 2 ? int.Parse(f) / 100.0
                             : int.Parse(f) / 10.0;
                    }
                    lines.Add(new LyricLine { T = min * 60 + sec + frac, Text = content });
                }
            }

            lines.Sort((a, b) => a.T.CompareTo(b.T));
            if (offsetSec != 0 && lines.Count > 0)
                foreach (var l in lines) l.T -= offsetSec;

            return lines.GroupBy(l => Math.Max(0, l.T)).OrderBy(g => g.Key)
                .Select(g => new LyricLine { T = g.Key, Text = string.Join("\n", g.Select(l => l.Text).Where(t => t.Length > 0).Distinct()) }).ToList();
        }
    }

    /* ---------------------------------------------------------------- WS 服务 */

    internal sealed partial class WsServer
    {
        private readonly int _port;
        private readonly PlayState _state;
        private readonly ConcurrentDictionary<int, Client> _clients = new ConcurrentDictionary<int, Client>();
        private int _seq;

        private sealed class Client
        {
            public NetworkStream Stream;
            public int Id;
            public string LastCover;
            public Dictionary<string, LyricCandidate> Candidates = new();
            public string SearchKey = "";
            public long SearchRevision;
            public readonly CancellationTokenSource Cancel = new();
            public readonly SemaphoreSlim WriteGate = new SemaphoreSlim(1, 1);
        }

        public WsServer(int port, PlayState state)
        {
            _port = port;
            _state = state;
        }

        public async Task RunAsync(TcpListener listener)
        {
            Console.WriteLine($"监听 127.0.0.1:{_port}");
            if (Environment.GetCommandLineArgs().Contains("--open")) Program.OpenPage(_port);

            _ = Task.Run(BroadcastLoop);

            while (true)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(); }
                catch { await Task.Delay(200); continue; }
                _ = Task.Run(() => HandleAsync(tcp));
            }
        }

        private async Task HandleAsync(TcpClient tcp)
        {
            int id = Interlocked.Increment(ref _seq);
            Client c = null;
            try
            {
                var ns = tcp.GetStream();
                string head = await ReadHeadersAsync(ns).WaitAsync(TimeSpan.FromSeconds(5));
                if (!head.StartsWith("GET /", StringComparison.Ordinal) || !BridgeRequests.AllowsRequest(head, _port))
                {
                    await RejectAsync(ns); return;
                }

                // 不是 WebSocket 升级请求 → 当作静态页面请求处理，
                // 这样直接开 http://127.0.0.1:8765 就能看测试台。
                if (!head.ToLowerInvariant().Contains("upgrade: websocket"))
                {
                    await ServeStaticAsync(ns, head);
                    tcp.Close();
                    return;
                }

                var m = Regex.Match(head, @"Sec-WebSocket-Key:\s*(\S+)", RegexOptions.IgnoreCase);
                if (!m.Success) { tcp.Close(); return; }

                string accept = Convert.ToBase64String(
                    SHA1.HashData(Encoding.UTF8.GetBytes(m.Groups[1].Value + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

                bool useProtocol = BridgeRequests.Header(head, "Sec-WebSocket-Protocol").Split(',', StringSplitOptions.TrimEntries).Contains("tidal-lyrics");
                string resp = "HTTP/1.1 101 Switching Protocols\r\n" +
                              "Upgrade: websocket\r\n" +
                              "Connection: Upgrade\r\n" +
                              (useProtocol ? "Sec-WebSocket-Protocol: tidal-lyrics\r\n" : "") +
                              $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
                var rb = Encoding.UTF8.GetBytes(resp);
                await ns.WriteAsync(rb, 0, rb.Length);

                c = new Client { Stream = ns, Id = id };
                _clients[id] = c;
                Console.WriteLine($"客户端接入 #{id}  共 {_clients.Count}");

                c.LastCover = BridgeMedia.Cover;
                await SendAsync(c, _state.ToJson(true));

                var buf = new byte[4096];
                while (tcp.Connected)
                {
                    var frame = await ReadFrameAsync(ns, buf);
                    if (frame == null) break;
                    if (frame.Value.Op == 0x8) break;
                    if (frame.Value.Op == 0x9)
                    {
                        await c.WriteGate.WaitAsync();
                        try { await SendRawAsync(ns, 0xA, frame.Value.Payload); } finally { c.WriteGate.Release(); }
                        continue;
                    }
                    if (frame.Value.Op == 0x1) await HandleCommandAsync(c, Encoding.UTF8.GetString(frame.Value.Payload));
                }
            }
            catch { }
            finally
            {
                c?.Cancel.Cancel();
                _clients.TryRemove(id, out _);
                try { tcp.Close(); } catch { }
            }
        }

        private const string LanguageToken = "__LYRICBRIDGE_LANGUAGE__";

        private static Task RejectAsync(NetworkStream ns) => ns.WriteAsync(Encoding.UTF8.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")).AsTask();

        private static async Task ServeStaticAsync(NetworkStream ns, string head)
        {
            try
            {
                var first = head.Split('\n')[0];
                var parts = first.Split(' ');
                string path = parts.Length > 1 ? parts[1] : "/";
                int q = path.IndexOf('?');
                if (q >= 0) path = path.Substring(0, q);
                if (path == "/" || path.Length == 0) path = "/index.html";

                byte[] body = null;
                if (path.StartsWith("/locales/", StringComparison.OrdinalIgnoreCase))
                {
                    // 调试页从这里取当前语言的文案；只认 36 个受支持的语言代码
                    string code = Path.GetFileName(path);
                    if (code.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) code = code[..^5];
                    if (I18n.IsSupported(code))
                    {
                        using var res = typeof(Program).Assembly.GetManifestResourceStream("LyricBridge.locales." + I18n.Normalize(code) + ".json");
                        if (res != null)
                        {
                            using var ms = new MemoryStream();
                            res.CopyTo(ms);
                            body = ms.ToArray();
                        }
                    }
                }
                else if (TryResolveStaticPath(path, out string full) && File.Exists(full))
                {
                    body = File.ReadAllBytes(full);
                }
                else
                {
                    // 单文件分发时不带 wwwroot 目录 —— 调试台页面从内嵌资源里取，
                    // 这样壁纸项目根目录只多出一个 exe，不多一个文件夹
                    var name = "LyricBridge.wwwroot." + path.TrimStart('/').Replace('/', '.');
                    using var res = typeof(Program).Assembly.GetManifestResourceStream(name);
                    if (res != null)
                    {
                        using var ms = new MemoryStream();
                        res.CopyTo(ms);
                        body = ms.ToArray();
                    }
                }

                // 首屏就直接用当前界面语言，避免先闪一下中文；连上后由 WS 帧里的 language 热更新
                if (body != null && path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    string html = Encoding.UTF8.GetString(body);
                    if (html.Contains(LanguageToken))
                        body = Encoding.UTF8.GetBytes(html.Replace(LanguageToken, I18n.Current));
                }

                if (body == null)
                {
                    var nf = Encoding.UTF8.GetBytes("404 not found");
                    await ns.WriteAsync(Encoding.UTF8.GetBytes(
                        "HTTP/1.1 404 Not Found\r\nContent-Length: " + nf.Length + "\r\nConnection: close\r\n\r\n"));
                    await ns.WriteAsync(nf);
                    return;
                }

                string type = path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? "text/html; charset=utf-8"
                            : path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? "application/javascript; charset=utf-8"
                            : path.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ? "text/css; charset=utf-8"
                            : path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "application/json; charset=utf-8"
                            : path.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase) ? "text/plain; charset=utf-8"
                            : "application/octet-stream";
                string header = "HTTP/1.1 200 OK\r\nContent-Type: " + type +
                                "\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer" +
                                "\r\nContent-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; connect-src 'self' ws://127.0.0.1:* ws://localhost:*; frame-ancestors 'none'; base-uri 'none'; form-action 'none'" +
                                "\r\nContent-Length: " + body.Length +
                                "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                await ns.WriteAsync(Encoding.UTF8.GetBytes(header));
                await ns.WriteAsync(body);
            }
            catch { }
        }

        internal static bool TryResolveStaticPath(string path, out string full)
        {
            string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
            full = "";
            try { full = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString((path ?? "").TrimStart('/')).Replace('/', Path.DirectorySeparatorChar))); }
            catch { return false; }
            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private async Task HandleCommandAsync(Client client, string json)
        {
            try
            {
                using var d = JsonDocument.Parse(json);
                if (!d.RootElement.TryGetProperty("cmd", out var cmd)) return;
                if (await HandleLyricsCommand(client, d.RootElement)) return;
                switch (cmd.GetString())
                {
                    case "diagnostics":
                        string requestId = d.RootElement.TryGetProperty("requestId", out var request) ? request.GetString() : "";
                        await SendAsync(client, JsonSerializer.Serialize(await MediaDiagnostics.CaptureAsync(_state, requestId, client.Cancel.Token)));
                        break;
                    case "snapshot":
                        // Read-only: a newly loaded wallpaper must also receive paused media.
                        client.LastCover = BridgeMedia.Cover;
                        await SendAsync(client, _state.ToJson(true));
                        break;
                    case "toggle":
                    case "seek":
                    case "previous":
                    case "next":
                        var ok = await BridgeMedia.CommandAsync(d.RootElement);
                        await SendAsync(client, JsonSerializer.Serialize(new { type = "command-result", ok }));
                        break;
                    case "offset":
                        if (d.RootElement.TryGetProperty("ms", out var ms) && ms.ValueKind == JsonValueKind.Number)
                            _state.Nudge(ms.GetDouble());
                        break;
                    case "reset":
                        _state.ResetOffset();
                        break;
                }
            }
            catch { }
        }

        private async Task BroadcastLoop()
        {
            while (true)
            {
                try
                {
                    if (!_clients.IsEmpty)
                    {
                        string json = _state.ToJson();
                        foreach (var kv in _clients)
                        {
                            var cover = BridgeMedia.Cover;
                            bool changed = kv.Value.LastCover != cover;
                            await SendAsync(kv.Value, changed ? _state.ToJson(true) : json);
                            kv.Value.LastCover = cover;
                        }
                    }
                }
                catch { }
                await Task.Delay(250);
            }
        }

        private static async Task SendAsync(Client c, string text)
        {
            await c.WriteGate.WaitAsync();
            try { await SendRawAsync(c.Stream, 0x1, Encoding.UTF8.GetBytes(text)).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { c.Stream?.Close(); }
            finally { c.WriteGate.Release(); }
        }

        private static async Task SendRawAsync(NetworkStream ns, int op, byte[] payload)
        {
            var header = new List<byte> { (byte)(0x80 | op) };
            int len = payload.Length;
            if (len < 126) header.Add((byte)len);
            else if (len < 65536) { header.Add(126); header.Add((byte)(len >> 8)); header.Add((byte)(len & 0xFF)); }
            else
            {
                header.Add(127);
                for (int i = 7; i >= 0; i--) header.Add((byte)((long)len >> (8 * i)));
            }
            await ns.WriteAsync(header.ToArray(), 0, header.Count);
            if (len > 0) await ns.WriteAsync(payload, 0, len);
        }

        private static async Task<string> ReadHeadersAsync(NetworkStream ns)
        {
            var buf = new List<byte>(1024);
            var one = new byte[1];
            while (buf.Count < 16384)
            {
                int n = await ns.ReadAsync(one, 0, 1);
                if (n <= 0) break;
                buf.Add(one[0]);
                int c = buf.Count;
                if (c >= 4 && buf[c - 1] == 10 && buf[c - 2] == 13 && buf[c - 3] == 10 && buf[c - 4] == 13) break;
            }
            return Encoding.UTF8.GetString(buf.ToArray());
        }

        private static async Task<(int Op, byte[] Payload)?> ReadFrameAsync(NetworkStream ns, byte[] buf)
        {
            if (!await ReadExactAsync(ns, buf, 2)) return null;
            int op = buf[0] & 0x0F;
            bool masked = (buf[1] & 0x80) != 0;
            long len = buf[1] & 0x7F;

            if (len == 126)
            {
                if (!await ReadExactAsync(ns, buf, 2)) return null;
                len = (buf[0] << 8) | buf[1];
            }
            else if (len == 127)
            {
                if (!await ReadExactAsync(ns, buf, 8)) return null;
                len = 0;
                for (int i = 0; i < 8; i++) len = (len << 8) | buf[i];
            }

            byte[] mask = null;
            if (masked)
            {
                mask = new byte[4];
                if (!await ReadExactAsync(ns, mask, 4)) return null;
            }

            if (len < 0 || len > 1_000_000 || !masked) return null;
            var payload = new byte[len];
            if (len > 0)
            {
                int need = (int)len, off = 0;
                while (off < need)
                {
                    int n = await ns.ReadAsync(payload, off, need - off);
                    if (n <= 0) return null;
                    off += n;
                }
                if (masked) for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];
            }
            return (op, payload);
        }

        private static async Task<bool> ReadExactAsync(NetworkStream ns, byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n = await ns.ReadAsync(buf, off, count - off);
                if (n <= 0) return false;
                off += n;
            }
            return true;
        }
    }
}
