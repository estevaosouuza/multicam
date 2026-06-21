# MultiCam Studio

Plataforma profissional para produção multicâmera usando celulares Android, webcams e computadores — funcionando integralmente em rede local (LAN), sem internet, sem login, sem QR Code.

> **Conceito central:** "Ligou, encontrou as câmeras automaticamente e começou a gravar ou transmitir."

---

## Visão geral

| Componente | Tecnologia | Status |
|---|---|---|
| Servidor desktop (Windows) | C# / .NET 9 | MVP em desenvolvimento |
| Cliente Android | Kotlin / CameraX / MediaCodec | MVP em desenvolvimento |
| Protocolo de descoberta | UDP Broadcast (porta 54321) | Implementado |
| Canal de controle | WebSocket (porta 8080) | Implementado |
| Sincronização | NTP-like sobre UDP | Implementado |
| Dual stream (preview + programa) | RTP/H.264 | Implementado |
| Tally | UDP broadcast | Implementado |
| Gravação | FFmpeg / MP4 | Implementado |
| Integração OBS | Virtual Camera + OBS WebSocket | Planejado v1.0 |

---

## Fluxo de uso

```
1. Abrir o servidor no PC
2. Abrir o app nos celulares
3. Todos os dispositivos aparecem automaticamente
4. Selecionar câmeras
5. REC ou LIVE — um clique
```

Sem: login · conta · QR Code · cadastro · digitação de IP · internet

---

## Arquitetura

```
Servidor Desktop (Windows)
        │
        ├─ UDP :54321 ── Descoberta / Clock-sync / Tally / Comandos
        ├─ WS  :8080  ── Controle / Telemetria / Hub
        ├─ HTTP:8080  ── REST API
        └─ RTP :5100+ ── Ingest de preview por câmera
                │
        Clientes Android
                │
                ├─ Announce (a cada 3s)
                ├─ Preview RTP contínuo (360p / 15fps)
                └─ Programa RTP sob demanda (720p–1080p / 30–60fps)
```

---

## Estrutura do repositório

```
multicam/
├── multicam-server/          # Servidor .NET 9
│   ├── Program.cs            # Lógica principal (UDP + REST + WebSocket)
│   ├── multicam-server.csproj
│   ├── Dockerfile
│   └── README.md
├── multicam-android/         # App Android (Kotlin)
│   └── app/src/main/
│       ├── java/com/multicam/android/
│       │   ├── MainActivity.kt       # UI + tally overlay
│       │   └── MulticamService.kt    # Foreground service (câmera + rede)
│       ├── res/layout/activity_main.xml
│       └── AndroidManifest.xml
├── multicam-android-stub/    # Stub Kotlin puro (testes sem Android)
├── MVP.md                    # Escopo e requisitos do MVP
├── SPEC.md                   # Especificação técnica detalhada
└── README.md                 # Este arquivo
```

---

## Servidor (.NET 9)

### Requisitos

- .NET 9 SDK
- `ffmpeg` no PATH (para gravação)

### Executar

```powershell
cd multicam-server
dotnet run
```

### Comandos do console

| Comando | Descrição |
|---|---|
| `list` | Lista dispositivos: nome, IP, bateria, RSSI, offset de clock, tally |
| `probe` | Envia UDP probe broadcast |
| `time [device_id\|broadcast]` | Inicia clock-sync manual (automático na conexão) |
| `tally [device_id\|all] [program\|preview\|inactive]` | Envia indicação de tally |
| `session [new\|list]` | Cria ou lista sessões |
| `rec stop <stream_id>` | Para uma gravação |
| `exit` | Encerra o servidor |

### REST API

| Método | Endpoint | Descrição |
|---|---|---|
| GET | `/api/devices` | Lista devices com bateria, RSSI, offset, tally, preview |
| GET | `/api/devices/telemetry` | Pacotes recebidos, perdidos, jitter |
| GET | `/api/sessions` | Lista sessões |
| POST | `/api/sessions` | Cria sessão → `{session_id, token}` |
| POST | `/api/tally` | `{"device_id":"...", "state":"program\|preview\|inactive"}` |
| POST | `/api/commands` | Broadcast de comando UDP a todos os devices |
| POST | `/api/stream/request` | Solicita stream de programa de um device |
| POST | `/api/record/start` | Inicia gravação FFmpeg |
| POST | `/api/record/stop` | Para gravação |
| GET | `/api/recordings` | Lista gravações com metadados |
| GET | `/api/recordings/<id>/download` | Download do arquivo MP4 |
| GET | `/api/health` | Status do servidor |
| GET | `/api/events` | Log de eventos (últimos 200) |
| WS | `/ws/control` | WebSocket hub — recebe updates em tempo real |

### Comportamento automático

- Ao receber `announce` de um novo device: envia `request_preview` (porta alocada) e inicia clock-sync (5 rounds NTP-like)
- A cada 60s: re-sincroniza o relógio de todos os devices
- A cada 5s: remove devices sem heartbeat há mais de 30s
- WebSocket hub: envia `device_update` e `tally_update` a todos os clientes conectados

### Exemplo — fluxo de gravação

```bash
# 1. Iniciar gravação (servidor escuta na porta)
curl -X POST http://localhost:8080/api/record/start \
  -H "Content-Type: application/json" \
  -d '{"stream_id":"cam1","port":5004,"filename":"session1_cam1.mp4","transport":"rtp"}'

# 2. Solicitar stream de programa do device
curl -X POST http://localhost:8080/api/stream/request \
  -H "Content-Type: application/json" \
  -d '{"device_id":"<uuid>","port":5004,"resolution":"1080p","fps":30}'

# 3. Enviar tally
curl -X POST http://localhost:8080/api/tally \
  -H "Content-Type: application/json" \
  -d '{"device_id":"<uuid>","state":"program"}'

# 4. Parar gravação
curl -X POST http://localhost:8080/api/record/stop \
  -H "Content-Type: application/json" \
  -d '{"stream_id":"cam1"}'
```

### Docker

```bash
docker build -t multicam-server:local .
docker run --rm -p 8080:8080 -p 54321:54321/udp multicam-server:local
```

> Nota: UDP broadcast pode não funcionar corretamente dentro de container Docker em redes bridge. Prefira `dotnet run` para desenvolvimento.

---

## Cliente Android

### Requisitos

- Android 10+ (API 29)
- Android Studio Flamingo+
- Gradle 8+

### Compilar e instalar

```bash
cd multicam-android
./gradlew installDebug
```

### Funcionamento

1. Abrir o app → tocar em **Iniciar Serviço**
2. O serviço em background anuncia presença na LAN via UDP a cada 3s
3. O servidor detecta, envia `request_preview` → app inicia stream de preview contínuo (360p/15fps)
4. Quando operador seleciona a câmera no programa → server envia `request_stream` → app para o preview e inicia stream de alta qualidade
5. Tally visual: tela fica **vermelha** (● AO VIVO) ou **verde** (● PREVIEW) conforme o servidor

### Permissões necessárias

- `CAMERA`
- `RECORD_AUDIO`
- `FOREGROUND_SERVICE_CAMERA`
- `ACCESS_WIFI_STATE`
- `INTERNET`

---

## Protocolo UDP (porta 54321)

### Mensagens do cliente → servidor

```jsonc
// Announce (a cada 3s)
{
  "type": "announce",
  "device_id": "uuid",
  "name": "Pixel 7 Pro",
  "ip": "192.168.1.42",
  "battery": 82,
  "temperature": 36.5,
  "wifi_rssi": -52,
  "resolutions": ["360p", "720p", "1080p"],
  "fps": [15, 30, 60],
  "codecs": ["h264"],
  "timestamp": 1687340000123
}

// Clock-sync response
{
  "type": "time_response",
  "nonce": "abc123",
  "t1": 1687340000200,  // tempo de recebimento no cliente
  "t2": 1687340000201   // tempo de envio da resposta
}

// Telemetria RTP
{
  "type": "rtp_telemetry",
  "device_id": "uuid",
  "seq": 1024,
  "rtp_ts": 123456789,
  "send_ts": 1687340000500,
  "packets_sent": 1024
}
```

### Mensagens do servidor → cliente

```jsonc
// Solicitar preview contínuo
{
  "type": "request_preview",
  "port": 5100,
  "resolution": "360p",
  "fps": 15,
  "bitrate": 300000
}

// Solicitar stream de programa
{
  "type": "request_stream",
  "stream_id": "s123",
  "port": 5004,
  "resolution": "1080p",
  "fps": 30,
  "bitrate": 3000000,
  "transport": "udp"
}

// Tally
{ "type": "tally", "state": "program" }   // program | preview | inactive

// Comando agendado (sincronizado)
{
  "type": "command",
  "action": "REC",
  "execute_at": 1687340010000
}
```

---

## Clock Sync (NTP-like)

```
Server                    Client
  │──── time_request ──────→│  t0 = server send time
  │        {nonce, t0}       │  t1 = client receive time
  │                          │  t2 = client send time
  │←─── time_response ───────│
  │        {nonce, t1, t2}   │  t3 = server receive time
  │
  offset = ((t1 - t0) + (t2 - t3)) / 2
  rtt    = (t3 - t0) - (t2 - t1)
```

- 5 rounds por device ao conectar
- Re-sync a cada 60s
- Média das últimas 10 amostras
- **Meta: erro < 20ms** para comandos agendados

---

## Dual Stream

| Stream | Resolução | FPS | Bitrate | Ativação |
|---|---|---|---|---|
| Preview | 360p | 15 | 300 kbps | Automática (ao conectar) |
| Programa | 720p–1080p | 30–60 | 2–6 Mbps | Sob demanda (`request_stream`) |

Quando o operador coloca uma câmera no programa:
1. Server envia `stop_preview` ou `request_stream`
2. Android para o preview, inicia encoder de alta qualidade
3. Ao sair do programa: para o encoder, reinicia preview

---

## Banco de dados (SQLite — `multicam.db`)

```sql
recordings (id, stream_id, file_path, start_ts, end_ts, device_id, session_id)
sessions   (session_id, started_at, ended_at, owner, session_token)
events     (id, ts, device_id, type, payload)
```

---

## Roadmap

### V1.0 — MVP (em andamento)

- [x] Descoberta automática (UDP broadcast)
- [x] Clock-sync automático
- [x] Dual stream (preview + programa)
- [x] Tally UDP
- [x] Gravação por câmera (FFmpeg/MP4)
- [x] SQLite para sessões e gravações
- [x] WebSocket hub
- [x] REST API completa
- [x] Indicador visual de tally no Android
- [ ] UI Desktop (WinUI 3) — multiview 2/4 câmeras
- [ ] Virtual Camera (saída para OBS)
- [ ] OBS WebSocket control
- [ ] Desktop como câmera (webcam/captura HDMI)

### V1.5 — Should-have

- [ ] Relay Mode (Android → Desktop → YouTube/Twitch)
- [ ] Diagnóstico de rede (latência, jitter, recomendação de câmeras)
- [ ] Download automático de gravações do device
- [ ] Modo Operador / Modo Técnico na UI

### V2.0 — Post-MVP

- [ ] Suporte a 16+ câmeras
- [ ] WebRTC para ingest P2P
- [ ] Cliente iOS, Linux, macOS
- [ ] NDI / SRT
- [ ] API pública e plugins (OBS, Stream Deck, ATEM, MIDI)
- [ ] IA: rastreamento automático de rosto/pessoa
- [ ] Ferramentas profissionais: waveform, histograma, vectorscope, focus peaking

---

## Critérios de aceitação do MVP

| Métrica | Meta |
|---|---|
| Descoberta | Dispositivos aparecem em < 5s na mesma LAN |
| Latência de preview | < 100ms em Wi-Fi 5GHz |
| Latência de programa | < 150ms |
| Erro de sincronização | < 20ms |
| Estabilidade | Gravação contínua por 4h sem perda significativa de frames |

---

## Tecnologias

| Camada | Tecnologia |
|---|---|
| Servidor — linguagem | C# / .NET 9 |
| Servidor — UI (planejado) | WinUI 3 |
| Servidor — vídeo | Media Foundation + Direct3D11 + FFmpeg |
| Servidor — DB | SQLite (Microsoft.Data.Sqlite) |
| Servidor — logs | Serilog |
| Android — linguagem | Kotlin |
| Android — câmera | CameraX |
| Android — encoder | MediaCodec (hardware) |
| Android — lifecycle | LifecycleService (androidx) |
| Protocolo de vídeo | RTP/H.264 (RFC 6184, FU-A) |
| Descoberta | UDP Broadcast / mDNS (futuro) |
| Controle | WebSocket / JSON |

---

## Licença

Projeto proprietário — todos os direitos reservados.
