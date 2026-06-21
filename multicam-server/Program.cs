using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using System.Diagnostics;

const int DiscoveryPort = 54321;
const int PreviewBasePort = 5100;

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

int AllocPreviewPort() { lock (previewPortLock) { return nextPreviewPort++; } }

InitializeDatabase(recordingsDb);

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
    try { await udp.SendAsync(bytes, bytes.Length, ep); }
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

object DeviceSnapshot(DeviceInfo d) => new
{
    d.Id, d.Name,
    ip = d.EndPoint?.Address.ToString() ?? "",
    d.Battery, d.Temperature, d.WifiRssi,
    d.Offset, d.LastSeen,
    d.TallyState, d.PreviewPort, d.PreviewActive,
    packets_recv = d.PacketsRecv, packets_lost = d.PacketsLost, jitter_ms = Math.Round(d.JitterMs, 2)
};

Console.WriteLine("multicam-server — UDP discovery + clock-sync + WebSocket + REST");
Console.WriteLine($"UDP discovery on port {DiscoveryPort}");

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

                Console.WriteLine($"[announce] {name} ({id}) @ {remoteEP.Address} battery={battery}% rssi={rssi}dBm{(isNew ? " [NEW]" : "")}");

                if (isNew)
                {
                    LogEvent(id, "connect", $"ip={remoteEP.Address}");
                    // Auto request preview stream
                    await SendUdp(remoteEP, new
                    {
                        type = "request_preview",
                        port = device.PreviewPort,
                        resolution = "360p",
                        fps = 15,
                        bitrate = 300000
                    });
                    Console.WriteLine($"  → request_preview sent (server port {device.PreviewPort})");
                    device.PreviewActive = true;

                    // Abrir socket UDP para receber RTP de preview nesta porta
                    try
                    {
                        var previewSocket = new UdpClient(device.PreviewPort);
                        device.PreviewSocket = previewSocket;
                        var capturedDevice = device;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                while (capturedDevice.PreviewActive)
                                {
                                    var r = await previewSocket.ReceiveAsync();
                                    capturedDevice.PacketsRecv++;
                                    capturedDevice.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                }
                            }
                            catch { }
                        });
                        Console.WriteLine($"  → preview ingress socket aberto na porta {device.PreviewPort}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"  ⚠ não foi possível abrir porta {device.PreviewPort}: {ex.Message}");
                    }

                    // Auto clock-sync in background
                    _ = Task.Run(async () => await StartClockSync(device));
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
                        Console.WriteLine($"[clock-sync] {device.Name} offset={device.Offset:F1}ms rtt={rtt}ms (samples={device.Offsets.Count})");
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
                    dev.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "device_update", device = DeviceSnapshot(dev) }));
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
        foreach (var kv in devices)
        {
            if (now - kv.Value.LastSeen > 30_000)
            {
                if (devices.TryRemove(kv.Key, out var removed))
                {
                    removed.PreviewActive = false;
                    removed.PreviewSocket?.Close();
                    removed.PreviewSocket = null;
                    Console.WriteLine($"[timeout] {removed.Name} ({removed.Id}) removed — no heartbeat for 30s");
                    LogEvent(removed.Id, "disconnect", "timeout");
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

// ── Devices ──
app.MapGet("/api/devices", () => devices.Values.Select(DeviceSnapshot));
app.MapGet("/api/devices/telemetry", () => devices.Values.Select(d => new
{
    d.Id, d.Name,
    d.PacketsRecv, d.PacketsLost, jitter_ms = Math.Round(d.JitterMs, 2), rtt_ms = d.RttMs
}));

// ── Tally ──
app.MapPost("/api/tally", async (HttpContext ctx) =>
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
        await BroadcastToWsClients(JsonSerializer.Serialize(new { type = "tally_update", device_id = deviceId, state }));
        LogEvent(deviceId, "tally", state);
        return Results.Ok(new { sent = true, device_id = deviceId, state });
    }

    // broadcast to all
    var bytes = Encoding.UTF8.GetBytes(payload);
    await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
    foreach (var dev in devices.Values) dev.TallyState = state;
    return Results.Ok(new { sent = true, broadcast = true, state });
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
        Console.WriteLine($"{"Name",-20} {"IP",-16} {"Battery",8} {"Temp",6} {"RSSI",6} {"Offset(ms)",11} {"Tally",-10} {"Preview",8}");
        foreach (var d in devices.Values)
            Console.WriteLine($"{d.Name,-20} {d.EndPoint?.Address,-16} {d.Battery,8}% {d.Temperature,6:F1}°C {d.WifiRssi,6}dBm {d.Offset,11:F1} {d.TallyState,-10} {d.PreviewActive,8}");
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

        var psi = new ProcessStartInfo("ffmpeg", ffmpegArgs) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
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
    public List<double> Offsets { get; } = new();
    public int PreviewPort { get; set; }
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
}

record SessionInfo(string Id, string Token, long StartedAt);
