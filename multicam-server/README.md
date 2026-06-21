multicam-server

Overview

Servidor .NET 9 do MultiCam Studio. Implementa descoberta UDP, clock-sync automático, dual stream (preview + programa), tally, sessões, gravação via FFmpeg e WebSocket hub.

Requirements

- .NET 9 SDK
- ffmpeg no PATH (para gravação)

Build & Run

```powershell
cd multicam-server
dotnet run
```

Console Commands

- `list` — lista dispositivos conhecidos com bateria, RSSI, offset, tally
- `probe` — broadcast UDP probe
- `time [device_id|broadcast]` — inicia clock-sync (automático ao conectar)
- `tally [device_id|all] [program|preview|inactive]` — envia indicação de tally
- `session [new|list]` — gerencia sessões
- `rec stop <stream_id>` — para gravação
- `exit` — encerra

REST API

- `GET  /api/devices` — lista devices com telemetria
- `GET  /api/devices/telemetry` — pacotes, jitter, perda
- `GET  /api/sessions` — lista sessões
- `POST /api/sessions` — cria sessão, retorna session_id + token
- `POST /api/tally` — `{"device_id":"...", "state":"program|preview|inactive"}`
- `POST /api/commands` — broadcast comando UDP
- `POST /api/stream/request` — solicita stream de programa
- `POST /api/record/start` — inicia gravação FFmpeg
- `POST /api/record/stop` — para gravação
- `GET  /api/recordings` — lista gravações
- `GET  /api/recordings/<id>/download` — baixa MP4
- `GET  /api/health` — status
- `GET  /api/events` — log de eventos (últimos 200)
- `WS   /ws/control` — WebSocket hub (recebe device_update, tally_update etc.)

Comportamento automático

- Ao receber `announce` de novo device: envia `request_preview` e inicia clock-sync (5 rounds)
- A cada 60s: re-sincroniza clock de todos os devices
- A cada 5s: remove devices sem heartbeat há 30s
- WebSocket hub broadcast: `device_update` ao conectar/atualizar device

Protocolo UDP (porta 54321)

- `announce` — client → server (a cada 3s), inclui bateria, RSSI, resoluções
- `probe` / `probe_response`
- `time_request` / `time_response` — NTP-like, estima offset e RTT
- `request_preview` — server → client, inicia stream de preview contínuo
- `request_stream` — server → client, inicia stream de programa
- `stop_stream` / `stop_preview`
- `tally` — server → client: `{"type":"tally","state":"program|preview|inactive"}`
- `rtp_telemetry` — client → server: seq, jitter, pacotes enviados
- `status_update` — client → server: atualização de telemetria

Protocol (quick)

- UDP port 54321
- `announce` messages from clients to server
- `probe` and `probe_response`
- `time_request` { "type":"time_request","nonce":"...","t0":<ms> }
- `time_response` { "type":"time_response","nonce":"...","t1":<ms_client_recv>,"t2":<ms_client_send> }

Next steps

- Implement Android stub to respond to `time_request` and send `announce` messages
- Add WebSocket control channel for telemetria/config
- Add robust device registry and UI

Docker (run without installing .NET locally)

Build image:

```bash
docker build -t multicam-server:local .
```

Run container (exposes HTTP 8080 and UDP 54321):

```bash
docker run --rm -p 8080:8080 -p 54321:54321/udp --name multicam-server multicam-server:local

Troubleshooting notes
- If Docker is not installed, install Docker Desktop for Windows (https://www.docker.com/products/docker-desktop).
- On Windows, UDP port forwarding from container may require WSL2 backend or specific network settings; if `docker run` doesn't expose UDP properly, prefer running `dotnet run` locally.

Scripts
- `build-and-run-docker.sh` (Linux/macOS): builds and runs the image.
- `build-and-run-docker.ps1` (Windows PowerShell): builds and runs the image.
```

Recording via FFmpeg (API)

Start a recorder that listens on UDP port (example):

```bash
curl -X POST http://localhost:8080/api/record/start -H "Content-Type: application/json" -d '{"stream_id":"cam1","port":5004,"filename":"/tmp/cam1.mp4"}'
```

Stop recording:

```bash
curl -X POST http://localhost:8080/api/record/stop -H "Content-Type: application/json" -d '{"stream_id":"cam1"}'
```

Notes:
- The server will start an `ffmpeg` process that listens on UDP and muxes to MP4. Ensure the client sends RTP/UDP to the same port.
- For production, add validation, storage paths and security around file writes.

Recordings API

- List recordings:

```bash
curl http://localhost:8080/api/recordings
```

- Download a recording by id:

```bash
curl -O http://localhost:8080/api/recordings/<id>/download
```

Recorded files are stored on the server filesystem; metadata is stored in `recordings.db` (SQLite).

Request program stream from client (example)

Start FFmpeg recorder first, then ask the client to send program stream to the same port:

```bash
# start recorder
curl -X POST http://localhost:8080/api/record/start -H "Content-Type: application/json" -d '{"stream_id":"cam1","port":5004,"filename":"/tmp/cam1.mp4"}'

# request client to send program (broadcast)
curl -X POST http://localhost:8080/api/stream/request -H "Content-Type: application/json" -d '{"port":5004,"resolution":"720p","fps":30}'
```

The client must implement handling of `request_stream` and start sending RTP/UDP to `udp://<server_ip>:5004`.

RTP notes

- The Android client implements RFC 6184-style RTP packetization (FU-A fragmentation). The server supports recording RTP by creating an SDP file and launching `ffmpeg` with `-protocol_whitelist file,udp,rtp`.
- Example SDP created by server:

```
v=0
o=- 0 0 IN IP4 0.0.0.0
s=multicam
c=IN IP4 0.0.0.0
t=0 0
m=video 5004 RTP/AVP 96
a=rtpmap:96 H264/90000
```

Use this flow:
1. Start recorder (`/api/record/start`) with `transport":"rtp"` and `port`.
2. Request stream (`/api/stream/request`) — server broadcasts `request_stream` or targets device.
3. Client sends RTP to server:5004; ffmpeg reads SDP and records the incoming RTP H.264.

Note: for robust production use consider implementing SRTP/SRT or RTP over UDP with FEC; current prototype focuses on functionality and validation.
