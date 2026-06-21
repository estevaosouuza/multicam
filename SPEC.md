# MultiCam Studio — Especificação Técnica (SPEC)

Versão: 0.1
Data: 21/06/2026
Escopo: documento técnico que define a arquitetura do MVP, protocolos de descoberta e sincronização, modelos de mensagens, interfaces e critérios de aceitação.

## 1. Visão geral da arquitetura

Componentes principais (MVP):
- Desktop Server (Windows): aplicativo principal que coordena descoberta, multiview, switcher, gravação e integração com OBS.
- Cliente Android: app que anuncia-se na rede e fornece preview/stream sob demanda.
- Comunicação LAN: descoberta mDNS/UDP-broadcast; controle via WebSocket; transporte de vídeo por H.264 sobre RTP/SRT/HTTP-TS dependendo do canal.
- Banco: SQLite para sessões, metadados e histórico.
- Logs: Serilog (arquivos rotativos).

Fluxo básico:
1. Server inicia e escuta na LAN (mDNS + UDP broadcast + WebSocket server).
2. Clientes Android anunciam presença e respondem a probes.
3. Server lista dispositivos na UI; operador escolhe câmeras.
4. Cada cliente envia preview leve contínuo; quando requerido, envia stream de alta qualidade.
5. Server controla gravação por câmera via mensagens agendadas (clock sync) e grava arquivos locais (mp4).
6. Server expõe saída ao OBS via Virtual Camera / OBS WebSocket / NDI/SRT.

## 2. Protocolos e portas (MVP)
- Descoberta (UDP broadcast): porta 54321 (UDP) — mensagens JSON simples para protótipo.
- mDNS: usar para produção futura; protótipo inicial usa UDP broadcast.
- Controle: WebSocket (porta 8080) — mensagens JSON para controle e telemetria.
- Video preview: RTP/UDP ou HTTP chunked (porta configurável). Para protótipo, usar H.264 sobre RTP.
- Clock-sync: UDP (mesma porta de descoberta) com mensagens de timestamp para estimativa de offset.

## 3. Mensagens (JSON) — discovery (UDP)

- Broadcast do cliente (anúncio periódico, ex: cada 3s):
{
  "type": "announce",
  "device_id": "uuid",
  "name": "Pixel-7-Pro",
  "ip": "192.168.1.42",
  "battery": 82,            // percent
  "temperature": 36.5,     // Celsius
  "wifi_rssi": -52,        // dBm
  "resolutions": ["720p","1080p"],
  "fps": [30,60],
  "codecs": ["h264"],
  "timestamp": 1687340000123
}

- Probe do servidor (UDP):
{
  "type": "probe",
  "server_id": "uuid",
  "timestamp": 1687340000456
}

- Resposta do cliente a probe: similar a announce + uptime/available streams

## 4. Clock sync (modelo simples)
Objetivo: garantir comandos agendados com erro <20ms.

Algoritmo (NTP-like simplificado):
1. Server envia `time_request` com t0 (server send time).
2. Cliente responde imediatamente com `time_response` com t1 (client receive time) e t2 (client send time — normalmente igual a t1).
3. Server registra t3 (server receive time) e estima offset = ((t1 - t0) + (t2 - t3)) / 2.
4. Repetir N vezes (ex: 5) e manter média ponderada, medir jitter.
5. Para enviar comando agendado, server envia msg com `execute_at` no tempo referenciado ao relógio do server; cliente converte usando offset estimado.

Mensagens:
- `time_request` {"type":"time_request","nonce":"abc","t0":<ms_epoch>} 
- `time_response` {"type":"time_response","nonce":"abc","t1":<ms_epoch_client>}
- `command` {"type":"command","action":"REC","execute_at":<ms_epoch_server>,"params":{}} 

Observações: todas as timestamps usam epoch ms.

## 5. WebSocket control API (server ↔ client)
Conectar: `ws://<server_ip>:8080/control?device_id=<id>`
Mensagens (diretas JSON):
- `status_update` (cliente → server): telemetria contínua (battery, temp, rssi, fps_current, bitrate)
- `request_stream` (server → cliente): pede stream de alta qualidade. Params: resolution, fps, bitrate, codec.
- `stop_stream` (server → cliente)
- `command` (server → cliente): REC / STOP / PAUSE / RESUME com `execute_at` timestamp
- `ack` (cliente → server): confirma recibo

Exemplo `request_stream`:
{
  "type":"request_stream",
  "stream_id":"s123",
  "resolution":"1080p",
  "fps":30,
  "bitrate":3000000,
  "transport":"rtp",
  "server_receive_port":5004
}

O cliente inicia encoder hardware e envia para `rtp://<server_ip>:5004` ou negocia SRT.

## 6. Preview inteligente
- O cliente envia preview H.264 de baixa resolução (ex: 480p, 200kbps) via RTP/UDP continuamente.
- Server exibe preview em multiview.
- Quando câmera é colocada no programa, server envia `request_stream` para iniciar stream de alta qualidade; quando removida, envia `stop_stream` para voltar ao preview.

## 7. Gravação
- Cada stream de alta qualidade deve ser gravado por arquivo MP4 (H.264) no servidor usando FFmpeg como muxer.
- Naming: `<session_id>_<device_id>_<start_ts>.mp4`
- Metadata: armazenar no SQLite (device_id, session_id, file_path, start_ts, end_ts, duration, size, checksum)

## 8. Integração OBS
MVP: Virtual Camera + OBS WebSocket control
- Virtual Camera: o servidor gera uma saída compositada (program) e fornece uma Virtual Camera para o sistema (Windows) que o OBS pode usar.
- OBS WebSocket: opcionalmente controlar cenas/outros recursos.

Futuro: NDI ou SRT para integração direta com múltiplas instâncias do OBS.

## 9. Segurança
- Para MVP, suporte a senha de sessão: ao iniciar uma sessão, servidor gera um `session_token` (long random) e os clientes devem aceitar/juntar-se com token.
- Criptografia opcional: TLS para WebSocket (wss) e SRTP/SRT para transporte.

## 10. Banco de dados (SQLite) — esquema mínimo
Tables:
- devices (device_id PK, name, last_seen, ip, battery, temp, rssi)
- sessions (session_id PK, started_at, owner, session_token)
- recordings (id PK, session_id FK, device_id FK, file_path, start_ts, end_ts)
- events (id, ts, device_id, type, payload)

## 11. Telemetria e logs
- Telemetria via WebSocket: server mostra VU meters, bitrate, fps, latency
- Logs via Serilog com rotação diária e nível configurável.

## 12. API REST (mvp minimal)
- `GET /api/devices` — lista devices
- `GET /api/sessions` — lista sessions
- `POST /api/sessions` — criar session
- `POST /api/commands` — enviar command global

## 13. Critérios de aceitação (recap)
- Descoberta em <5s
- Preview latency <100ms (em condições ideais)
- Sync error médio <20ms
- Arquivos gravados reproduzíveis em players padrão

## 14. Plano de implementação (curto prazo)
1. Implementar discovery UDP broadcast + probe (server + Android stub)
2. Implementar clock-sync básico
3. WebSocket control channel e telemetria
4. Preview RTP ingest + FFmpeg gravação local
5. Virtual Camera integr. e UI multiview 2/4

## 15. Próximos passos imediatos
- Gerar protótipo de discovery + clock-sync em C# (.NET 9) — console app server que escuta UDP e WebSocket, grava logs
- Criar Android stub (Kotlin) que envia `announce` e responde a `time_request`

---

Se quiser, já crio o protótipo do servidor em C# (console) que implementa discovery UDP e clock-sync simplificado. Deseja que eu comece criando o projeto `multicam-server` com `Program.cs` e instruções de execução?  