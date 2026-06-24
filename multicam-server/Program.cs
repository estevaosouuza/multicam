using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using System.Diagnostics;

const int DiscoveryPort    = 54321;
const int PreviewBasePort  = 5100;
const int ProgramPort      = 7000;  // porta única que o OBS assiste — muda conforme o CUT
const int LivePreviewPort  = 7001;  // browser /live-stream — separado do OBS para evitar conflito de socket
const int SrtPort          = 7002;  // SRT output alternativo para OBS (se FFmpeg tiver suporte SRT)
const int SrtFeedPort      = 7004;  // Porta interna UDP → SRT forwarder (evita conflito com OBS na 7000)

var udp = new UdpClient(DiscoveryPort) { EnableBroadcast = true };
var devices = new ConcurrentDictionary<string, DeviceInfo>();
var pendingTimeRequests = new ConcurrentDictionary<string, long>();
var recorders = new ConcurrentDictionary<string, Process>();
var sessions = new ConcurrentDictionary<string, SessionInfo>();
var recordingsDb = Path.Combine(AppContext.BaseDirectory, "multicam.db");
var wsClients = new List<System.Net.WebSockets.WebSocket>();
var wsClientLock = new object();
var nextPreviewPort = PreviewBasePort;
var previewPortLock = new object();
Process? programMpegtsProc = null;
Process? srtForwarderProc = null;
int programMpegtsRelayPort = 0;
int programMpegtsLoopVersion = 0;
bool syncEnabled = true;
int syncJitterMarginMs = 30;

int AllocPreviewPort() { lock (previewPortLock) { return nextPreviewPort++; } }

void RecalcSyncHolds()
{
    if (!syncEnabled || devices.IsEmpty) return;
    var maxOneWay = devices.Values.Max(d => d.RttMs / 2.0);
    var totalBuffer = maxOneWay + syncJitterMarginMs;
    foreach (var d in devices.Values)
        d.SyncHoldMs = Math.Max(0, (int)(totalBuffer - d.RttMs / 2.0));
}

InitializeDatabase(recordingsDb);

// ─── Kill orphan FFmpeg processes from previous server instance ────────────────
// On Windows, child processes survive parent death — old FFmpeg hold UDP ports
// that the new server needs for MJPEG and program relays.
try
{
    foreach (var p in System.Diagnostics.Process.GetProcessesByName("ffmpeg"))
    {
        try { p.Kill(true); p.WaitForExit(500); } catch { }
    }
    Console.WriteLine("[startup] orphan ffmpeg processes killed");
}
catch { }

// ─── Resolve FFmpeg path (reads registry PATH — works even if process PATH is stale) ──
var ffmpegExe = FindFfmpegExe();
Console.WriteLine($"FFmpeg: {ffmpegExe}");

// Verifica suporte SRT no FFmpeg instalado
var srtAvailable = false;
try
{
    var srtCheck = Process.Start(new ProcessStartInfo(ffmpegExe, "-protocols -hide_banner")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
    if (srtCheck != null)
    {
        srtCheck.WaitForExit(3000);
        var protos = srtCheck.StandardOutput.ReadToEnd() + srtCheck.StandardError.ReadToEnd();
        srtAvailable = protos.Contains("srt");
        Console.WriteLine($"SRT output: {(srtAvailable ? "disponível (porta {SrtPort})" : "não disponível — instale FFmpeg com libsrt")}");
    }
}
catch { }

void InitializeDatabase(string dbPath)
{
    using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
    cn.Open();
    var cmd = cn.CreateCommand();
    cmd.CommandText = @"
        CREATE TABLE IF NOT EXISTS recordings (
            id TEXT PRIMARY KEY,
            stream_id TEXT,
            file_path TEXT,
            start_ts INTEGER,
            end_ts INTEGER,
            device_id TEXT,
            session_id TEXT
        );
        CREATE TABLE IF NOT EXISTS sessions (
            session_id TEXT PRIMARY KEY,
            started_at INTEGER,
            ended_at INTEGER,
            owner TEXT,
            session_token TEXT
        );
        CREATE TABLE IF NOT EXISTS events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            ts INTEGER,
            device_id TEXT,
            type TEXT,
            payload TEXT
        );";
    cmd.ExecuteNonQuery();
}

void LogEvent(string deviceId, string type, string payload = "")
{
    try
    {
        using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={recordingsDb}");
        cn.Open();
        var cmd = cn.CreateCommand();
        cmd.CommandText = "INSERT INTO events (ts, device_id, type, payload) VALUES ($ts, $d, $t, $p)";
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$d", deviceId);
        cmd.Parameters.AddWithValue("$t", type);
        cmd.Parameters.AddWithValue("$p", payload);
        cmd.ExecuteNonQuery();
    }
    catch { }
}

async Task BroadcastToWsClients(string json)
{
    var bytes = Encoding.UTF8.GetBytes(json);
    List<System.Net.WebSockets.WebSocket> snapshot;
    lock (wsClientLock)
    {
        wsClients.RemoveAll(ws => ws.State != System.Net.WebSockets.WebSocketState.Open);
        snapshot = new List<System.Net.WebSockets.WebSocket>(wsClients);
    }
    foreach (var ws in snapshot)
    {
        try { await ws.SendAsync(new ArraySegment<byte>(bytes), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None); }
        catch { }
    }
}

async Task SendUdp(IPEndPoint ep, object payload)
{
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    try
    {
        // Use ephemeral source port (NOT the discovery socket on port 54321).
        // Some devices (MIUI/Redmi) block UDP where src == dst port (54321→54321).
        using var sock = new UdpClient();
        await sock.SendAsync(bytes, bytes.Length, ep);
    }
    catch (Exception ex) { Console.WriteLine($"UDP send error: {ex.Message}"); }
}

async Task StartClockSync(DeviceInfo device, int rounds = 5)
{
    for (int i = 0; i < rounds; i++)
    {
        await Task.Delay(i == 0 ? 300 : 800);
        var nonce = Guid.NewGuid().ToString("N")[..10];
        var t0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pendingTimeRequests[nonce] = t0;
        await SendUdp(device.EndPoint, new { type = "time_request", nonce, t0 });
    }
}

async Task SubnetDiscover()
{
    // Find the local IPv4 address on a non-loopback interface
    var localIp = NetworkInterface.GetAllNetworkInterfaces()
        .Where(ni => ni.OperationalStatus == OperationalStatus.Up
                  && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
        .Where(ua => ua.Address.AddressFamily == AddressFamily.InterNetwork
                  && !IPAddress.IsLoopback(ua.Address)
                  && ua.Address.ToString().StartsWith("192.168."))
        .Select(ua => ua.Address)
        .FirstOrDefault();

    if (localIp == null) return;

    var bytes = localIp.GetAddressBytes();
    var discoverMsg = Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { type = "discover", server_ip = localIp.ToString() }));

    using var sender = new UdpClient();
    int sent = 0;
    for (int i = 1; i < 255; i++)
    {
        if (bytes[3] == i) continue;
        var target = new IPEndPoint(new IPAddress(new[] { bytes[0], bytes[1], bytes[2], (byte)i }), DiscoveryPort);
        try { await sender.SendAsync(discoverMsg, discoverMsg.Length, target); sent++; } catch { }
        if (i % 64 == 0) await Task.Delay(1); // yield briefly every 64 packets
    }
    Console.WriteLine($"[discover] subnet scan {bytes[0]}.{bytes[1]}.{bytes[2]}.1-254 — {sent} probes sent");
}

object DeviceSnapshot(DeviceInfo d) => new
{
    d.Id, d.Name,
    ip = d.EndPoint?.Address.ToString() ?? "",
    d.Battery, d.Temperature, d.WifiRssi,
    d.Offset, d.LastSeen,
    d.TallyState, d.PreviewPort, d.RelayPort, d.PreviewActive,
    packets_recv = d.PacketsRecv, packets_lost = d.PacketsLost, jitter_ms = Math.Round(d.JitterMs, 2),
    preview_status = d.PreviewStatus, preview_error = d.PreviewError,
    sync_hold_ms = syncEnabled ? d.SyncHoldMs : 0
};

Console.WriteLine("multicam-server — UDP discovery + clock-sync + WebSocket + REST");
Console.WriteLine($"UDP discovery on port {DiscoveryPort}");

// Subnet scan loop: bypass routers that block WiFi client broadcasts
_ = Task.Run(async () =>
{
    await Task.Delay(2000); // wait for server to finish starting
    while (true)
    {
        await SubnetDiscover();
        await Task.Delay(TimeSpan.FromSeconds(30));
    }
});

// ─── UDP receiver ──────────────────────────────────────────────────────────────
_ = Task.Run(async () =>
{
    while (true)
    {
        try
        {
            var result = await udp.ReceiveAsync();
            var json = Encoding.UTF8.GetString(result.Buffer, 0, result.Buffer.Length);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.GetProperty("type").GetString();
            var remoteEP = result.RemoteEndPoint;

            if (type == "announce")
            {
                var id = root.TryGetProperty("device_id", out var dv) ? dv.GetString() ?? remoteEP.ToString() : remoteEP.ToString();
                var name = root.TryGetProperty("name", out var nm) ? nm.GetString() ?? "unknown" : "unknown";
                var battery = root.TryGetProperty("battery", out var b) ? b.GetInt32() : -1;
                var temp = root.TryGetProperty("temperature", out var tmp) ? tmp.GetDouble() : 0.0;
                var rssi = root.TryGetProperty("wifi_rssi", out var r) ? r.GetInt32() : 0;

                var isNew = !devices.ContainsKey(id);
                var device = devices.GetOrAdd(id, _ => new DeviceInfo { Id = id, PreviewPort = AllocPreviewPort() });
                device.Name = name;
                device.EndPoint = remoteEP;
                device.Battery = battery;
                device.Temperature = temp;
                device.WifiRssi = rssi;
                device.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (root.TryGetProperty("preview_status", out var ps)) device.PreviewStatus = ps.GetString() ?? "";
                if (root.TryGetProperty("preview_error", out var pe)) device.PreviewError = pe.GetString() ?? "";

                var previewInfo = device.PreviewStatus.Length > 0 ? $" preview={device.PreviewStatus}" : "";
                Console.WriteLine($"[announce] {name} ({id}) @ {remoteEP.Address} battery={battery}% rssi={rssi}dBm{previewInfo}{(isNew ? " [NEW]" : "")}");

                if (isNew)
                {
                    LogEvent(id, "connect", $"ip={remoteEP.Address}");
                    // Auto request preview stream
                    await SendUdp(remoteEP, new
                    {
                        type = "request_preview",
                        port = device.PreviewPort,
                        resolution = "1080p",
                        fps = 30,
                        bitrate = 8_000_000
                    });
                    device.LastPreviewRequestTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    Console.WriteLine($"  → request_preview sent 1080p/30fps (server port {device.PreviewPort})");
                    device.PreviewActive = true;

                    // Abrir socket UDP para receber RTP de preview nesta porta e fazer relay local
                    try
                    {
                        var previewSocket = new UdpClient(device.PreviewPort);
                        device.PreviewSocket = previewSocket;
                        var capturedDevice = device;
                        var syncChan = Channel.CreateBounded<(byte[] buf, long forwardAt)>(
                            new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest });

                        // RECEIVE task: fast path — sniff SPS/PPS, enqueue with timed forward target
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                while (capturedDevice.PreviewActive)
                                {
                                    var r = await previewSocket.ReceiveAsync();
                                    capturedDevice.PacketsRecv++;
                                    var pktTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                    capturedDevice.LastSeen = pktTs;
                                    capturedDevice.LastPacketsRecvTs = pktTs;
                                    // Sniff H264 SPS/PPS from RTP payload (header = 12 bytes)
                                    // Handles: single NAL (type 7/8), STAP-A (type 24), AVCC codec config (type 0)
                                    if (r.Buffer.Length > 12)
                                    {
                                        var nalType = r.Buffer[12] & 0x1F;
                                        if (capturedDevice.PacketsRecv == 1)
                                            Console.WriteLine($"  [relay] {capturedDevice.Name}: primeiro RTP nalType={nalType} len={r.Buffer.Length}");
                                        if (nalType == 7 && capturedDevice.CachedSps == null)
                                        {
                                            capturedDevice.CachedSps = r.Buffer[12..];
                                            Console.WriteLine($"  [relay] {capturedDevice.Name}: SPS capturado (type7) {capturedDevice.CachedSps.Length}B");
                                        }
                                        else if (nalType == 8 && capturedDevice.CachedPps == null)
                                        {
                                            capturedDevice.CachedPps = r.Buffer[12..];
                                            Console.WriteLine($"  [relay] {capturedDevice.Name}: PPS capturado (type8) {capturedDevice.CachedPps.Length}B");
                                        }
                                        else if (nalType == 24 && r.Buffer.Length > 15)
                                        {
                                            // STAP-A: multiple NALUs packed in one RTP packet
                                            int pos = 13; // skip RTP (12) + STAP-A header (1)
                                            while (pos + 2 <= r.Buffer.Length)
                                            {
                                                int naluLen = (r.Buffer[pos] << 8) | r.Buffer[pos + 1];
                                                pos += 2;
                                                if (naluLen <= 0 || pos + naluLen > r.Buffer.Length) break;
                                                var inner = r.Buffer[pos] & 0x1F;
                                                if (inner == 7 && capturedDevice.CachedSps == null)
                                                {
                                                    capturedDevice.CachedSps = r.Buffer[pos..(pos + naluLen)];
                                                    Console.WriteLine($"  [relay] {capturedDevice.Name}: SPS capturado (STAP-A) {capturedDevice.CachedSps.Length}B");
                                                }
                                                else if (inner == 8 && capturedDevice.CachedPps == null)
                                                {
                                                    capturedDevice.CachedPps = r.Buffer[pos..(pos + naluLen)];
                                                    Console.WriteLine($"  [relay] {capturedDevice.Name}: PPS capturado (STAP-A) {capturedDevice.CachedPps.Length}B");
                                                }
                                                pos += naluLen;
                                            }
                                        }
                                        else if (nalType == 0 && r.Buffer.Length > 20)
                                        {
                                            // AVCC codec config: [4-byte SPS len][SPS NALU][4-byte PPS len][PPS NALU]
                                            // Some Samsung encoders skip Annex B start codes
                                            try
                                            {
                                                int p = 12;
                                                int n1Len = (r.Buffer[p]<<24)|(r.Buffer[p+1]<<16)|(r.Buffer[p+2]<<8)|r.Buffer[p+3];
                                                if (n1Len > 0 && n1Len < 500 && p + 4 + n1Len <= r.Buffer.Length)
                                                {
                                                    var n1 = r.Buffer[(p+4)..(p+4+n1Len)];
                                                    var t1 = n1[0] & 0x1F;
                                                    if (t1 == 7 && capturedDevice.CachedSps == null)
                                                    {
                                                        capturedDevice.CachedSps = n1;
                                                        Console.WriteLine($"  [relay] {capturedDevice.Name}: SPS capturado (AVCC) {n1.Length}B");
                                                    }
                                                    else if (t1 == 8 && capturedDevice.CachedPps == null)
                                                    {
                                                        capturedDevice.CachedPps = n1;
                                                        Console.WriteLine($"  [relay] {capturedDevice.Name}: PPS capturado (AVCC) {n1.Length}B");
                                                    }
                                                    p += 4 + n1Len;
                                                    if (p + 4 <= r.Buffer.Length)
                                                    {
                                                        int n2Len = (r.Buffer[p]<<24)|(r.Buffer[p+1]<<16)|(r.Buffer[p+2]<<8)|r.Buffer[p+3];
                                                        if (n2Len > 0 && n2Len < 500 && p + 4 + n2Len <= r.Buffer.Length)
                                                        {
                                                            var n2 = r.Buffer[(p+4)..(p+4+n2Len)];
                                                            var t2 = n2[0] & 0x1F;
                                                            if (t2 == 7 && capturedDevice.CachedSps == null)
                                                            {
                                                                capturedDevice.CachedSps = n2;
                                                                Console.WriteLine($"  [relay] {capturedDevice.Name}: SPS capturado (AVCC2) {n2.Length}B");
                                                            }
                                                            else if (t2 == 8 && capturedDevice.CachedPps == null)
                                                            {
                                                                capturedDevice.CachedPps = n2;
                                                                Console.WriteLine($"  [relay] {capturedDevice.Name}: PPS capturado (AVCC2) {n2.Length}B");
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                            catch { }
                                        }
                                        // Cache IDR frame para injeção imediata ao trocar câmera (elimina freeze)
                                        if (nalType == 5) // single NAL IDR
                                        {
                                            capturedDevice.CachedIdrPackets = new List<byte[]> { r.Buffer.ToArray() };
                                        }
                                        else if (nalType == 28 && r.Buffer.Length > 13) // FU-A fragmentado
                                        {
                                            var fuHdr = r.Buffer[13];
                                            if ((fuHdr & 0x1F) == 5) // inner NAL type = IDR
                                            {
                                                if ((fuHdr & 0x80) != 0) // start bit
                                                    capturedDevice.IdrAccumulator = new List<byte[]>();
                                                capturedDevice.IdrAccumulator.Add(r.Buffer.ToArray());
                                                if ((fuHdr & 0x40) != 0 && capturedDevice.IdrAccumulator.Count > 0) // end bit
                                                    capturedDevice.CachedIdrPackets = new List<byte[]>(capturedDevice.IdrAccumulator);
                                            }
                                        }
                                    }
                                    var buf = r.Buffer.ToArray();
                                    var holdMs = syncEnabled ? capturedDevice.SyncHoldMs : 0;
                                    var forwardAt = pktTs + holdMs;
                                    await syncChan.Writer.WriteAsync((buf, forwardAt));
                                }
                            }
                            catch { }
                            finally { syncChan.Writer.TryComplete(); }
                        });

                        // DISPATCH task: waits until forwardAt then sends — equalises arrival at OBS
                        _ = Task.Run(async () =>
                        {
                            var relayEP = new IPEndPoint(IPAddress.Loopback, capturedDevice.RelayPort);
                            var mjpegEP = new IPEndPoint(IPAddress.Loopback, capturedDevice.MjpegRelayPort);
                            var relaySocket = new UdpClient();
                            try
                            {
                                await foreach (var (buf, forwardAt) in syncChan.Reader.ReadAllAsync())
                                {
                                    var delay = (int)(forwardAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                                    if (delay > 1) await Task.Delay(delay);
                                    // Relay individual (para preview no dashboard)
                                    try { await relaySocket.SendAsync(buf, buf.Length, relayEP); } catch { }
                                    // MJPEG relay: sempre envia para a porta MJPEG do device
                                    try { await relaySocket.SendAsync(buf, buf.Length, mjpegEP); } catch { }
                                    // Program MPEG-TS relay é gerenciado pelo FFmpeg via ManageProgramMpegts()
                                }
                            }
                            catch { }
                            finally { relaySocket.Close(); }
                        });
                        Console.WriteLine($"  → preview ingress porta {device.PreviewPort} → relay:{device.RelayPort} · programa:{ProgramPort}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"  ⚠ não foi possível abrir porta {device.PreviewPort}: {ex.Message}");
                    }

                    // Auto clock-sync in background
                    _ = Task.Run(async () => await StartClockSync(device));

                    // Start MJPEG relay for desktop tiles
                    StartDeviceMjpeg(device);

                    // Auto-program: device already streaming when server (re)starts — no status_update transition fires
                    if ((device.PreviewStatus is "streaming" or "camera_streaming") && !devices.Values.Any(d => d.TallyState == "program"))
                    {
                        device.TallyState = "program";
                        await SendUdp(device.EndPoint, new { type = "tally", state = "program" });
                        await SendUdp(device.EndPoint, new { type = "force_idr" });
                        ManageProgramMpegts();
                        await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "tally_update", device_id = device.Id, state = "program" }));
                        Console.WriteLine($"  [auto-program] {device.Name} (from announce, already streaming)");
                    }
                }
                else
                {
                    // Retry request_preview if device is known but preview never reached "streaming"
                    // — handles the case where the first unicast was lost (common on some routers)
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var idle = device.PreviewStatus is "" or "idle" or "stopped" or "error";
                    var retryDue = (now - device.LastPreviewRequestTs) > 8_000;
                    if (idle && retryDue && device.PreviewActive)
                    {
                        device.LastPreviewRequestTs = now;
                        await SendUdp(remoteEP, new
                        {
                            type = "request_preview",
                            port = device.PreviewPort,
                            resolution = "1080p",
                            fps = 30,
                            bitrate = 8_000_000
                        });
                        Console.WriteLine($"  → request_preview RETRY 1080p/30fps → {device.Name} (status was '{device.PreviewStatus}')");
                    }
                }

                // Notify WebSocket clients
                await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "device_update", device = DeviceSnapshot(device) }));
            }
            else if (type == "probe")
            {
                Console.WriteLine($"[probe] from {remoteEP}");
                await SendUdp(remoteEP, new { type = "probe_response", server_id = "multicam-server", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            }
            else if (type == "probe_response")
            {
                Console.WriteLine($"[probe_response] from {remoteEP}");
            }
            else if (type == "time_response")
            {
                var nonce = root.TryGetProperty("nonce", out var n) ? n.GetString() : null;
                var t1 = root.TryGetProperty("t1", out var t1v) ? t1v.GetInt64() : 0L;
                var t2 = root.TryGetProperty("t2", out var t2v) ? t2v.GetInt64() : t1;
                var t3 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (nonce != null && pendingTimeRequests.TryRemove(nonce, out var t0))
                {
                    var rtt = t3 - t0;
                    var offset = ((t1 - t0) + (t2 - t3)) / 2.0;
                    var device = devices.Values.FirstOrDefault(d => d.EndPoint?.Address.Equals(remoteEP.Address) == true);
                    if (device != null)
                    {
                        device.Offsets.Add(offset);
                        if (device.Offsets.Count > 10) device.Offsets.RemoveAt(0);
                        device.Offset = device.Offsets.Average();
                        device.RttMs = rtt;
                        RecalcSyncHolds();
                        Console.WriteLine($"[clock-sync] {device.Name} offset={device.Offset:F1}ms rtt={rtt}ms hold={device.SyncHoldMs}ms (samples={device.Offsets.Count})");
                    }
                }
            }
            else if (type == "rtp_telemetry")
            {
                var deviceId = root.TryGetProperty("device_id", out var dv) ? dv.GetString() : null;
                var seq = root.TryGetProperty("seq", out var s) ? s.GetInt32() : -1;
                var sendTs = root.TryGetProperty("send_ts", out var st) ? st.GetInt64() : 0L;
                var arrival = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                if (deviceId != null && devices.TryGetValue(deviceId, out var dev))
                {
                    dev.PacketsRecv++;
                    if (dev.LastSeqTelemetry > 0)
                    {
                        var expected = (seq - dev.LastSeqTelemetry + 65536) % 65536;
                        if (expected > 1) dev.PacketsLost += expected - 1;
                    }
                    if (dev.LastTelemetryArrivalTs > 0 && dev.LastTelemetrySendTs > 0)
                    {
                        var D = (arrival - sendTs) - (dev.LastTelemetryArrivalTs - dev.LastTelemetrySendTs);
                        dev.JitterMs += (Math.Abs(D) - dev.JitterMs) / 16.0;
                    }
                    dev.LastSeqTelemetry = seq;
                    dev.LastTelemetrySendTs = sendTs;
                    dev.LastTelemetryArrivalTs = arrival;
                }
                else if (deviceId != null)
                {
                    devices.TryAdd(deviceId, new DeviceInfo { Id = deviceId, Name = deviceId, EndPoint = remoteEP, LastSeen = arrival, PreviewPort = AllocPreviewPort() });
                }
            }
            else if (type == "status_update")
            {
                var deviceId = root.TryGetProperty("device_id", out var dv) ? dv.GetString() : null;
                if (deviceId != null && devices.TryGetValue(deviceId, out var dev))
                {
                    if (root.TryGetProperty("battery", out var b)) dev.Battery = b.GetInt32();
                    if (root.TryGetProperty("temperature", out var t)) dev.Temperature = t.GetDouble();
                    if (root.TryGetProperty("wifi_rssi", out var r)) dev.WifiRssi = r.GetInt32();
                    if (root.TryGetProperty("preview_status", out var ps))
                    {
                        var newStatus = ps.GetString() ?? "";
                        if (newStatus != dev.PreviewStatus)
                        {
                            dev.PreviewStatus = newStatus;
                            Console.WriteLine($"  [preview] {dev.Name} → {newStatus}" + (root.TryGetProperty("preview_error", out var pe2) ? $" ({pe2.GetString()})" : ""));
                            // Auto-program: se nenhuma câmera está no ar, coloca a primeira que entra em streaming
                            if ((newStatus is "streaming" or "camera_streaming") && !devices.Values.Any(d => d.TallyState == "program"))
                            {
                                dev.TallyState = "program";
                                await SendUdp(dev.EndPoint, new { type = "tally", state = "program" });
                                await SendUdp(dev.EndPoint, new { type = "force_idr" });
                                ManageProgramMpegts();
                                await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "tally_update", device_id = dev.Id, state = "program" }));
                                Console.WriteLine($"  [auto-program] {dev.Name}");
                            }
                            // Reiniciar MJPEG FFmpeg quando câmera começa a transmitir (garante que IDR/SPS já estão disponíveis)
                            if (newStatus is "streaming" or "camera_streaming")
                            {
                                if (dev.MjpegFfmpegProc == null || dev.MjpegFfmpegProc.HasExited)
                                {
                                    Console.WriteLine($"  [mjpeg] {dev.Name}: reiniciando FFmpeg (status={newStatus})");
                                    StartDeviceMjpeg(dev);
                                }
                            }
                        }
                    }
                    if (root.TryGetProperty("preview_error", out var pe)) dev.PreviewError = pe.GetString() ?? "";
                    dev.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "device_update", device = DeviceSnapshot(dev) }));
                }
            }
            else if (type == "request_program")
            {
                // Dispositivo pediu para ir ao ar (botão "IR AO VIVO" no app)
                var devId = root.TryGetProperty("device_id", out var dv) ? dv.GetString() : null;
                if (devId != null && devices.TryGetValue(devId, out var reqDev) && reqDev.EndPoint != null)
                {
                    // Rebaixa câmera atual de program para preview
                    foreach (var d in devices.Values)
                    {
                        if (d.TallyState == "program" && d.Id != devId && d.EndPoint != null)
                        {
                            d.TallyState = "preview";
                            await SendUdp(d.EndPoint, new { type = "tally", state = "preview" });
                            await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "tally_update", device_id = d.Id, state = "preview" }));
                        }
                    }
                    reqDev.TallyState = "program";
                    await SendUdp(reqDev.EndPoint, new { type = "tally", state = "program" });
                    await SendUdp(reqDev.EndPoint, new { type = "force_idr" });
                    ManageProgramMpegts();
                    await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "tally_update", device_id = reqDev.Id, state = "program" }));
                    Console.WriteLine($"[program] {reqDev.Name}: foi ao ar via botão do dispositivo");
                }
            }
            else if (type == "release_program")
            {
                // Dispositivo pediu para sair do ar (botão "SAIR DO AR" no app)
                var devId = root.TryGetProperty("device_id", out var dv) ? dv.GetString() : null;
                if (devId != null && devices.TryGetValue(devId, out var relDev) && relDev.TallyState == "program" && relDev.EndPoint != null)
                {
                    relDev.TallyState = "preview";
                    await SendUdp(relDev.EndPoint, new { type = "tally", state = "preview" });
                    ManageProgramMpegts();
                    await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "tally_update", device_id = relDev.Id, state = "preview" }));
                    Console.WriteLine($"[program] {relDev.Name}: saiu do ar via botão do dispositivo");
                }
            }
            else
            {
                Console.WriteLine($"[udp] type={type} from {remoteEP}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("UDP receive error: " + ex.Message);
        }
    }
});

// ─── Heartbeat timeout (remove stale devices every 5s) ────────────────────────
_ = Task.Run(async () =>
{
    while (true)
    {
        await Task.Delay(5000);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Stale-stream detection: if device claims to be streaming but no packets for 15s, restart encoder
        foreach (var kv in devices)
        {
            var dev = kv.Value;
            if (!dev.PreviewActive || dev.EndPoint == null) continue;
            if (dev.PreviewStatus is not ("streaming" or "camera_streaming")) continue;
            var lastPkt = dev.LastPacketsRecvTs > 0 ? dev.LastPacketsRecvTs : dev.LastPreviewRequestTs;
            if (lastPkt == 0 || (now - lastPkt) <= 15_000) continue;

            Console.WriteLine($"[stale] {dev.Name}: sem pacotes há {(now - lastPkt)/1000}s — reiniciando encoder");
            dev.LastPacketsRecvTs = now;         // reset para evitar loop de restart
            dev.LastPreviewRequestTs = now;
            dev.CachedSps = null;               // força MJPEG a esperar novo codec config
            dev.CachedPps = null;
            StartDeviceMjpeg(dev);              // mata FFmpeg atual e reinicia loop

            var capturedDev = dev;
            _ = Task.Run(async () =>
            {
                await SendUdp(capturedDev.EndPoint!, new { type = "stop_preview" });
                await Task.Delay(2000);
                if (capturedDev.PreviewActive)
                {
                    await SendUdp(capturedDev.EndPoint!, new { type = "request_preview", port = capturedDev.PreviewPort, resolution = "1080p", fps = 30, bitrate = 8_000_000 });
                    Console.WriteLine($"  → request_preview (stale restart) → {capturedDev.Name}");
                }
            });
        }

        // Bitrate adaptativo: ajusta encoder conforme qualidade do sinal WiFi
        foreach (var kv in devices)
        {
            var dev = kv.Value;
            if (!dev.PreviewActive || dev.EndPoint == null) continue;
            if (dev.PreviewStatus is not ("streaming" or "camera_streaming")) continue;
            int targetBitrate = dev.WifiRssi >= -65 ? 8_000_000 :
                                dev.WifiRssi >= -75 ? 4_000_000 :
                                dev.WifiRssi < -75 && dev.WifiRssi != 0 ? 2_000_000 : 8_000_000;
            if (targetBitrate != dev.CurrentBitrate)
            {
                dev.CurrentBitrate = targetBitrate;
                await SendUdp(dev.EndPoint, new { type = "set_bitrate", bitrate = targetBitrate });
                Console.WriteLine($"[bitrate] {dev.Name}: RSSI={dev.WifiRssi}dBm → {targetBitrate / 1_000_000}Mbps");
            }
        }

        foreach (var kv in devices)
        {
            if (now - kv.Value.LastSeen > 30_000)
            {
                if (devices.TryRemove(kv.Key, out var removed))
                {
                    removed.PreviewActive = false;
                    removed.PreviewSocket?.Close();
                    removed.PreviewSocket = null;
                    try { removed.MjpegFfmpegProc?.Kill(true); } catch { }
                    removed.MjpegFfmpegProc = null;
                    Console.WriteLine($"[timeout] {removed.Name} ({removed.Id}) removed — no heartbeat for 30s");
                    LogEvent(removed.Id, "disconnect", "timeout");
                    if (removed.TallyState == "program")
                    {
                        var next = devices.Values.FirstOrDefault(d =>
                            d.PreviewStatus is "streaming" or "camera_streaming" && d.PreviewActive);
                        if (next != null)
                        {
                            next.TallyState = "program";
                            await SendUdp(next.EndPoint!, new { type = "tally", state = "program" });
                            await SendUdp(next.EndPoint!, new { type = "force_idr" });
                            Console.WriteLine($"[failover] {removed.Name} caiu → {next.Name} assumiu o programa");
                            await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "tally_update", device_id = next.Id, state = "program" }));
                        }
                    }
                    ManageProgramMpegts();
                    await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "device_removed", device_id = removed.Id }));
                }
            }
        }
    }
});

// ─── Periodic clock-sync (re-sync every 60s for all known devices) ────────────
_ = Task.Run(async () =>
{
    while (true)
    {
        await Task.Delay(60_000);
        foreach (var dev in devices.Values)
        {
            _ = Task.Run(async () => await StartClockSync(dev, 3));
        }
    }
});

// ─── HTTP / WebSocket server ──────────────────────────────────────────────────
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:8080");
var app = builder.Build();
app.UseWebSockets();

// ── Sync ──
app.MapGet("/api/sync", () =>
{
    var maxOneWay = devices.IsEmpty ? 0.0 : devices.Values.Max(d => d.RttMs / 2.0);
    return new
    {
        enabled = syncEnabled,
        jitter_margin_ms = syncJitterMarginMs,
        effective_buffer_ms = syncEnabled ? (int)(maxOneWay + syncJitterMarginMs) : 0,
        devices = devices.Values.Select(d => new
        {
            d.Id, d.Name,
            rtt_ms = d.RttMs,
            one_way_ms = Math.Round(d.RttMs / 2.0, 1),
            clock_offset_ms = Math.Round(d.Offset, 1),
            sync_hold_ms = syncEnabled ? d.SyncHoldMs : 0
        })
    };
});

app.MapPost("/api/sync", async (HttpContext ctx) =>
{
    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
    var root = doc.RootElement;
    if (root.TryGetProperty("enabled", out var en)) syncEnabled = en.GetBoolean();
    if (root.TryGetProperty("jitter_margin_ms", out var jm)) syncJitterMarginMs = jm.GetInt32();
    RecalcSyncHolds();
    Console.WriteLine($"[sync] enabled={syncEnabled} margin={syncJitterMarginMs}ms");
    return Results.Ok(new { status = "ok", enabled = syncEnabled, jitter_margin_ms = syncJitterMarginMs });
});

// ── Devices ──
app.MapGet("/api/devices", () => devices.Values.Select(DeviceSnapshot));
app.MapGet("/api/devices/telemetry", () => devices.Values.Select(d => new
{
    d.Id, d.Name,
    d.PacketsRecv, d.PacketsLost, jitter_ms = Math.Round(d.JitterMs, 2), rtt_ms = d.RttMs
}));

// ── Device control ──
app.MapPost("/api/devices/{id}/restart_preview", async (string id) =>
{
    if (!devices.TryGetValue(id, out var dev) || dev.EndPoint == null)
        return Results.NotFound(new { error = "device not found" });
    dev.CachedSps = null;
    dev.CachedPps = null;
    dev.LastPacketsRecvTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    dev.LastPreviewRequestTs = dev.LastPacketsRecvTs;
    StartDeviceMjpeg(dev);
    _ = Task.Run(async () =>
    {
        await SendUdp(dev.EndPoint!, new { type = "stop_preview" });
        await Task.Delay(2000);
        if (dev.PreviewActive)
        {
            await SendUdp(dev.EndPoint!, new { type = "request_preview", port = dev.PreviewPort, resolution = "1080p", fps = 30, bitrate = 8_000_000 });
            Console.WriteLine($"  → request_preview (manual restart) → {dev.Name}");
        }
    });
    Console.WriteLine($"[restart_preview] {dev.Name} — manual trigger");
    return Results.Ok(new { status = "restart_triggered", device = dev.Name });
});

// ── Tally ──
app.MapPost("/api/tally", async (HttpContext ctx) =>
{
    try
    {
    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
    var root = doc.RootElement;
    var deviceId = root.TryGetProperty("device_id", out var dv) ? dv.GetString() : null;
    var state = root.TryGetProperty("state", out var sv) ? sv.GetString() ?? "inactive" : "inactive";

    var payload = JsonSerializer.Serialize(new { type = "tally", state });

    if (deviceId != null && devices.TryGetValue(deviceId, out var device))
    {
        device.TallyState = state;
        await SendUdp(device.EndPoint, new { type = "tally", state });
        if (state == "program") await SendUdp(device.EndPoint, new { type = "force_idr" });
        ManageProgramMpegts();
        await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "tally_update", device_id = deviceId, state }));
        LogEvent(deviceId, "tally", state);
        return Results.Ok(new { sent = true, device_id = deviceId, state });
    }

    // broadcast to all
    var bytes = Encoding.UTF8.GetBytes(payload);
    await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
    foreach (var dev in devices.Values) dev.TallyState = state;
    ManageProgramMpegts();
    return Results.Ok(new { sent = true, broadcast = true, state });
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[tally] error: {ex.Message}");
        return Results.StatusCode(500);
    }
});

// ── Sessions ──
app.MapGet("/api/sessions", () =>
{
    var list = new List<object>();
    try
    {
        using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={recordingsDb}");
        cn.Open();
        var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT session_id, started_at, ended_at FROM sessions ORDER BY started_at DESC LIMIT 50";
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read())
            list.Add(new { session_id = rdr.GetString(0), started_at = rdr.GetInt64(1), ended_at = rdr.IsDBNull(2) ? (long?)null : rdr.GetInt64(2) });
    }
    catch { }
    return Results.Ok(list);
});

app.MapPost("/api/sessions", () =>
{
    var id = Guid.NewGuid().ToString("N")[..12];
    var token = Guid.NewGuid().ToString("N");
    var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    sessions[id] = new SessionInfo(id, token, startedAt);
    try
    {
        using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={recordingsDb}");
        cn.Open();
        var cmd = cn.CreateCommand();
        cmd.CommandText = "INSERT INTO sessions (session_id, started_at, session_token) VALUES ($id, $ts, $tk)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$ts", startedAt);
        cmd.Parameters.AddWithValue("$tk", token);
        cmd.ExecuteNonQuery();
    }
    catch { }
    LogEvent("server", "session_created", id);
    return Results.Ok(new { session_id = id, token, started_at = startedAt });
});

// ── Stream control ──
app.MapPost("/api/stream/request", async (HttpContext ctx) =>
{
    try
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = doc.RootElement;
        var deviceId = root.TryGetProperty("device_id", out var dv) ? dv.GetString() : null;
        var port = root.GetProperty("port").GetInt32();
        var resolution = root.TryGetProperty("resolution", out var r) ? r.GetString() : "720p";
        var fps = root.TryGetProperty("fps", out var f) ? f.GetInt32() : 30;
        var bitrate = root.TryGetProperty("bitrate", out var bv) ? bv.GetInt32() : 2_000_000;

        var msg = new { type = "request_stream", stream_id = Guid.NewGuid().ToString("N"), resolution, fps, bitrate, transport = "udp", port };
        if (deviceId != null && devices.TryGetValue(deviceId, out var device))
        {
            await SendUdp(device.EndPoint, msg);
            return Results.Ok(new { sent = true, device = deviceId });
        }
        var msgBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg));
        await udp.SendAsync(msgBytes, msgBytes.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
        return Results.Ok(new { sent = true, broadcast = true });
    }
    catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
});

// ── Commands ──
app.MapPost("/api/commands", async (HttpContext ctx) =>
{
    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
    var root = doc.RootElement;
    var bytes = Encoding.UTF8.GetBytes(root.GetRawText());
    await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
    await BroadcastToWsClients(root.GetRawText());
    return Results.Ok(new { sent = true });
});

// ── Recording ──
app.MapPost("/api/record/start", async (HttpContext ctx) =>
{
    try
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        return StartRecording(doc.RootElement);
    }
    catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
});

app.MapPost("/api/record/stop", async (HttpContext ctx) =>
{
    try
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        return StopRecording(doc.RootElement);
    }
    catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
});

app.MapGet("/api/recordings", () =>
{
    var list = new List<object>();
    try
    {
        using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={recordingsDb}");
        cn.Open();
        var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT id, stream_id, file_path, start_ts, end_ts, device_id FROM recordings ORDER BY start_ts DESC";
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read())
            list.Add(new { id = rdr.GetString(0), stream_id = rdr.GetString(1), file_path = rdr.GetString(2), start_ts = rdr.IsDBNull(3) ? (long?)null : rdr.GetInt64(3), end_ts = rdr.IsDBNull(4) ? (long?)null : rdr.GetInt64(4), device_id = rdr.IsDBNull(5) ? null : rdr.GetString(5) });
    }
    catch { }
    return Results.Ok(list);
});

app.MapGet("/api/recordings/{id}/download", (string id) =>
{
    try
    {
        using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={recordingsDb}");
        cn.Open();
        var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT file_path FROM recordings WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        var fp = cmd.ExecuteScalar() as string;
        if (fp == null || !File.Exists(fp)) return Results.NotFound();
        return Results.File(File.ReadAllBytes(fp), "video/mp4", Path.GetFileName(fp));
    }
    catch { return Results.StatusCode(500); }
});

app.MapGet("/api/health", () => Results.Ok(new { status = "ok", devices = devices.Count, sessions = sessions.Count }));

// Serve latest Android APK for wireless install (browse to http://<server>:8080/apk from phone)
app.MapGet("/apk", () =>
{
    var apkPath = Path.Combine(AppContext.BaseDirectory, "multicam-debug.apk");
    if (!File.Exists(apkPath)) apkPath = @"C:\Users\Lenovo\Desktop\multicam-debug.apk";
    return File.Exists(apkPath)
        ? Results.File(apkPath, "application/vnd.android.package-archive", "multicam-debug.apk")
        : Results.NotFound("APK not found — build first");
});

// ── Stream MJPEG para o navegador via FFmpeg (porta 7001, separada do OBS) ──
app.MapGet("/live-stream", async (HttpContext ctx) =>
{
    const string Boundary = "multicam";
    ctx.Response.ContentType = $"multipart/x-mixed-replace; boundary={Boundary}";

    using var proc = new Process
    {
        StartInfo = new ProcessStartInfo(ffmpegExe,
            $"-y -fflags +discardcorrupt+nobuffer -flags low_delay " +
            $"-analyzeduration 200000 -probesize 200000 " +
            $"-i udp://@127.0.0.1:{LivePreviewPort} " +
            $"-vf fps=8,scale=640:360 -c:v mjpeg -q:v 8 -an -f image2pipe -")
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute  = false,
            CreateNoWindow   = true
        }
    };

    try { proc.Start(); }
    catch { ctx.Response.StatusCode = 503; return; }

    Console.WriteLine($"[live-stream] client {ctx.Connection.RemoteIpAddress} — FFmpeg started");

    var partHeader = System.Text.Encoding.ASCII.GetBytes($"--{Boundary}\r\nContent-Type: image/jpeg\r\n\r\n");
    var partFooter = System.Text.Encoding.ASCII.GetBytes("\r\n");
    var readBuf    = new byte[1 << 16];
    var carry      = new MemoryStream();

    try
    {
        var stream = proc.StandardOutput.BaseStream;
        while (!ctx.RequestAborted.IsCancellationRequested)
        {
            int n = await stream.ReadAsync(readBuf, ctx.RequestAborted);
            if (n == 0) break;
            carry.Write(readBuf, 0, n);

            var data     = carry.ToArray();
            int consumed = 0;
            int pos      = 0;

            while (pos < data.Length - 1)
            {
                if (!(data[pos] == 0xFF && data[pos + 1] == 0xD8)) { pos++; continue; }
                int jStart = pos;
                int jEnd   = -1;
                for (int k = jStart + 2; k < data.Length - 1; k++)
                    if (data[k] == 0xFF && data[k + 1] == 0xD9) { jEnd = k + 1; break; }
                if (jEnd < 0) break;

                await ctx.Response.Body.WriteAsync(partHeader,                        ctx.RequestAborted);
                await ctx.Response.Body.WriteAsync(data.AsMemory(jStart, jEnd - jStart + 1), ctx.RequestAborted);
                await ctx.Response.Body.WriteAsync(partFooter,                        ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

                consumed = jEnd + 1;
                pos      = consumed;
            }

            carry = new MemoryStream();
            if (consumed < data.Length) carry.Write(data, consumed, data.Length - consumed);
        }
    }
    catch (OperationCanceledException) { }
    catch (Exception ex) { Console.WriteLine($"[live-stream] {ex.Message}"); }
    finally
    {
        try { proc.Kill(true); } catch { }
        Console.WriteLine("[live-stream] client disconnected, FFmpeg stopped");
    }
});

// ── Preview ao vivo no navegador ──
app.MapGet("/live", (HttpContext ctx) =>
{
    var html = @"<!DOCTYPE html>
<html lang=""pt-BR""><head>
<meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>MultiCam - Ao Vivo</title>
<style>
*{margin:0;padding:0;box-sizing:border-box}
body{background:#0D1B2A;color:#E8E8E8;font-family:Segoe UI,sans-serif;display:flex;flex-direction:column;height:100vh;overflow:hidden}
header{background:#0A1520;padding:8px 16px;border-bottom:1px solid #1A2A3A;display:flex;align-items:center;gap:10px;flex-shrink:0}
h1{font-size:14px;font-weight:600}
#pgm{color:#FF6666;font-size:11px;margin-left:auto}
#status{font-size:11px;color:#555}
#cam-bar{background:#060F1A;padding:6px 12px;display:flex;gap:6px;flex-wrap:wrap;flex-shrink:0;border-bottom:1px solid #1A2A3A;min-height:36px;align-items:center}
#cam-bar span{font-size:10px;color:#444}
.cbtn{background:#0F2035;color:#AAA;border:1px solid #1A2A3A;padding:4px 12px;border-radius:4px;cursor:pointer;font-size:11px;font-family:inherit}
.cbtn:hover{background:#1A3050;color:#E8E8E8}
.cbtn.live{background:#880000;color:#fff;border-color:#AA0000}
.frame{flex:1;display:flex;align-items:center;justify-content:center;background:#050C14;min-height:0}
img#stream{max-width:100%;max-height:100%;object-fit:contain}
#ph{text-align:center;opacity:.35;padding:20px}
#ph p{margin-top:10px;font-size:12px}
</style></head>
<body>
<header>
  <span style=""width:16px;height:16px;border-radius:50%;background:#1976D2;display:inline-block""></span>
  <h1>MultiCam Studio</h1>
  <span id=""pgm"">Nenhuma câmera selecionada</span>
  <span id=""status"">Conectando...</span>
</header>
<div id=""cam-bar""><span>Selecione uma câmera:</span></div>
<div class=""frame"">
  <img id=""stream"" src=""/live-stream"" alt="""" style=""display:none"">
  <div id=""ph"">
    <svg width=""72"" height=""72"" viewBox=""0 0 24 24"" fill=""#333""><path d=""M17 10.5V7c0-.55-.45-1-1-1H4c-.55 0-1 .45-1 1v10c0 .55.45 1 1 1h12c.55 0 1-.45 1-1v-3.5l4 4v-11l-4 4z""/></svg>
    <p>Selecione uma câmera acima para ir ao vivo</p>
  </div>
</div>
<script>
var img=document.getElementById('stream');
var ph=document.getElementById('ph');
var st=document.getElementById('status');
var bar=document.getElementById('cam-bar');

img.onload=function(){st.textContent='Ao vivo';ph.style.display='none';img.style.display='block';};
img.onerror=function(){setTimeout(function(){img.src='/live-stream?t='+Date.now();},2000);};

function cut(id,allIds){
  allIds.forEach(function(did){
    fetch('/api/tally',{method:'POST',headers:{'Content-Type':'application/json'},
      body:JSON.stringify({state:did===id?'program':'inactive',device_id:did})});
  });
}

function refresh(){
  fetch('/api/devices').then(function(r){return r.json();}).then(function(devs){
    var pgm=devs.find(function(d){return d.tallyState==='program';});
    document.getElementById('pgm').textContent=pgm?'● '+pgm.name+' ao vivo':'Nenhuma câmera selecionada';
    bar.innerHTML='<span style=""font-size:10px;color:#555"">Câmeras:</span>';
    var ids=devs.map(function(d){return d.id;});
    devs.forEach(function(d){
      var b=document.createElement('button');
      var rssi=d.wifiRssi||0;
      var sig=rssi===0?'—':rssi>-65?'●':rssi>-75?'◑':'○';
      var sigColor=rssi===0?'#666':rssi>-65?'#4caf50':rssi>-75?'#ff9800':'#f44336';
      b.className='cbtn'+(d.tallyState==='program'?' live':'');
      b.innerHTML=(d.tallyState==='program'?'🔴 ':'📷 ')+d.name+' <span style=""color:'+sigColor+';font-size:9px"">'+sig+'</span>';
      b.title='Bateria: '+(d.battery||0)+'% | RSSI: '+(rssi?rssi+' dBm':'—');
      b.onclick=function(){cut(d.id,ids);};
      bar.appendChild(b);
    });
    if(devs.length===0) bar.innerHTML+='<span style=""color:#888;font-size:10px"">Nenhuma câmera conectada — abra o app no celular</span>';
  }).catch(function(){});
}
refresh();
setInterval(refresh,3000);

function connectWs(){
  var ws=new WebSocket('ws://'+location.host+'/ws/control');
  ws.onmessage=function(e){
    try{
      var msg=JSON.parse(e.data);
      if(msg.type==='tally_update'||msg.type==='device_update'||msg.type==='device_removed'||msg.type==='devices_list')
        refresh();
    }catch(ex){}
  };
  ws.onclose=function(){setTimeout(connectWs,2000);};
  ws.onerror=function(){ws.close();};
}
connectWs();
</script>
</body></html>";
    return Results.Content(html, "text/html; charset=utf-8");
});

// ── Preview relay info + SDP para OBS ──
app.MapGet("/api/preview/{id}/sdp", (string id) =>
{
    if (!devices.TryGetValue(id, out var dev))
        return Results.NotFound(new { error = "device not found" });
    var sdp = string.Join("\r\n", new[]
    {
        "v=0",
        "o=- 0 0 IN IP4 127.0.0.1",
        $"s=MultiCam {dev.Name}",
        "c=IN IP4 127.0.0.1",
        "t=0 0",
        $"m=video {dev.RelayPort} RTP/AVP 96",
        "a=rtpmap:96 H264/90000",
        "a=fmtp:96 packetization-mode=1",
        ""
    });
    return Results.File(Encoding.UTF8.GetBytes(sdp), "application/sdp", $"cam_{dev.Name.Replace(" ", "_")}.sdp");
});

app.MapGet("/api/preview/{id}/obsurl", (string id) =>
{
    if (!devices.TryGetValue(id, out var dev))
        return Results.NotFound(new { error = "device not found" });
    return Results.Ok(new
    {
        device_id = dev.Id,
        name = dev.Name,
        udp_url = $"udp://@127.0.0.1:{dev.RelayPort}",
        relay_port = dev.RelayPort,
        preview_port = dev.PreviewPort,
        status = dev.PreviewStatus
    });
});

// ── Saída de programa (único link para o OBS) ──
app.MapGet("/api/program/obsurl", () => Results.Ok(new
{
    url  = $"udp://@127.0.0.1:{ProgramPort}",
    port = ProgramPort,
    hint = "Configure no OBS como: Media Source → Input → cole a URL"
}));

app.MapGet("/api/program/sdp", () =>
{
    var sdp = string.Join("\r\n", new[]
    {
        "v=0", "o=- 0 0 IN IP4 127.0.0.1",
        "s=MultiCam Studio — Programa",
        "c=IN IP4 127.0.0.1", "t=0 0",
        $"m=video {ProgramPort} RTP/AVP 96",
        "a=rtpmap:96 H264/90000",
        "a=fmtp:96 packetization-mode=1", ""
    });
    return Results.File(Encoding.UTF8.GetBytes(sdp), "application/sdp", "multicam_programa.sdp");
});

app.MapGet("/api/events", () =>
{
    var list = new List<object>();
    try
    {
        using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={recordingsDb}");
        cn.Open();
        var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT ts, device_id, type, payload FROM events ORDER BY ts DESC LIMIT 200";
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read())
            list.Add(new { ts = rdr.GetInt64(0), device_id = rdr.GetString(1), type = rdr.GetString(2), payload = rdr.GetString(3) });
    }
    catch { }
    return Results.Ok(list);
});

// ── WebSocket control hub ──
app.Map("/ws/control", async (HttpContext context) =>
{
    if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
    var ws = await context.WebSockets.AcceptWebSocketAsync();
    lock (wsClientLock) wsClients.Add(ws);
    Console.WriteLine($"[ws] client connected ({wsClients.Count} total)");

    // Send current device list on connect
    var snapshot = JsonSerializer.Serialize(new { type = "devices_list", devices = devices.Values.Select(DeviceSnapshot) });
    await ws.SendAsync(Encoding.UTF8.GetBytes(snapshot), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);

    var buffer = new byte[8192];
    try
    {
        while (ws.State == System.Net.WebSockets.WebSocketState.Open)
        {
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
            if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
            var msg = Encoding.UTF8.GetString(buffer, 0, result.Count);
            try
            {
                using var doc = JsonDocument.Parse(msg);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "command")
                {
                    // Forward command to all devices via UDP
                    var bytes = Encoding.UTF8.GetBytes(msg);
                    await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
                }
                else if (type == "tally")
                {
                    // Forward tally to device
                    var bytes = Encoding.UTF8.GetBytes(msg);
                    await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
                }
            }
            catch { }
        }
    }
    catch { }
    lock (wsClientLock) wsClients.Remove(ws);
    Console.WriteLine($"[ws] client disconnected ({wsClients.Count} remaining)");
});

// ── MJPEG stream por device (tiles do desktop) ──
app.MapGet("/preview/{id}/stream", async (string id, HttpContext ctx) =>
{
    if (!devices.TryGetValue(id, out var dev))
    {
        ctx.Response.StatusCode = 404;
        return;
    }

    const string Boundary = "multicam";
    ctx.Response.ContentType = $"multipart/x-mixed-replace; boundary={Boundary}";

    var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });

    lock (dev.JpegSubscriberLock)
        dev.JpegSubscribers.Add(channel.Writer);

    var partHeader = Encoding.ASCII.GetBytes($"--{Boundary}\r\nContent-Type: image/jpeg\r\n\r\n");
    var partFooter = Encoding.ASCII.GetBytes("\r\n");

    try
    {
        // Send latest frame immediately if available
        var latest = dev.LatestJpegFrame;
        if (latest != null)
        {
            await ctx.Response.Body.WriteAsync(partHeader, ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(latest, ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(partFooter, ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        }

        await foreach (var frame in channel.Reader.ReadAllAsync(ctx.RequestAborted))
        {
            await ctx.Response.Body.WriteAsync(partHeader, ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(frame, ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(partFooter, ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        }
    }
    catch (OperationCanceledException) { }
    catch (Exception ex) { Console.WriteLine($"[preview/stream] {id}: {ex.Message}"); }
    finally
    {
        lock (dev.JpegSubscriberLock)
            dev.JpegSubscribers.Remove(channel.Writer);
        channel.Writer.TryComplete();
    }
});

app.MapGet("/api/debug", () => new
{
    program_mpegts_running  = programMpegtsProc != null && !programMpegtsProc.HasExited,
    program_mpegts_relay    = programMpegtsRelayPort,
    devices = devices.Values.Select(d => new
    {
        d.Id, d.Name, d.PreviewStatus, d.TallyState,
        packets_recv    = d.PacketsRecv,
        mjpeg_running   = d.MjpegFfmpegProc != null && !d.MjpegFfmpegProc.HasExited,
        has_frame       = d.LatestJpegFrame != null,
        subscribers     = d.JpegSubscribers.Count,
        preview_port    = d.PreviewPort,
        relay_port      = d.RelayPort,
        mjpeg_port      = d.MjpegRelayPort,
    })
});

_ = app.RunAsync();
Console.WriteLine("HTTP/WebSocket server on http://0.0.0.0:8080");
Console.WriteLine("Endpoints: GET /api/devices, /api/sessions, /api/recordings, /api/health, /api/events");
Console.WriteLine("           POST /api/tally, /api/sessions, /api/commands, /api/stream/request, /api/record/start, /api/record/stop");
Console.WriteLine("           WS /ws/control");
Console.WriteLine();

// ─── Console REPL ────────────────────────────────────────────────────────────
while (true)
{
    Console.Write("> ");
    var line = Console.ReadLine()?.Trim();
    if (string.IsNullOrEmpty(line)) continue;
    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    var cmd = parts[0].ToLowerInvariant();

    if (cmd is "exit" or "quit") break;
    else if (cmd == "list")
    {
        if (!devices.Any()) { Console.WriteLine("No devices."); continue; }
        Console.WriteLine($"{"Name",-20} {"IP",-16} {"Battery",8} {"RSSI",6} {"Offset(ms)",11} {"Tally",-10} {"PreviewStatus",-16}");
        foreach (var d in devices.Values)
        {
            var pStatus = d.PreviewStatus.Length > 0 ? d.PreviewStatus : (d.PreviewActive ? "active" : "inactive");
            var pError = d.PreviewError.Length > 0 ? $" [{d.PreviewError}]" : "";
            Console.WriteLine($"{d.Name,-20} {d.EndPoint?.Address,-16} {d.Battery,8}% {d.WifiRssi,6}dBm {d.Offset,11:F1} {d.TallyState,-10} {pStatus}{pError}");
        }
    }
    else if (cmd == "probe")
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "probe", server_id = "multicam-server", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
        await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
        Console.WriteLine("Probe broadcast sent.");
    }
    else if (cmd == "time")
    {
        var target = parts.Length > 1 ? parts[1] : "broadcast";
        if (target == "broadcast")
        {
            foreach (var dev in devices.Values)
                _ = Task.Run(async () => await StartClockSync(dev, 3));
            Console.WriteLine($"Clock-sync started for {devices.Count} device(s).");
        }
        else if (devices.TryGetValue(target, out var dev))
        {
            _ = Task.Run(async () => await StartClockSync(dev, 5));
            Console.WriteLine($"Clock-sync started for {dev.Name}.");
        }
        else Console.WriteLine("Usage: time [device_id|broadcast]");
    }
    else if (cmd == "tally")
    {
        // tally <device_id|all> <program|preview|inactive>
        var target = parts.Length > 1 ? parts[1] : "all";
        var state = parts.Length > 2 ? parts[2] : "inactive";
        if (target == "all")
        {
            foreach (var dev in devices.Values)
            {
                dev.TallyState = state;
                await SendUdp(dev.EndPoint, new { type = "tally", state });
            }
            Console.WriteLine($"Tally '{state}' sent to all devices.");
        }
        else if (devices.TryGetValue(target, out var dev))
        {
            dev.TallyState = state;
            await SendUdp(dev.EndPoint, new { type = "tally", state });
            Console.WriteLine($"Tally '{state}' → {dev.Name}");
        }
        else Console.WriteLine("Usage: tally [device_id|all] [program|preview|inactive]");
    }
    else if (cmd == "session")
    {
        var sub = parts.Length > 1 ? parts[1] : "list";
        if (sub == "new")
        {
            var id = Guid.NewGuid().ToString("N")[..12];
            var token = Guid.NewGuid().ToString("N");
            sessions[id] = new SessionInfo(id, token, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Console.WriteLine($"Session created: id={id} token={token}");
        }
        else
        {
            Console.WriteLine("Active sessions:");
            foreach (var s in sessions.Values)
                Console.WriteLine($"  {s.Id} started={DateTimeOffset.FromUnixTimeMilliseconds(s.StartedAt):HH:mm:ss}");
        }
    }
    else if (cmd == "rec")
    {
        // rec start <device_id> <port> <file> | rec stop <stream_id>
        var sub = parts.Length > 1 ? parts[1] : "";
        if (sub == "stop" && parts.Length > 2)
        {
            var streamId = parts[2];
            if (recorders.TryGetValue(streamId, out var proc)) { proc.Kill(true); recorders.TryRemove(streamId, out _); Console.WriteLine($"Stopped {streamId}"); }
            else Console.WriteLine("Stream not found.");
        }
        else Console.WriteLine("Usage: rec stop <stream_id>  |  Use POST /api/record/start to start");
    }
    else
    {
        Console.WriteLine("Commands: list, probe, time [device_id|broadcast], tally [device_id|all] [program|preview|inactive], session [new|list], rec stop <id>, exit");
    }
}

// ─── Program MPEG-TS relay via FFmpeg (OBS porta 7000 + live-stream porta 7001) ─
void ManageProgramMpegts()
{
    try
    {
        var pgmDevice = devices.Values.FirstOrDefault(d => d.TallyState == "program");
        if (pgmDevice == null)
        {
            if (programMpegtsProc != null)
            {
                try { programMpegtsProc.Kill(true); } catch { }
                programMpegtsProc = null;
                try { srtForwarderProc?.Kill(true); } catch { }
                srtForwarderProc = null;
                programMpegtsRelayPort = 0;
                Console.WriteLine("[program-mpegts] stopped — no program device");
            }
            return;
        }

        if (programMpegtsRelayPort == pgmDevice.RelayPort && programMpegtsProc != null && !programMpegtsProc.HasExited)
            return;

        if (programMpegtsProc != null)
        {
            try { programMpegtsProc.Kill(true); } catch { }
            programMpegtsProc = null;
            try { srtForwarderProc?.Kill(true); } catch { }
            srtForwarderProc = null;
        }

        programMpegtsRelayPort = pgmDevice.RelayPort;

        // Increment version so any older loop recognises it is stale and exits
        var myLoopVersion = ++programMpegtsLoopVersion;

        // Start in background — waits for IDR before FFmpeg can decode
        _ = Task.Run(async () =>
        {
            var captured = pgmDevice;
            while (captured.TallyState == "program" && captured.PreviewActive && programMpegtsLoopVersion == myLoopVersion)
            {
                // Pausa para OS liberar a porta UDP do FFmpeg anterior
                await Task.Delay(300);
                if (programMpegtsLoopVersion != myLoopVersion) break;

                // Wait for SPS/PPS to be sniffed from relay (up to 8s) before writing SDP
                for (int w = 0; w < 80 && (captured.CachedSps == null || captured.CachedPps == null) && captured.PreviewActive; w++)
                    await Task.Delay(100);

                var spropLine = (captured.CachedSps != null && captured.CachedPps != null)
                    ? $"a=fmtp:96 packetization-mode=1;sprop-parameter-sets={Convert.ToBase64String(captured.CachedSps)},{Convert.ToBase64String(captured.CachedPps)}\r\n"
                    : "a=fmtp:96 packetization-mode=1\r\n";
                if (captured.CachedSps != null)
                    Console.WriteLine($"  [pgm] SPS/PPS cached — injetando sprop no SDP de {captured.Name}");

                var sdpPath = Path.Combine(Path.GetTempPath(), $"multicam_pgm_{captured.Id}.sdp");
                File.WriteAllText(sdpPath,
                    "v=0\r\n" +
                    "o=- 0 0 IN IP4 127.0.0.1\r\n" +
                    $"s=MultiCam Program {captured.Name}\r\n" +
                    "c=IN IP4 127.0.0.1\r\n" +
                    "t=0 0\r\n" +
                    $"m=video {captured.RelayPort} RTP/AVP 96\r\n" +
                    "a=rtpmap:96 H264/90000\r\n" +
                    spropLine);

                // Dois outputs independentes (sem tee — tee muxer tem bug com [] no Windows)
                // SRT forwarder lê de uma porta interna (7004) para não conflitar com o OBS na 7000
                var srtFeedArg = srtAvailable
                    ? $" -map 0:v -c:v copy -f mpegts \"udp://127.0.0.1:{SrtFeedPort}?pkt_size=1316\""
                    : "";
                var args = $"-y -protocol_whitelist file,udp,rtp " +
                           $"-fflags +nobuffer -flags low_delay " +
                           $"-analyzeduration 10000000 -probesize 2000000 " +
                           $"-i \"{sdpPath}\" " +
                           $"-map 0:v -c:v copy -f mpegts \"udp://127.0.0.1:{ProgramPort}?pkt_size=1316\" " +
                           $"-map 0:v -c:v copy -f mpegts \"udp://127.0.0.1:{LivePreviewPort}?pkt_size=1316\"" +
                           srtFeedArg;

                Process? proc = null;
                try { proc = Process.Start(new ProcessStartInfo(ffmpegExe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true }); }
                catch (Exception ex) { Console.WriteLine($"[program-mpegts] start failed: {ex.Message}"); await Task.Delay(3000); continue; }

                if (proc == null) { await Task.Delay(3000); continue; }

                programMpegtsProc = proc;
                Console.WriteLine($"[program-mpegts] started {captured.Name} relay:{captured.RelayPort} → OBS:{ProgramPort} live:{LivePreviewPort}");

                // SRT forwarder separado: lê UDP 7000 e repassa para SRT 7002 (sem conflito de whitelist)
                if (srtAvailable)
                {
                    try
                    {
                        try { srtForwarderProc?.Kill(true); } catch { }
                        // Lê da porta interna 7004 (não conflita com OBS que escuta 7000)
                        var srtArgs = $"-y -fflags +nobuffer -flags low_delay " +
                                      $"-i \"udp://@127.0.0.1:{SrtFeedPort}\" " +
                                      $"-map 0 -c copy -f mpegts " +
                                      $"\"srt://0.0.0.0:{SrtPort}?mode=listener&latency=200000\"";
                        srtForwarderProc = Process.Start(new ProcessStartInfo(ffmpegExe, srtArgs)
                            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true });
                        if (srtForwarderProc != null)
                        {
                            Console.WriteLine($"[srt-fwd] started → srt://0.0.0.0:{SrtPort}");
                            _ = Task.Run(async () =>
                            {
                                try { while (await srtForwarderProc.StandardError.ReadLineAsync() is string l) { /* discard */ } }
                                catch { }
                            });
                        }
                    }
                    catch (Exception ex) { Console.WriteLine($"[srt-fwd] start failed: {ex.Message}"); }
                }

                // Ask Android for a fresh IDR immediately — FFmpeg is already probing, IDR should arrive before analyzeduration expires
                if (captured.PreviewActive && captured.EndPoint != null)
                {
                    await SendUdp(captured.EndPoint, new { type = "force_idr" });
                    Console.WriteLine($"  [pgm-ffmpeg] {captured.Name}: force_idr sent");
                }

                // Drain stderr continuously — not draining causes FFmpeg to deadlock when pipe fills
                _ = Task.Run(async () =>
                {
                    int n = 0;
                    try { while (await proc.StandardError.ReadLineAsync() is string line) { if (n++ < 60) Console.WriteLine($"[pgm-ffmpeg] {line}"); } }
                    catch { }
                });

                await Task.Run(() => { try { proc.WaitForExit(); } catch { } });

                if (programMpegtsProc == proc) programMpegtsProc = null;
                Console.WriteLine($"[program-mpegts] exited (code {proc.ExitCode}) — restarting in 2s if still program");
                await Task.Delay(2000);
            }
        });
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[program-mpegts] ManageProgramMpegts error: {ex.Message}");
    }
}

// ─── MJPEG relay per device — loop de restart automático ──────────────────────
void StartDeviceMjpeg(DeviceInfo dev)
{
    // Kill existing process and invalidate any older loop before starting a new one
    if (dev.MjpegFfmpegProc != null && !dev.MjpegFfmpegProc.HasExited)
    {
        try { dev.MjpegFfmpegProc.Kill(true); dev.MjpegFfmpegProc.WaitForExit(1000); } catch { }
        dev.MjpegFfmpegProc = null;
    }
    var myVersion = ++dev.MjpegLoopVersion;

    _ = Task.Run(async () =>
    {
        while (dev.PreviewActive && dev.MjpegLoopVersion == myVersion)
        {
            // Brief pause so OS releases the UDP relay port from any previous FFmpeg process
            await Task.Delay(300);
            if (dev.MjpegLoopVersion != myVersion) break;

            // Aguarda SPS/PPS serem capturados no relay (até 8s) antes de iniciar FFmpeg
            for (int w = 0; w < 80 && (dev.CachedSps == null || dev.CachedPps == null) && dev.PreviewActive; w++)
                await Task.Delay(100);
            if (!dev.PreviewActive) return;

            // SPS/PPS não chegaram: reinicia o stream para forçar novo codec config
            if (dev.CachedSps == null || dev.CachedPps == null)
            {
                Console.WriteLine($"[mjpeg] {dev.Name}: SPS/PPS não capturados em 8s — reiniciando stream para obter parâmetros");
                if (dev.PreviewActive && dev.EndPoint != null)
                {
                    await SendUdp(dev.EndPoint, new { type = "stop_preview" });
                    await Task.Delay(800);
                    if (dev.PreviewActive && dev.MjpegLoopVersion == myVersion)
                        await SendUdp(dev.EndPoint, new { type = "request_preview", port = dev.PreviewPort, resolution = "1080p", fps = 30, bitrate = 8_000_000 });
                }
                await Task.Delay(3000);
                continue;
            }

            var mjpegSpropLine = $"a=fmtp:96 packetization-mode=1;sprop-parameter-sets={Convert.ToBase64String(dev.CachedSps)},{Convert.ToBase64String(dev.CachedPps)}\r\n";
            Console.WriteLine($"  [mjpeg] {dev.Name}: SPS/PPS injetados no SDP");

            var sdpPath = Path.Combine(Path.GetTempPath(), $"multicam_mjpeg_{dev.Id}.sdp");
            File.WriteAllText(sdpPath,
                "v=0\r\n" +
                "o=- 0 0 IN IP4 127.0.0.1\r\n" +
                $"s=MultiCam MJPEG {dev.Name}\r\n" +
                "c=IN IP4 127.0.0.1\r\n" +
                "t=0 0\r\n" +
                $"m=video {dev.MjpegRelayPort} RTP/AVP 96\r\n" +
                "a=rtcp-mux\r\n" +
                "a=rtpmap:96 H264/90000\r\n" +
                mjpegSpropLine);

            // analyzeduration 10s: garante receber SPS/PPS + IDR antes de iniciar mux
            var psi = new ProcessStartInfo(ffmpegExe,
                $"-y -fflags +nobuffer -flags low_delay " +
                $"-protocol_whitelist file,udp,rtp " +
                $"-analyzeduration 10000000 -probesize 2000000 " +
                $"-i \"{sdpPath}\" " +
                $"-vf fps=5,scale=640:360 -c:v mjpeg -q:v 8 -an -f image2pipe -")
            {
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute  = false,
                CreateNoWindow   = true
            };

            Process? proc = null;
            try { proc = Process.Start(psi); }
            catch (Exception ex)
            {
                Console.WriteLine($"[mjpeg] {dev.Name}: start failed: {ex.Message}");
                await Task.Delay(3000);
                continue;
            }

            if (proc == null) { await Task.Delay(3000); continue; }

            dev.MjpegFfmpegProc = proc;
            Console.WriteLine($"[mjpeg] {dev.Name}: FFmpeg iniciado porta {dev.MjpegRelayPort}");

            // Ask Android to send a fresh IDR (with inline SPS+PPS) so FFmpeg receives parameter sets during probe phase
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                if (dev.PreviewActive && dev.EndPoint != null)
                {
                    await SendUdp(dev.EndPoint, new { type = "force_idr" });
                    Console.WriteLine($"  [mjpeg] {dev.Name}: force_idr sent");
                }
            });

            // Drain stderr continuamente — limite causa deadlock quando pipe enche
            _ = Task.Run(async () =>
            {
                int n = 0;
                try { while (await proc.StandardError.ReadLineAsync() is string line) { if (n++ < 60) Console.WriteLine($"[mjpeg:{dev.Name}] {line}"); } }
                catch { }
            });

            var readBuf = new byte[1 << 16];
            var carry   = new MemoryStream();

            try
            {
                var stream = proc.StandardOutput.BaseStream;
                while (dev.PreviewActive && !proc.HasExited)
                {
                    int n = await stream.ReadAsync(readBuf);
                    if (n == 0) break;
                    carry.Write(readBuf, 0, n);

                    var data     = carry.ToArray();
                    int consumed = 0;
                    int pos      = 0;

                    while (pos < data.Length - 1)
                    {
                        if (!(data[pos] == 0xFF && data[pos + 1] == 0xD8)) { pos++; continue; }
                        int jStart = pos;
                        int jEnd   = -1;
                        for (int k = jStart + 2; k < data.Length - 1; k++)
                            if (data[k] == 0xFF && data[k + 1] == 0xD9) { jEnd = k + 1; break; }
                        if (jEnd < 0) break;

                        var frame = data[jStart..(jEnd + 1)];
                        dev.LatestJpegFrame = frame;

                        lock (dev.JpegSubscriberLock)
                        {
                            foreach (var writer in dev.JpegSubscribers)
                                writer.TryWrite(frame);
                        }

                        consumed = jEnd + 1;
                        pos      = consumed;
                    }

                    carry = new MemoryStream();
                    if (consumed < data.Length) carry.Write(data, consumed, data.Length - consumed);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[mjpeg] {dev.Name}: {ex.Message}");
            }
            finally
            {
                try { if (!proc.HasExited) { proc.Kill(true); proc.WaitForExit(1000); } } catch { }
                if (dev.MjpegFfmpegProc == proc) dev.MjpegFfmpegProc = null;
                Console.WriteLine($"[mjpeg] {dev.Name}: FFmpeg parou (exit {(proc.HasExited ? proc.ExitCode : -1)}) — reiniciando em 2s");
            }

            if (dev.PreviewActive && dev.MjpegLoopVersion == myVersion)
                await Task.Delay(2000);
        }
    });
}

// ─── Recording helpers ────────────────────────────────────────────────────────
IResult StartRecording(JsonElement root)
{
    try
    {
        var streamId = root.TryGetProperty("stream_id", out var sv) ? sv.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
        var port = root.GetProperty("port").GetInt32();
        var filename = root.TryGetProperty("filename", out var fv) ? fv.GetString() ?? $"record_{streamId}.mp4" : $"record_{streamId}.mp4";
        var deviceId = root.TryGetProperty("device_id", out var dv) ? dv.GetString() : null;
        var transport = root.TryGetProperty("transport", out var tv) ? tv.GetString() ?? "udp" : "udp";

        if (recorders.ContainsKey(streamId)) return Results.Conflict(new { error = "already_recording" });

        string ffmpegArgs;
        if (transport == "rtp")
        {
            var sdpPath = Path.Combine(Path.GetTempPath(), $"{streamId}.sdp");
            File.WriteAllText(sdpPath, $"v=0\no=- 0 0 IN IP4 0.0.0.0\ns=multicam\nc=IN IP4 0.0.0.0\nt=0 0\nm=video {port} RTP/AVP 96\na=rtpmap:96 H264/90000\n");
            ffmpegArgs = $"-y -protocol_whitelist file,udp,rtp -i {sdpPath} -c copy -fflags +genpts {filename}";
        }
        else
        {
            ffmpegArgs = $"-y -i udp://0.0.0.0:{port} -c copy -fflags +genpts {filename}";
        }

        var psi = new ProcessStartInfo(ffmpegExe, ffmpegArgs) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        var p = Process.Start(psi)!;
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) =>
        {
            Console.WriteLine($"[ffmpeg] {streamId} exited code={p.ExitCode}");
            recorders.TryRemove(streamId, out _);
            try
            {
                using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={recordingsDb}");
                cn.Open();
                var cmd = cn.CreateCommand();
                cmd.CommandText = "UPDATE recordings SET end_ts = $end WHERE id = $id";
                cmd.Parameters.AddWithValue("$end", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$id", streamId);
                cmd.ExecuteNonQuery();
            }
            catch { }
        };
        recorders[streamId] = p;

        try
        {
            using var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={recordingsDb}");
            cn.Open();
            var cmd = cn.CreateCommand();
            cmd.CommandText = "INSERT INTO recordings (id, stream_id, file_path, start_ts, device_id) VALUES ($id, $s, $p, $ts, $d)";
            cmd.Parameters.AddWithValue("$id", streamId);
            cmd.Parameters.AddWithValue("$s", streamId);
            cmd.Parameters.AddWithValue("$p", filename);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$d", (object?)deviceId ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        catch { }

        Console.WriteLine($"[rec] started {streamId} port={port} → {filename}");
        if (deviceId != null) LogEvent(deviceId, "rec_start", streamId);
        return Results.Ok(new { started = true, stream_id = streamId });
    }
    catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
}

IResult StopRecording(JsonElement root)
{
    try
    {
        var streamId = root.GetProperty("stream_id").GetString();
        if (streamId == null) return Results.BadRequest(new { error = "missing stream_id" });
        if (!recorders.TryGetValue(streamId, out var p)) return Results.NotFound(new { error = "not_recording" });
        p.Kill(true);
        recorders.TryRemove(streamId, out _);
        Console.WriteLine($"[rec] stopped {streamId}");
        return Results.Ok(new { stopped = true });
    }
    catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
}

// ─── FFmpeg resolver ──────────────────────────────────────────────────────────
string FindFfmpegExe()
{
    // 1. Read PATH from registry so this works even if the current process PATH is stale
    try
    {
        var m = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? "";
        var u = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
        foreach (var dir in (m + ";" + u).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var exe = Path.Combine(dir.Trim(), "ffmpeg.exe");
            if (File.Exists(exe)) return exe;
        }
    }
    catch { }

    // 2. WinGet packages directory
    var local  = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    var winget = Path.Combine(local, "Microsoft", "WinGet", "Packages");
    if (Directory.Exists(winget))
    {
        try
        {
            var hits = Directory.GetFiles(winget, "ffmpeg.exe", SearchOption.AllDirectories);
            if (hits.Length > 0) return hits[0];
        }
        catch { }
    }

    // 3. Common manual install paths
    string[] known = {
        @"C:\ProgramData\chocolatey\bin\ffmpeg.exe",
        @"C:\ffmpeg\bin\ffmpeg.exe",
        @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
        @"C:\Tools\ffmpeg\bin\ffmpeg.exe",
    };
    foreach (var p in known) if (File.Exists(p)) return p;

    Console.WriteLine("⚠ FFmpeg not found — install with: winget install Gyan.FFmpeg");
    return "ffmpeg";
}

// ─── Models ──────────────────────────────────────────────────────────────────
class DeviceInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public IPEndPoint EndPoint { get; set; } = null!;
    public int Battery { get; set; }
    public double Temperature { get; set; }
    public int WifiRssi { get; set; }
    public long LastSeen { get; set; }
    public double Offset { get; set; }
    public long RttMs { get; set; }
    public int SyncHoldMs { get; set; }
    public List<double> Offsets { get; } = new();
    public int PreviewPort { get; set; }
    public int RelayPort => PreviewPort + 1000;
    public int MjpegRelayPort => PreviewPort + 2000;
    public bool PreviewActive { get; set; }
    public UdpClient? PreviewSocket { get; set; }
    public string TallyState { get; set; } = "inactive";
    // telemetry
    public long PacketsSent { get; set; }
    public long PacketsRecv { get; set; }
    public long PacketsLost { get; set; }
    public int LastSeqTelemetry { get; set; }
    public long LastTelemetrySendTs { get; set; }
    public long LastTelemetryArrivalTs { get; set; }
    public double JitterMs { get; set; }
    // preview diagnostics
    public string PreviewStatus { get; set; } = "";
    public string PreviewError { get; set; } = "";
    public long LastPreviewRequestTs { get; set; }
    public long LastPacketsRecvTs { get; set; }   // last time a relay packet arrived
    // H264 parameter sets cached from RTP relay — injected into SDP so FFmpeg probes successfully
    public byte[]? CachedSps { get; set; }
    public byte[]? CachedPps { get; set; }
    // IDR frame cache — injetado no relay ao trocar câmera para eliminar freeze
    public List<byte[]> CachedIdrPackets { get; set; } = new();
    public List<byte[]> IdrAccumulator { get; set; } = new();
    // Bitrate adaptativo
    public int CurrentBitrate { get; set; } = 8_000_000;
    // MJPEG relay (per-device FFmpeg → JPEG frames → HTTP multipart)
    public Process? MjpegFfmpegProc { get; set; }
    public int MjpegLoopVersion { get; set; }
    public byte[]? LatestJpegFrame { get; set; }
    public List<ChannelWriter<byte[]>> JpegSubscribers { get; } = new();
    public object JpegSubscriberLock { get; } = new();
}

record SessionInfo(string Id, string Token, long StartedAt);
