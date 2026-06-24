# MultiCam Studio

Plataforma profissional para produção multicâmera usando celulares Android, webcams e computadores — funcionando integralmente em rede local (LAN), sem internet, sem login, sem QR Code.

> **Conceito central:** "Ligou, encontrou as câmeras automaticamente e começou a transmitir."

---

## Visão geral

| Componente | Tecnologia | Status |
|---|---|---|
| Servidor desktop (Windows) | C# / .NET 9 | MVP funcional |
| Cliente Android | Kotlin / Camera2 / MediaCodec | MVP funcional |
| App desktop (tiles de preview) | WPF / .NET 9 | MVP funcional |
| Protocolo de descoberta | UDP unicast subnet scan + broadcast (porta 54321) | Implementado |
| Canal de controle | WebSocket + REST (porta 8080) | Implementado |
| Sincronização de relógio | NTP-like sobre UDP | Implementado |
| Sincronização de vídeo | Buffer por RTT (compensa latência diferente entre câmeras) | Implementado |
| Preview MJPEG | FFmpeg → HTTP multipart | Implementado |
| Stream de programa | RTP/H.264 → FFmpeg → OBS | Implementado |
| Corte suave (OBS) | force_idr ao trocar câmera no ar | Implementado |
| Tally | UDP unicast | Implementado |
| Integração OBS | UDP MPEG-TS na porta 7000 | Implementado |
| Gravação | FFmpeg / MP4 | Implementado |
| Virtual Camera / OBS WebSocket | — | Planejado v1.0 |

---

## Fluxo de uso

```
1. Abrir o servidor no PC
2. Abrir o app nos celulares e tocar em Iniciar
3. Servidor encontra câmeras automaticamente (subnet scan unicast)
4. Primeira câmera a transmitir vira PROGRAM automaticamente
5. Preview ao vivo aparece nas tiles do desktop (atualização em tempo real via WebSocket)
6. OBS recebe o stream de programa na porta UDP 7000
7. Ao trocar de câmera, force_idr é enviado para reduzir o congelamento no OBS
```

Sem: login · conta · QR Code · cadastro · internet

---

## Arquitetura

```
Servidor Desktop (Windows)
        │
        ├─ UDP  :54321 ── Descoberta / Clock-sync / Tally / Comandos
        ├─ WS   :8080  ── WebSocket hub (updates em tempo real)
        ├─ HTTP :8080  ── REST API + MJPEG HTTP tiles
        └─ UDP  :5100+ ── Ingest RTP por câmera (uma porta por dispositivo)
                │
                ├── Relay  :6100+ ── forward local → OBS / VLC
                ├── MJPEG  :7100+ ── FFmpeg → JPEG frames → HTTP preview
                └── Program:7000  ── FFmpeg MPEG-TS → OBS (câmera no ar)

Clientes Android
        ├─ Announce broadcast + resposta unicast a discover (a cada 3s)
        ├─ Preview RTP contínuo (1080p / 30fps / H.264)
        ├─ force_idr ao receber comando (corte suave no OBS)
        └─ Tally overlay (vermelho=AO VIVO / verde=PREVIEW)
```

---

## Estrutura do repositório

```
multicam/
├── multicam-server/          # Servidor .NET 9
│   ├── Program.cs            # Lógica principal (UDP + REST + WebSocket + MJPEG)
│   └── multicam-server.csproj
├── multicam-android/         # App Android (Kotlin)
│   └── app/src/main/
│       ├── java/com/multicam/android/
│       │   ├── MainActivity.kt       # UI + tally overlay
│       │   └── MulticamService.kt    # Foreground service (câmera + rede)
│       └── res/
├── multicam-desktop/         # App desktop WPF (tiles de preview)
├── MVP.md                    # Escopo e requisitos do MVP
├── SPEC.md                   # Especificação técnica detalhada
└── README.md                 # Este arquivo
```

---

## Servidor (.NET 9)

### Requisitos

- .NET 9 SDK
- `ffmpeg` no PATH (para MJPEG tiles, stream de programa e gravação)

### Executar

```powershell
cd multicam-server
dotnet run
# ou (release):
dotnet publish -c Release
.\bin\Release\net9.0\multicam-server.exe
```

### REST API

| Método | Endpoint | Descrição |
|---|---|---|
| GET | `/api/devices` | Lista dispositivos com bateria, RSSI, tally, status de preview |
| GET | `/api/devices/telemetry` | Pacotes recebidos, perdidos, jitter por câmera |
| POST | `/api/devices/{id}/restart_preview` | Reinicia encoder do dispositivo (stop+request_preview) |
| GET | `/api/preview/{id}` | Stream MJPEG da câmera (multipart/x-mixed-replace) |
| GET | `/api/debug` | Estado interno completo (dispositivos, MJPEG, program relay) |
| GET | `/api/sessions` | Lista sessões |
| POST | `/api/sessions` | Cria sessão → `{session_id, token}` |
| POST | `/api/tally` | `{"device_id":"...", "state":"program\|preview\|inactive"}` |
| POST | `/api/commands` | Broadcast de comando UDP a todos os devices |
| POST | `/api/record/start` | Inicia gravação FFmpeg |
| POST | `/api/record/stop` | Para gravação |
| GET | `/api/recordings` | Lista gravações com metadados |
| GET | `/api/recordings/<id>/download` | Download do arquivo MP4 |
| GET | `/api/health` | Status do servidor |
| GET | `/api/events` | Log de eventos (últimos 200) |
| WS | `/ws/control` | WebSocket hub — recebe `device_update` e `tally_update` em tempo real |

### Comportamento automático

- **Novo dispositivo conectado:** envia `request_preview` (1080p/30fps) e inicia clock-sync (5 rounds NTP-like)
- **Auto-program:** se nenhuma câmera está no ar, o primeiro dispositivo a transmitir (`camera_streaming` ou `streaming`) vira PROGRAM automaticamente
- **Subnet scan:** a cada 30s o servidor varre toda a sub-rede (ex: 192.168.1.1-254) com mensagens `discover` unicast, contornando roteadores que bloqueiam broadcasts WiFi entre clientes
- **Sync buffer:** após o clock-sync, calcula um `hold_ms` por câmera baseado no RTT para que os frames cheguem ao relay com o mesmo timestamp relativo, compensando latências diferentes entre dispositivos
- **force_idr ao vivo:** quando uma câmera entra em PROGRAM (via tally, botão do app ou auto-program), o servidor envia `force_idr` imediatamente para que o OBS receba um keyframe sem esperar o próximo intervalo de IDR
- **MJPEG tiles:** FFmpeg extrai frames a 5fps de cada câmera e serve via HTTP multipart para o app desktop
- **SPS/PPS sniff:** o relay inspeciona cada pacote RTP para capturar os parâmetros H.264 (SPS/PPS, STAP-A, AVCC) e os injeta no SDP antes de iniciar o FFmpeg
- **Stream travado:** se um dispositivo para de enviar pacotes por 15s mas mantém status de streaming, o servidor envia `stop_preview` + `request_preview` automaticamente
- **A cada 60s:** re-sincroniza o relógio de todos os dispositivos
- **A cada 5s:** remove dispositivos sem heartbeat há mais de 30s

### OBS — receber stream de programa

Adicionar uma **Media Source** no OBS apontando para:
```
udp://@127.0.0.1:7000
```
Quando uma câmera entra em PROGRAM, o servidor inicia um FFmpeg que relaya o stream para essa porta.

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
# ou baixar o APK via http://<ip-servidor>:8080/apk
```

### Funcionamento

1. Abrir o app → tocar em **Iniciar Serviço**
2. O serviço em background anuncia presença na LAN via UDP a cada 3s
3. O servidor detecta, envia `request_preview` → app inicia stream H.264 contínuo (1080p/30fps)
4. Quando operador coloca a câmera no programa → servidor envia `tally=program` → app exibe tela **vermelha (● AO VIVO)**
5. Tally visual: **vermelho** = AO VIVO · **verde** = PREVIEW · **sem cor** = inativo

### Permissões necessárias

- `CAMERA`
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
  "name": "SM-G780F",
  "battery": 82,
  "temperature": 36.5,
  "wifi_rssi": -52,
  "preview_status": "streaming"
}

// Atualização de status
{
  "type": "status_update",
  "device_id": "uuid",
  "preview_status": "camera_streaming|streaming|stopped|error",
  "battery": 80,
  "wifi_rssi": -55
}

// Clock-sync response
{
  "type": "time_response",
  "nonce": "abc123",
  "t1": 1687340000200,
  "t2": 1687340000201
}
```

### Mensagens do servidor → cliente

```jsonc
// Solicitar preview contínuo
{
  "type": "request_preview",
  "port": 5100,
  "resolution": "1080p",
  "fps": 30,
  "bitrate": 8000000
}

// Tally
{ "type": "tally", "state": "program" }   // program | preview | inactive

// Forçar IDR (para ressincronização de decodificador — enviado ao vivo para OBS)
{ "type": "force_idr" }

// Parar preview
{ "type": "stop_preview" }

// Descoberta unicast (enviado pelo subnet scan para contornar bloqueio de broadcast)
{ "type": "discover", "server_ip": "192.168.1.2" }
```

### Mensagens do cliente → servidor (adicionais)

```jsonc
// Resposta ao discover — announce unicast direto ao servidor
{ "type": "announce", ... }   // mesmo formato do announce periódico

// Solicitar ir ao vivo (botão "IR AO VIVO" no app)
{ "type": "request_program", "device_id": "uuid" }

// Sair do ar
{ "type": "release_program", "device_id": "uuid" }
```

---

## Portas utilizadas

| Porta | Protocolo | Descrição |
|---|---|---|
| 54321 | UDP | Discovery / Clock-sync / Tally / Comandos |
| 8080 | HTTP/WS | REST API + WebSocket hub + MJPEG tiles |
| 5100+ | UDP | Ingest RTP por câmera (uma porta por dispositivo) |
| 6100+ | UDP | Relay local por câmera (para OBS/VLC direto) |
| 7000 | UDP | Stream MPEG-TS do programa → OBS |
| 7001 | UDP | Stream MPEG-TS live preview → browser |
| 7100+ | UDP | Relay MJPEG interno (FFmpeg por câmera) |

---

## Clock Sync (NTP-like)

```
Servidor                  Cliente
  │──── time_request ──────→│  t0 = envio pelo servidor
  │        {nonce, t0}       │  t1 = recebimento pelo cliente
  │                          │  t2 = envio da resposta
  │←─── time_response ───────│
  │        {nonce, t1, t2}   │  t3 = recebimento pelo servidor
  │
  offset = ((t1 - t0) + (t2 - t3)) / 2
  rtt    = (t3 - t0) - (t2 - t1)
```

- 5 rounds por dispositivo ao conectar
- Re-sync a cada 60s
- Média das últimas 10 amostras

---

## Roadmap

### V1.0 — MVP (em andamento)

- [x] Descoberta automática (UDP broadcast + subnet scan unicast)
- [x] Clock-sync automático
- [x] Stream H.264 1080p/30fps por câmera
- [x] Tally UDP (program / preview / inactive)
- [x] Tally em tempo real no desktop via WebSocket (sem polling)
- [x] Botão "IR AO VIVO" no app Android (request_program / release_program)
- [x] MJPEG tiles — preview ao vivo no desktop (5fps)
- [x] Program MPEG-TS — stream do programa para OBS (porta 7000)
- [x] Auto-program — primeira câmera a conectar vira PROGRAM
- [x] Detecção de stream travado + restart automático
- [x] SPS/PPS sniff (STAP-A, AVCC, Annex B) para compatibilidade com encoders Samsung
- [x] Gravação por câmera (FFmpeg/MP4)
- [x] WebSocket hub
- [x] REST API completa
- [x] App desktop WPF com tiles de preview
- [x] Sincronização de vídeo entre câmeras (sync buffer por RTT)
- [x] Corte suave no OBS (force_idr imediato ao trocar câmera)
- [x] Zoom, exposição, rotação, espelho, resolução e FPS via app
- [ ] UI de switcher (CUT/AUTO entre câmeras)
- [ ] OBS WebSocket control
- [ ] Virtual Camera (saída composta como câmera virtual no Windows)

### V1.5 — Should-have

- [ ] Relay Mode (Android → Desktop → YouTube/Twitch)
- [ ] Diagnóstico de rede (latência, jitter, recomendação de câmeras)
- [ ] Download automático de gravações do dispositivo
- [ ] Modo Operador / Modo Técnico na UI

### V2.0 — Post-MVP

- [ ] Suporte a 16+ câmeras
- [ ] WebRTC para ingest P2P
- [ ] Cliente iOS, Linux, macOS
- [ ] NDI / SRT
- [ ] API pública e plugins (OBS, Stream Deck, ATEM, MIDI)
- [ ] IA: rastreamento automático de rosto/pessoa

---

## Critérios de aceitação do MVP

| Métrica | Meta |
|---|---|
| Descoberta | Dispositivos aparecem em < 5s na mesma LAN |
| Latência de preview (tile) | < 500ms (MJPEG 5fps) |
| Latência de programa (OBS) | < 150ms (H.264 RTP) |
| Erro de sincronização | < 20ms |
| Estabilidade | Sessão contínua de 4h sem travar |

---

## Tecnologias

| Camada | Tecnologia |
|---|---|
| Servidor — linguagem | C# / .NET 9 |
| Servidor — vídeo | FFmpeg (MJPEG, MPEG-TS, gravação) |
| Servidor — DB | SQLite (Microsoft.Data.Sqlite) |
| Desktop — UI | WPF / .NET 9 |
| Android — linguagem | Kotlin |
| Android — câmera | Camera2 API |
| Android — encoder | MediaCodec (hardware H.264) |
| Android — lifecycle | Foreground Service |
| Protocolo de vídeo | RTP/H.264 (RFC 6184, FU-A, STAP-A) |
| Descoberta | UDP Broadcast |
| Controle | WebSocket + UDP / JSON |

---

## Licença

Projeto proprietário — todos os direitos reservados.
