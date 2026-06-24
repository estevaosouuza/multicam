using LibVLCSharp.Shared;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace MultiCamDesktop;

public partial class MainWindow : Window
{
    // ── Constants ────────────────────────────────────────────────────────────
    private const string ServerUrl    = "http://localhost:8080";
    private const string WsUrl        = "ws://localhost:8080/ws/control";
    private const string ProgramUrl   = "udp://@127.0.0.1:7000";
    private const int    LivePreviewPort = 7001;

    // ── State ────────────────────────────────────────────────────────────────
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<string, DeviceModel> _devices = new();
    private readonly DispatcherTimer _timerClock = new();
    private CancellationTokenSource _wsCts = new();

    private bool _isRec;
    private bool _isLive;
    private DateTime _sessionStart;
    private string? _sessionId;
    private Process? _serverProc;

    // ── FFmpeg path ───────────────────────────────────────────────────────────
    private static readonly string _ffmpegExe = FindFfmpegExe();

    private static string FindFfmpegExe()
    {
        try
        {
            var m = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? "";
            var u = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
            foreach (var dir in (m + ";" + u).Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var exe = System.IO.Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (System.IO.File.Exists(exe)) return exe;
            }
        }
        catch { }

        var local  = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var winget = System.IO.Path.Combine(local, "Microsoft", "WinGet", "Packages");
        if (System.IO.Directory.Exists(winget))
        {
            try
            {
                var hits = System.IO.Directory.GetFiles(winget, "ffmpeg.exe", System.IO.SearchOption.AllDirectories);
                if (hits.Length > 0) return hits[0];
            }
            catch { }
        }

        string[] known = {
            @"C:\ProgramData\chocolatey\bin\ffmpeg.exe",
            @"C:\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
            @"C:\Tools\ffmpeg\bin\ffmpeg.exe",
        };
        foreach (var p in known) if (System.IO.File.Exists(p)) return p;
        return "ffmpeg";
    }

    // ── VLC (only for local cam preview window) ───────────────────────────────
    private static LibVLC? _libVLC;
    private VlcMediaPlayer? _localCamPlayer;
    private Window? _localCamWindow;

    // ── MJPEG tile state ─────────────────────────────────────────────────────
    private readonly CancellationTokenSource?[] _tileMjpegCts    = new CancellationTokenSource?[4];
    private readonly string?[]                  _tileMjpegDevice = new string?[4];
    private readonly bool[]                     _tilePreviewEnabled = new bool[4]; // false by default

    // ── PC Webcam program output ─────────────────────────────────────────────
    private Process? _localCamProgramProc;
    private bool     _localCamIsProgram;

    // ── Models ───────────────────────────────────────────────────────────────
    sealed class DeviceModel
    {
        public string Id            { get; set; } = "";
        public string Name          { get; set; } = "";
        public string Ip            { get; set; } = "";
        public int    Battery       { get; set; }
        public int    WifiRssi      { get; set; }
        public string PreviewStatus { get; set; } = "";
        public string PreviewError  { get; set; } = "";
        public string TallyState    { get; set; } = "inactive";
        public long   PacketsRecv   { get; set; }
        public long   RttMs         { get; set; }
        public int    PreviewPort   { get; set; }
        public int    RelayPort     { get; set; }
    }

    // ── Init ─────────────────────────────────────────────────────────────────
    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        InitVlc();
        EnsureServerRunning();
        _ = Task.Run(EnumerateWebcams);

        _timerClock.Interval = TimeSpan.FromSeconds(1);
        _timerClock.Tick += TimerClock_Tick;
        _timerClock.Start();

        _ = ConnectWebSocketLoopAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _wsCts.Cancel();
        _timerClock.Stop();
        StopLocalCamProgram();
        for (int i = 0; i < 4; i++) StopTileMjpeg(i);
        try { _localCamPlayer?.Stop(); _localCamPlayer?.Dispose(); } catch { }
        try { _libVLC?.Dispose(); } catch { }
    }

    private void InitVlc()
    {
        try
        {
            _libVLC = new LibVLC("--no-osd", "--no-video-title-show", "--quiet");
            _localCamPlayer = new VlcMediaPlayer(_libVLC);
        }
        catch (Exception ex)
        {
            TbStatus.Text = $"VLC não iniciado: {ex.Message}";
        }
    }

    // ── Webcam enumeration ────────────────────────────────────────────────────
    private void EnumerateWebcams()
    {
        Dispatcher.Invoke(() => TbStatus.Text = "Detectando webcams...");
        var devices = new List<string>();

        try
        {
            // FFmpeg dshow list — works on all FFmpeg versions
            var psi = new ProcessStartInfo(_ffmpegExe, "-list_devices true -f dshow -i dummy")
            {
                RedirectStandardError = true,
                UseShellExecute  = false,
                CreateNoWindow   = true
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardError.ReadToEnd();
            p.WaitForExit(8000);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool inVideo = false;

            foreach (var rawLine in output.Split('\n'))
            {
                var line = rawLine.Trim();

                // FFmpeg 7+: lines like  "Webcam Name" (video)
                if (line.Contains("(video)"))
                {
                    var m2 = System.Text.RegularExpressions.Regex.Match(line, "\"([^\"]+)\"");
                    if (m2.Success && seen.Add(m2.Groups[1].Value))
                        devices.Add(m2.Groups[1].Value);
                    continue;
                }
                // Legacy dshow section headers
                if (line.Contains("DirectShow video devices")) { inVideo = true;  continue; }
                if (line.Contains("DirectShow audio devices")) { inVideo = false; continue; }
                if (!inVideo) continue;
                var m = System.Text.RegularExpressions.Regex.Match(line, "\"([^\"]+)\"");
                if (m.Success && !m.Groups[1].Value.StartsWith("@") && seen.Add(m.Groups[1].Value))
                    devices.Add(m.Groups[1].Value);
            }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => TbStatus.Text = $"Erro ao detectar webcams: {ex.Message}");
        }

        Dispatcher.Invoke(() =>
        {
            var prev = (CbLocalCamIndex.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
            CbLocalCamIndex.Items.Clear();
            if (devices.Count == 0)
            {
                CbLocalCamIndex.Items.Add(new ComboBoxItem { Content = "Nenhuma webcam detectada" });
                TbStatus.Text = "Nenhuma webcam detectada — clique ↺ para tentar novamente";
            }
            else
            {
                foreach (var d in devices)
                    CbLocalCamIndex.Items.Add(new ComboBoxItem { Content = d });
                TbStatus.Text = $"{devices.Count} webcam(s) detectada(s)";
            }
            var match = CbLocalCamIndex.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(i => i.Content?.ToString() == prev);
            CbLocalCamIndex.SelectedItem = match ?? CbLocalCamIndex.Items[0];
        });
    }

    private void BtnRefreshCams_Click(object sender, RoutedEventArgs e)
    {
        CbLocalCamIndex.Items.Clear();
        CbLocalCamIndex.Items.Add(new ComboBoxItem { Content = "Detectando..." });
        _ = Task.Run(EnumerateWebcams);
    }

    // ── Server auto-launch ───────────────────────────────────────────────────
    private void EnsureServerRunning()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await _http.GetAsync($"{ServerUrl}/api/health");
                if (res.IsSuccessStatusCode) { Dispatcher.Invoke(SetServerOnline); return; }
            }
            catch { }

            var serverExe = FindServerExe();
            if (serverExe == null)
            {
                Dispatcher.Invoke(() => TbStatus.Text = "Servidor não encontrado — inicie multicam-server manualmente.");
                return;
            }
            try
            {
                _serverProc = Process.Start(new ProcessStartInfo
                {
                    FileName         = serverExe,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(serverExe),
                    UseShellExecute  = true,
                    CreateNoWindow   = false,
                    WindowStyle      = ProcessWindowStyle.Minimized
                });
                Dispatcher.Invoke(() => TbStatus.Text = "Servidor iniciado — aguardando conexão...");
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => TbStatus.Text = $"Erro ao iniciar servidor: {ex.Message}");
            }
        });
    }

    private static string? FindServerExe()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            System.IO.Path.Combine(baseDir, @"..\..\..\..\multicam-server\bin\Debug\net9.0\multicam-server.exe"),
            System.IO.Path.Combine(baseDir, @"..\..\..\..\multicam-server\bin\Release\net9.0\multicam-server.exe"),
            System.IO.Path.Combine(baseDir, "multicam-server.exe"),
        };
        return candidates.Select(System.IO.Path.GetFullPath).FirstOrDefault(System.IO.File.Exists);
    }

    private void SetServerOnline()
    {
        EllServer.Fill     = new SolidColorBrush(Color.FromRgb(0x19, 0x76, 0xD2));
        TbServerLabel.Text = " Servidor online";
    }

    // ── WebSocket loop ───────────────────────────────────────────────────────
    private async Task ConnectWebSocketLoopAsync()
    {
        while (!_wsCts.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(WsUrl), _wsCts.Token);
                Dispatcher.Invoke(() =>
                {
                    SetServerOnline();
                    TbStatus.Text = "Conectado · aguardando câmeras...";
                });

                var buffer = new byte[65536];
                while (ws.State == WebSocketState.Open && !_wsCts.IsCancellationRequested)
                {
                    var result = await ws.ReceiveAsync(buffer, _wsCts.Token);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    HandleWsMessage(Encoding.UTF8.GetString(buffer, 0, result.Count));
                }
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                Dispatcher.Invoke(() =>
                {
                    EllServer.Fill     = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44));
                    TbServerLabel.Text = " Offline";
                    TbStatus.Text      = "Servidor offline — aguardando...";
                });
                await Task.Delay(3000, _wsCts.Token).ContinueWith(_ => { });
            }
        }
    }

    private void HandleWsMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

            if (type == "devices_list")
            {
                if (!root.TryGetProperty("devices", out var arr)) return;
                Dispatcher.Invoke(() => { _devices.Clear(); });
                foreach (var d in arr.EnumerateArray())
                    Dispatcher.Invoke(() => UpsertDevice(ParseDevice(d)));
            }
            else if (type == "device_update")
            {
                if (!root.TryGetProperty("device", out var d)) return;
                Dispatcher.Invoke(() => UpsertDevice(ParseDevice(d)));
            }
            else if (type == "device_removed")
            {
                var id = root.TryGetProperty("device_id", out var dv) ? dv.GetString() : null;
                if (id != null) Dispatcher.Invoke(() => RemoveDevice(id));
            }
        }
        catch { }
    }

    private static DeviceModel ParseDevice(JsonElement d) => new()
    {
        Id            = d.TryGetProperty("Id",             out var i)  ? i.GetString()  ?? "" : "",
        Name          = d.TryGetProperty("Name",           out var nm) ? nm.GetString() ?? "" : "",
        Ip            = d.TryGetProperty("ip",             out var ip) ? ip.GetString() ?? "" : "",
        Battery       = d.TryGetProperty("Battery",        out var b)  ? b.GetInt32()        : 0,
        WifiRssi      = d.TryGetProperty("WifiRssi",       out var r)  ? r.GetInt32()        : 0,
        PreviewStatus = d.TryGetProperty("preview_status", out var ps) ? ps.GetString() ?? "" : "",
        PreviewError  = d.TryGetProperty("preview_error",  out var pe) ? pe.GetString() ?? "" : "",
        TallyState    = d.TryGetProperty("TallyState",     out var ts) ? ts.GetString() ?? "inactive" : "inactive",
        PacketsRecv   = d.TryGetProperty("packets_recv",   out var pk) ? pk.GetInt64()       : 0,
        RttMs         = d.TryGetProperty("RttMs",          out var rt) ? rt.GetInt64()       : 0,
        PreviewPort   = d.TryGetProperty("PreviewPort",    out var pp) ? pp.GetInt32()       : 0,
        RelayPort     = d.TryGetProperty("RelayPort",      out var rp) ? rp.GetInt32()       : 0,
    };

    // ── Device management ────────────────────────────────────────────────────
    private void UpsertDevice(DeviceModel dev)
    {
        _devices[dev.Id] = dev;
        RefreshTiles();
        RefreshSidebar();
    }

    private void RemoveDevice(string id)
    {
        for (int i = 0; i < 4; i++)
        {
            if (_tileMjpegDevice[i] == id)
            {
                StopTileMjpeg(i);
                _tileMjpegDevice[i] = null;
            }
        }
        _devices.Remove(id);
        RefreshTiles();
        RefreshSidebar();
    }

    // ── Tile management ──────────────────────────────────────────────────────
    private void RefreshTiles()
    {
        var list = _devices.Values.ToList();
        for (int i = 0; i < 4; i++)
            UpdateTile(i, i < list.Count ? list[i] : null);

        TbDevCount.Text = $"{_devices.Count} câmera{(_devices.Count != 1 ? "s" : "")}";

        var pgmDev = _devices.Values.FirstOrDefault(d => d.TallyState == "program");
        TbProgramCam.Text = pgmDev != null
            ? $"● No ar: {pgmDev.Name}"
            : "Nenhuma câmera selecionada — clique no visor para selecionar";
        TbProgramCam.Foreground = pgmDev != null
            ? new SolidColorBrush(Color.FromRgb(0xFF, 0x66, 0x66))
            : new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44));
    }

    private void UpdateTile(int idx, DeviceModel? dev)
    {
        var border   = idx switch { 0 => Tile0Border,    1 => Tile1Border,    2 => Tile2Border,    _ => Tile3Border };
        var name     = idx switch { 0 => Tile0Name,      1 => Tile1Name,      2 => Tile2Name,      _ => Tile3Name };
        var detail   = idx switch { 0 => Tile0Detail,    1 => Tile1Detail,    2 => Tile2Detail,    _ => Tile3Detail };
        var tallyDot = idx switch { 0 => Tile0Tally,     1 => Tile1Tally,     2 => Tile2Tally,     _ => Tile3Tally };
        var pkts     = idx switch { 0 => Tile0Pkts,      1 => Tile1Pkts,      2 => Tile2Pkts,      _ => Tile3Pkts };
        var pgmBadge = idx switch { 0 => Tile0PgmBadge,  1 => Tile1PgmBadge,  2 => Tile2PgmBadge,  _ => Tile3PgmBadge };

        if (dev == null)
        {
            if (_tileMjpegDevice[idx] != null) StopTileMjpeg(idx);
            _tileMjpegDevice[idx] = null;
            border.BorderBrush   = new SolidColorBrush(Color.FromRgb(0x1A, 0x2A, 0x3A));
            name.Text            = $"CAM {idx + 1}";
            detail.Text          = "Aguardando...";
            tallyDot.Fill        = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22));
            pkts.Text            = "";
            pgmBadge.Visibility  = Visibility.Collapsed;
            UpdatePreviewToggleButton(idx, hasDevice: false);
            return;
        }

        // FIXED: capture previous ID BEFORE updating the slot
        var prevId = _tileMjpegDevice[idx];
        _tileMjpegDevice[idx] = dev.Id;

        var isStreaming = dev.PreviewStatus is "streaming" or "camera_streaming";

        if (isStreaming && _tilePreviewEnabled[idx])
        {
            // Start or restart MJPEG only when device changed or stream died
            if (prevId != dev.Id || _tileMjpegCts[idx] == null)
            {
                StopTileMjpeg(idx);
                _ = StartTileMjpegAsync(idx, dev.Id);
            }
        }
        else if (!isStreaming || !_tilePreviewEnabled[idx])
        {
            StopTileMjpeg(idx);
        }

        name.Text   = dev.Name;
        detail.Text = $"{dev.Ip}  ·  {dev.Battery}%  ·  {dev.WifiRssi}dBm  ·  {StatusLabel(dev)}";
        pkts.Text   = $"RTT {dev.RttMs}ms";

        var (tallyColor, borderColor, isCut) = dev.TallyState switch
        {
            "program" => (Color.FromRgb(0xCC, 0x00, 0x00), Color.FromRgb(0xAA, 0x00, 0x00), true),
            "preview" => (Color.FromRgb(0x00, 0xAA, 0x44), Color.FromRgb(0x00, 0x88, 0x33), false),
            _         => (Color.FromRgb(0x33, 0x33, 0x33), Color.FromRgb(0x1A, 0x2A, 0x3A), false),
        };
        tallyDot.Fill        = new SolidColorBrush(tallyColor);
        border.BorderBrush   = new SolidColorBrush(borderColor);
        pgmBadge.Visibility  = isCut ? Visibility.Visible : Visibility.Collapsed;

        UpdatePreviewToggleButton(idx, hasDevice: true);
    }

    private static string StatusLabel(DeviceModel dev) => dev.PreviewStatus switch
    {
        "streaming"        => $"streaming · {dev.PacketsRecv:N0} pkts",
        "camera_streaming" => "câmera ativa",
        "starting"         => "iniciando...",
        "stopped"          => "parado",
        "" or "idle"       => "aguardando",
        _ when dev.PreviewStatus.StartsWith("error") => $"erro: {dev.PreviewError}",
        _                  => dev.PreviewStatus
    };

    // ── Preview toggle ────────────────────────────────────────────────────────
    private void BtnPreview0_Click(object sender, RoutedEventArgs e) => TogglePreviewTile(0);
    private void BtnPreview1_Click(object sender, RoutedEventArgs e) => TogglePreviewTile(1);
    private void BtnPreview2_Click(object sender, RoutedEventArgs e) => TogglePreviewTile(2);
    private void BtnPreview3_Click(object sender, RoutedEventArgs e) => TogglePreviewTile(3);

    private void TogglePreviewTile(int idx)
    {
        _tilePreviewEnabled[idx] = !_tilePreviewEnabled[idx];

        if (_tilePreviewEnabled[idx])
        {
            var devId = _tileMjpegDevice[idx];
            if (devId != null && _devices.TryGetValue(devId, out var dev) &&
                dev.PreviewStatus is "streaming" or "camera_streaming")
            {
                StopTileMjpeg(idx);
                _ = StartTileMjpegAsync(idx, devId);
            }
        }
        else
        {
            StopTileMjpeg(idx);
        }

        UpdatePreviewToggleButton(idx, hasDevice: _tileMjpegDevice[idx] != null);
    }

    private Button GetTilePreviewBtn(int idx) => idx switch
    {
        0 => BtnPreview0,
        1 => BtnPreview1,
        2 => BtnPreview2,
        _ => BtnPreview3
    };

    private void UpdatePreviewToggleButton(int idx, bool hasDevice)
    {
        var btn = GetTilePreviewBtn(idx);
        if (!hasDevice)
        {
            btn.Content    = "👁 Preview";
            btn.Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
            btn.IsEnabled  = false;
            return;
        }
        btn.IsEnabled  = true;
        var on = _tilePreviewEnabled[idx];
        btn.Content    = on ? "⏸ Ocultar" : "👁 Preview";
        btn.Foreground = new SolidColorBrush(on
            ? Color.FromRgb(0x44, 0xAA, 0x55)
            : Color.FromRgb(0x44, 0x88, 0xCC));
    }

    // ── MJPEG tile methods ────────────────────────────────────────────────────
    private void StopTileMjpeg(int idx)
    {
        _tileMjpegCts[idx]?.Cancel();
        _tileMjpegCts[idx] = null;
        // _tileMjpegDevice[idx] intentionally NOT cleared here — that's the slot assignment
        var img   = GetTileImage(idx);
        var empty = GetTileEmpty(idx);
        Dispatcher.InvokeAsync(() =>
        {
            img.Visibility   = Visibility.Collapsed;
            img.Source       = null;
            empty.Visibility = Visibility.Visible;
        });
    }

    private async Task StartTileMjpegAsync(int idx, string deviceId)
    {
        var cts = new CancellationTokenSource();
        _tileMjpegCts[idx] = cts;

        var img   = GetTileImage(idx);
        var empty = GetTileEmpty(idx);
        var url   = $"{ServerUrl}/preview/{Uri.EscapeDataString(deviceId)}/stream";

        // Watchdog: if no frame in 15s, cancel so UpdateTile can retry
        bool firstFrame = false;
        _ = Task.Run(async () =>
        {
            await Task.Delay(15_000);
            if (!firstFrame && !cts.IsCancellationRequested)
                cts.Cancel();
        });

        try
        {
            using var httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var response   = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);

            if (!response.IsSuccessStatusCode)
            {
                await Task.Delay(3000, cts.Token);
                return;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            var carry   = new MemoryStream();
            var readBuf = new byte[1 << 16];

            while (!cts.Token.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(readBuf, cts.Token);
                if (n == 0) break;
                carry.Write(readBuf, 0, n);

                var data     = carry.ToArray();
                int consumed = 0;
                int pos      = 0;

                while (pos < data.Length - 1)
                {
                    if (!(data[pos] == 0xFF && data[pos + 1] == 0xD8)) { pos++; continue; }
                    int jStart = pos, jEnd = -1;
                    for (int k = jStart + 2; k < data.Length - 1; k++)
                        if (data[k] == 0xFF && data[k + 1] == 0xD9) { jEnd = k + 1; break; }
                    if (jEnd < 0) break;

                    firstFrame = true;
                    var frame = data[jStart..(jEnd + 1)];
                    await DisplayTileFrame(idx, frame, cts.Token);
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        img.Visibility   = Visibility.Visible;
                        empty.Visibility = Visibility.Collapsed;
                    });

                    consumed = jEnd + 1;
                    pos      = consumed;
                }

                carry = new MemoryStream();
                if (consumed < data.Length) carry.Write(data, consumed, data.Length - consumed);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _ = Dispatcher.InvokeAsync(() => TbStatus.Text = $"Tile {idx}: {ex.Message.Split('\n')[0]}");
        }
        finally
        {
            if (_tileMjpegCts[idx] == cts)
                _tileMjpegCts[idx] = null;
            cts.Dispose();
            _ = Dispatcher.InvokeAsync(() =>
            {
                img.Visibility   = Visibility.Collapsed;
                img.Source       = null;
                empty.Visibility = Visibility.Visible;
            });
        }
    }

    private async Task DisplayTileFrame(int idx, byte[] jpeg, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        await Dispatcher.InvokeAsync(() =>
        {
            try
            {
                var img = GetTileImage(idx);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.StreamSource     = new MemoryStream(jpeg);
                bmp.CacheOption      = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 640;
                bmp.EndInit();
                bmp.Freeze();
                img.Source = bmp;
            }
            catch { }
        }, DispatcherPriority.Render, ct);
    }

    private Image GetTileImage(int idx) => idx switch
    {
        0 => ImgTile0,
        1 => ImgTile1,
        2 => ImgTile2,
        _ => ImgTile3
    };

    private StackPanel GetTileEmpty(int idx) => idx switch
    {
        0 => Tile0Empty,
        1 => Tile1Empty,
        2 => Tile2Empty,
        _ => Tile3Empty
    };

    // ── Tile click = CUT ─────────────────────────────────────────────────────
    private void Tile0_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => CutToTile(0);
    private void Tile1_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => CutToTile(1);
    private void Tile2_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => CutToTile(2);
    private void Tile3_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => CutToTile(3);

    private void CutToTile(int idx)
    {
        var devId = _tileMjpegDevice[idx];
        if (devId == null)
        {
            TbStatus.Text = "Nenhuma câmera nesta posição.";
            return;
        }
        var dev = _devices.GetValueOrDefault(devId);
        if (dev == null) return;

        if (_localCamIsProgram)
        {
            StopLocalCamProgram();
            BtnLocalCamProgram.Content    = "📡  Colocar ao vivo (OBS)";
            BtnLocalCamProgram.Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x20, 0x35));
            BtnLocalCamProgram.Foreground = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));
        }

        _ = Task.Run(async () =>
        {
            foreach (var d in _devices.Values)
            {
                var state = d.Id == devId ? "program" : "inactive";
                try
                {
                    await _http.PostAsync($"{ServerUrl}/api/tally",
                        new StringContent(
                            $"{{\"state\":\"{state}\",\"device_id\":\"{d.Id}\"}}",
                            Encoding.UTF8, "application/json"));
                }
                catch { }
            }
        });

        TbStatus.Text = $"CUT → {dev.Name}";
    }

    // ── Sidebar ──────────────────────────────────────────────────────────────
    private void RefreshSidebar()
    {
        DeviceList.Children.Clear();

        if (_devices.Count == 0)
        {
            DeviceList.Children.Add(MakeText("Nenhuma câmera conectada.", 11, "#444444"));
            return;
        }

        foreach (var dev in _devices.Values)
        {
            var card = new Border
            {
                Background      = new SolidColorBrush(Color.FromRgb(0x0F, 0x20, 0x35)),
                BorderBrush     = new SolidColorBrush(Color.FromRgb(0x11, 0x1D, 0x2A)),
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(4),
                Padding         = new Thickness(10, 8, 10, 8),
                Margin          = new Thickness(0, 0, 0, 6),
            };

            var (dotColor, stateLabel) = dev.TallyState switch
            {
                "program" => (Color.FromRgb(0xCC, 0, 0),    "● NO AR"),
                "preview" => (Color.FromRgb(0, 0xAA, 0x44), "● PREVIEW"),
                _         => (Color.FromRgb(0x44, 0x44, 0x44), "○ inativo"),
            };

            var sp = new StackPanel();
            var header = new Grid();
            header.Children.Add(MakeText(dev.Name, 12, "#E8E8E8", bold: true));
            header.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment   = VerticalAlignment.Center,
                Children =
                {
                    new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(dotColor), Margin = new Thickness(0,0,4,0) },
                    MakeText(stateLabel, 9, ColorToHex(dotColor)),
                }
            });
            sp.Children.Add(header);
            sp.Children.Add(MakeText($"{dev.Ip}  ·  {dev.Battery}%  ·  {dev.WifiRssi}dBm", 10, "#555"));
            sp.Children.Add(MakeText(StatusLabel(dev), 10, dev.PreviewStatus == "streaming" ? "#2266CC" : "#555"));

            card.Child = sp;
            DeviceList.Children.Add(card);
        }
    }

    private static string ColorToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    // ── OBS sidebar buttons ──────────────────────────────────────────────────
    private void BtnCopyObsUrl_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(ProgramUrl);
        TbStatus.Text = "Link copiado! No OBS: Fontes → + → Media Source → desmarque 'arquivo local' → Input → cole a URL.";
    }

    private void BtnDownloadSdp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo($"{ServerUrl}/api/program/sdp") { UseShellExecute = true });
            TbStatus.Text = "Baixando .SDP...";
        }
        catch (Exception ex)
        {
            TbStatus.Text = $"Erro: {ex.Message}";
        }
    }

    // ── PC Webcam → OBS program stream ───────────────────────────────────────
    private void BtnLocalCamProgram_Click(object sender, RoutedEventArgs e)
    {
        if (_localCamIsProgram)
        {
            StopLocalCamProgram();
            BtnLocalCamProgram.Content    = "📡  Colocar ao vivo (OBS)";
            BtnLocalCamProgram.Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x20, 0x35));
            BtnLocalCamProgram.Foreground = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));
            TbProgramCam.Text             = "Nenhuma câmera selecionada — clique no visor para selecionar";
            TbProgramCam.Foreground       = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44));
            TbStatus.Text                 = "Webcam removida do ar.";
            return;
        }

        var camName = (CbLocalCamIndex.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
        if (string.IsNullOrEmpty(camName) || camName.Contains("Nenhuma") || camName.Contains("Detectando"))
        {
            TbStatus.Text = "Selecione uma webcam na lista. Clique ↺ para redetectar.";
            return;
        }

        // Set all Android cameras to inactive
        _ = Task.Run(async () =>
        {
            foreach (var d in _devices.Values)
                try { await _http.PostAsync($"{ServerUrl}/api/tally",
                    new StringContent($"{{\"state\":\"inactive\",\"device_id\":\"{d.Id}\"}}",
                        Encoding.UTF8, "application/json")); }
                catch { }
        });

        try
        {
            // H264 → MPEG-TS dual output: port 7000 (OBS) + port 7001 (browser /live)
            // Tee muxer [f=mpegts]url syntax is broken on Windows — use two separate maps
            // -rtbufsize 1M: keep dshow ring buffer small; 100M fills before FFmpeg reads
            // -fflags +nobuffer -flags low_delay: flush mpegts packets to UDP immediately
            // -bufsize 500k: VBV buffer ~0.25s instead of 2s → eliminates encoder latency
            // -g 15: IDR every 0.5s so OBS can start decoding quickly on connect
            var ffArgs = $"-y -rtbufsize 1M -f dshow -i video=\"{camName}\" " +
                         $"-fflags +nobuffer -flags low_delay " +
                         $"-c:v libx264 -preset ultrafast -tune zerolatency " +
                         $"-b:v 2000k -maxrate 2000k -bufsize 500k -g 15 -pix_fmt yuv420p -an " +
                         $"-map 0:v -f mpegts \"udp://127.0.0.1:7000?pkt_size=1316\" " +
                         $"-map 0:v -f mpegts \"udp://127.0.0.1:{LivePreviewPort}?pkt_size=1316\"";

            var psi = new ProcessStartInfo(_ffmpegExe, ffArgs)
            {
                UseShellExecute       = false,
                CreateNoWindow        = true,
                RedirectStandardError = true
            };

            _localCamProgramProc = Process.Start(psi);
            _localCamIsProgram   = true;

            // Drain stderr — not draining causes FFmpeg deadlock when pipe fills
            if (_localCamProgramProc != null)
            {
                var capturedProc = _localCamProgramProc;
                _ = Task.Run(async () =>
                {
                    int n = 0;
                    try
                    {
                        while (await capturedProc.StandardError.ReadLineAsync() is string line)
                        {
                            // Show first few FFmpeg errors in status bar
                            if (n++ < 5 && (line.Contains("error") || line.Contains("Error") || line.Contains("No such")))
                                Dispatcher.Invoke(() => TbStatus.Text = $"Webcam FFmpeg: {line.TrimEnd()}");
                        }
                    }
                    catch { }
                    // When FFmpeg exits, update UI
                    if (_localCamIsProgram && capturedProc.HasExited && capturedProc.ExitCode != 0)
                        Dispatcher.Invoke(() =>
                        {
                            TbStatus.Text = $"Webcam FFmpeg encerrou (código {capturedProc.ExitCode}) — verifique o nome da câmera";
                            _localCamIsProgram = false;
                            BtnLocalCamProgram.Content    = "📡  Colocar ao vivo (OBS)";
                            BtnLocalCamProgram.Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x20, 0x35));
                            BtnLocalCamProgram.Foreground = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));
                        });
                });
            }

            BtnLocalCamProgram.Content    = "⏹  Retirar do ar (Webcam)";
            BtnLocalCamProgram.Background = new SolidColorBrush(Color.FromRgb(0xAA, 0x00, 0x00));
            BtnLocalCamProgram.Foreground = new SolidColorBrush(Colors.White);
            TbProgramCam.Text             = $"● No ar: {camName} (PC)";
            TbProgramCam.Foreground       = new SolidColorBrush(Color.FromRgb(0xFF, 0x66, 0x66));
            TbStatus.Text                 = $"Webcam '{camName}' ao vivo → OBS:7000 | browser:7001";
        }
        catch (Exception ex)
        {
            TbStatus.Text = $"Erro ao iniciar webcam: {ex.Message}";
        }
    }

    private void StopLocalCamProgram()
    {
        _localCamIsProgram = false;
        try { _localCamProgramProc?.Kill(true); } catch { }
        _localCamProgramProc = null;
    }

    // ── PC Camera → separate preview window ──────────────────────────────────
    private void BtnLocalCamStart_Click(object sender, RoutedEventArgs e)
    {
        if (_localCamWindow != null && _localCamWindow.IsLoaded)
        {
            _localCamWindow.Activate();
            return;
        }

        if (_libVLC == null) return;
        try
        {
            var videoView = new LibVLCSharp.WPF.VideoView { Background = Brushes.Black };

            _localCamWindow = new Window
            {
                Title                 = "Câmera do PC — MultiCam Studio",
                Width                 = 640,
                Height                = 420,
                Background            = Brushes.Black,
                Content               = videoView,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner                 = this,
            };
            _localCamWindow.Closed += (_, _) =>
            {
                try { _localCamPlayer?.Stop(); } catch { }
                _localCamWindow = null;
                TbStatus.Text = "Câmera do PC fechada.";
            };

            _localCamWindow.Loaded += (_, _) =>
            {
                try
                {
                    var camName = (CbLocalCamIndex.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
                    if (string.IsNullOrEmpty(camName) || camName.Contains("Nenhuma") || camName.Contains("Detectando"))
                    {
                        Dispatcher.Invoke(() => TbStatus.Text = "Selecione uma webcam na lista antes de abrir o monitor.");
                        _localCamWindow?.Close();
                        return;
                    }
                    var media = new Media(_libVLC, "dshow://", FromType.FromLocation);
                    media.AddOption($":dshow-vdev={camName}");
                    media.AddOption(":live-caching=50");
                    media.AddOption(":dshow-fps=30");
                    media.AddOption(":dshow-size=1280x720");

                    _localCamPlayer!.Media = media;
                    videoView.MediaPlayer = _localCamPlayer;
                    _localCamPlayer.Play();
                }
                catch (Exception ex2)
                {
                    Dispatcher.Invoke(() => TbStatus.Text = $"Erro ao iniciar câmera: {ex2.Message}");
                }
            };

            _localCamWindow.Show();
            TbStatus.Text = "Câmera do PC abrindo...";
        }
        catch (Exception ex)
        {
            TbStatus.Text = $"Erro ao abrir câmera do PC: {ex.Message}";
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────
    private static TextBlock MakeText(string text, double size, string hex, bool bold = false) => new()
    {
        Text         = text,
        FontSize     = size,
        Foreground   = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!,
        FontWeight   = bold ? FontWeights.Bold : FontWeights.Normal,
        Margin       = new Thickness(0, 0, 0, 2),
        TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    // ── Clock ─────────────────────────────────────────────────────────────────
    private void TimerClock_Tick(object? sender, EventArgs e)
    {
        TbTimer.Text = DateTime.Now.ToString("HH:mm:ss");
        if (_sessionId != null && _isRec)
            TbSessionTimer.Text = (DateTime.Now - _sessionStart).ToString(@"hh\:mm\:ss");
    }

    // ── Toolbar buttons ───────────────────────────────────────────────────────
    private void BtnRec_Click(object sender, RoutedEventArgs e)
    {
        _isRec = !_isRec;
        BtnRec.Background = _isRec
            ? new SolidColorBrush(Color.FromRgb(0xCC, 0, 0))
            : new SolidColorBrush(Color.FromRgb(0x0F, 0x20, 0x35));
        BtnRec.Foreground = _isRec
            ? new SolidColorBrush(Colors.White)
            : new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));
        BtnRec.Content = _isRec ? "⏹  Parar gravação" : "⏺  Gravar";
        if (_isRec) { _sessionStart = DateTime.Now; TbSessionTimer.Text = "00:00:00"; }
        else          TbSessionTimer.Text = "—";
    }

    private void BtnLive_Click(object sender, RoutedEventArgs e)
    {
        _isLive = !_isLive;
        BtnLive.Background = _isLive
            ? new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28))
            : new SolidColorBrush(Color.FromRgb(0x0F, 0x20, 0x35));
        BtnLive.Content  = _isLive ? "◉  AO VIVO" : "◉  Transmitir";
        BtnLive.Foreground = _isLive
            ? new SolidColorBrush(Colors.White)
            : new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));
    }

    private void BtnCut_Click(object sender, RoutedEventArgs e)
        => TbStatus.Text = "Clique sobre uma câmera no visor para cortar para ela.";

    private void BtnAuto_Click(object sender, RoutedEventArgs e)
        => TbStatus.Text = "Alternância automática: disponível na próxima versão.";

    // ── Tally global ──────────────────────────────────────────────────────────
    private Task SendTallyAsync(string state, string? deviceId = null) =>
        _http.PostAsync($"{ServerUrl}/api/tally",
            new StringContent(
                deviceId != null
                    ? $"{{\"state\":\"{state}\",\"device_id\":\"{deviceId}\"}}"
                    : $"{{\"state\":\"{state}\"}}",
                Encoding.UTF8, "application/json"))
        .ContinueWith(_ => { });

    private async void BtnTallyProgram_Click(object sender, RoutedEventArgs e)
    {
        await SendTallyAsync("program");
        TbStatus.Text = "Todas as câmeras marcadas como NO AR.";
    }

    private async void BtnTallyPreview_Click(object sender, RoutedEventArgs e)
    {
        await SendTallyAsync("preview");
        TbStatus.Text = "Todas as câmeras em modo Preview.";
    }

    private async void BtnTallyInactive_Click(object sender, RoutedEventArgs e)
    {
        await SendTallyAsync("inactive");
        TbStatus.Text = "Tally desativado em todas as câmeras.";
    }

    // ── Session ───────────────────────────────────────────────────────────────
    private async void BtnSession_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await _http.PostAsync($"{ServerUrl}/api/sessions",
                new StringContent("{}", Encoding.UTF8, "application/json"));
            if (res.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                _sessionId = doc.RootElement.TryGetProperty("session_id", out var sid) ? sid.GetString() : null;
                TbSessionId.Text = $"ID: {_sessionId}";
                TbStatus.Text    = $"Nova sessão criada: {_sessionId}";
            }
        }
        catch (Exception ex) { TbStatus.Text = $"Erro ao criar sessão: {ex.Message}"; }
    }
}
