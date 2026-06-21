# MultiCam Studio — MVP

Objetivo do MVP

Criar uma versão mínima, profissional e utilizável do MultiCam Studio que permita descoberta automática de dispositivos na LAN, preview de baixa latência, seleção de até 4 câmeras (Android/webcam/desktop), gravação sincronizada e transmissão local com integração básica ao OBS.

Princípios centrais

- Funcionamento totalmente offline (LAN), sem dependência de internet
- Simplicidade extrema: "abrir o software, abrir o app e começar"
- Baixa latência e sincronização precisa
- Estabilidade para eventos longos
- Arquitetura escalável e de fácil manutenção

Resumo do escopo do MVP (Must-have)

- Servidor local Windows (app): descoberta, multiview 2/4, seleção de câmeras, REC/LIVE, gravação por câmera, downloads
- Cliente Android (protótipo): anuncia-se na LAN, envia preview contínuo e programa sob demanda usando CameraX + MediaCodec
- Dual Stream por dispositivo: Preview (contínuo, leve) + Programa (sob demanda, alta qualidade)
- Comunicações: UDP para descoberta/heartbeat/sincronização/comandos críticos; TCP/WebSocket para configuração, downloads, status e metadados
- Integração OBS: Virtual Camera + OBS WebSocket (NDI removido do MVP; mover para Post-MVP)
- Switcher básico: CUT, AUTO (fade configurável)
- Desktop também pode agir como câmera (webcam/USB/HDMI capture)
- Tally embutido (preview/program indication)

Zero Configuration (requisito principal)

Fluxo esperado:
1. Abrir o software no PC.
2. Abrir o app nos celulares.
3. Descoberta automática via LAN.
4. Todos aparecem prontos para uso.
5. Iniciar gravação ou transmissão com um único clique.

Sem: QR Code, login, cadastro, digitação de IP, configuração manual de portas ou codecs.

Protocolos de comunicação (claros e separados)

UDP (descoberta e comandos críticos)
- Descoberta de dispositivos (announce / probe)
- Heartbeat (presença periódica)
- Sincronização de relógio (clock-sync)
- Comandos críticos agendados (REC, STOP, PAUSE, RESUME)
- Tally (indicação preview/program)
- PTZ control (planejado para futuro)

TCP / WebSocket (configuração e metadados)
- Configuração de câmera e sessão
- Download de gravações e transferência de arquivos
- Status detalhado e telemetria contínua
- Logs e eventos
- Atualizações de UI e metadados

Dual Stream (conceito)

Cada dispositivo fornece dois streams independentes:

1) Preview
- Codec: H.264
- Resolução: ~360p
- FPS: 10–15
- Bitrate: muito baixo (ex.: 200–400 kbps)
- Transmissão: contínua e sempre ativa

2) Programa
- Resolução: 720p ou 1080p
- FPS: 30 ou 60
- Bitrate: alto (configurável)
- Transmissão: iniciada pelo servidor quando a câmera entra em `program`

Benefício: reduz drasticamente o consumo de banda da LAN mantendo visão contínua (preview) e qualidade total apenas quando necessária.

Pipeline de vídeo (Desktop)

Para o MVP, o desktop NÃO usa FFmpeg como renderer principal. A pilha recomendada:

- Captura/ingest: Media Foundation (Windows)
- Render: Direct3D11 (com composição de múltiplos frames)
- FFmpeg: usado apenas para muxagem, gravação, conversão e processamento off-line/assistido

Racional: Media Foundation + Direct3D11 oferecem baixa latência e melhor integração com drivers e aceleração GPU no Windows; FFmpeg fica como ferramenta poderosa para saída em disco e conversão.

Modo Relay (Should-have)

Descrição: modo de operação onde o fluxo segue: Android → Desktop → plataforma externa (YouTube/Facebook/Twitch), sem necessidade de OBS. Este modo é movido para `Should-have` no MVP.

Teste de Rede (Should-have)

Antes de iniciar uma sessão, o software poderá executar um diagnóstico de rede exibindo:
- Velocidade estimada
- Latência média
- Jitter
- Perda de pacotes
- Qualidade estimada
- Quantidade recomendada de câmeras (ex.: Até 8 câmeras Full HD)

Desktop como câmera (incluso no MVP)

O aplicativo desktop pode atuar como fonte de câmera usando:
- Webcam integrada
- Webcam USB
- Captura HDMI (placas de captura)

Essa fonte aparece como mais uma câmera dentro do sistema, com preview/dual-stream conforme configurado.

Modos de interface

Operador (modo simplificado)
- UI minimal: mostrar câmeras, previews, botões REC/LIVE/STOP/CUT
- Ideal para operadores não técnicos

Técnico (modo avançado)
- Mostrar telemetria detalhada: bitrate, FPS, codec, temperatura, CPU, GPU, memória, jitter, perda, RSSI, latência
- Ferramentas de diagnóstico e logs

Tally (MVP)

- Implementar indicador de tally para cada câmera:
	- Program: tela vermelha
	- Preview: tela verde
	- Inativa: tela neutra

Dual-stream, tally e sincronização garantem operações previsíveis para operadores.

Sincronização e comandos agendados

- Protocolo: UDP-based NTP-like (repetir request/response para estimar offset e jitter)
- Objetivo: permitir comandos com precisão alvo <20 ms
- Comandos críticos (REC/STOP/PAUSE/RESUME) enviados com `execute_at` timestamp referenciado ao relógio do servidor

Testes e métricas de aceitação (resumido)

- Descoberta: dispositivos aparecem em <5s na mesma LAN
- Latência preview: média <100 ms em Wi‑Fi 5GHz em rede local
- Latência programa: média <150 ms
- Sincronização: jitter <10 ms, erro médio de execução <20 ms
- Estabilidade: gravação contínua por 4h sem perda de frames significativa

Gravação e arquivos

- Gravação por câmera em MP4 (H.264) com FFmpeg como muxer
- Naming: `<session>_<device>_<start_ts>.mp4`
- Metadados armazenados em SQLite (device, session, path, timestamps, checksum)

Integração com OBS (MVP)

- Virtual Camera: saída composta (program) como Virtual Camera no Windows
- OBS WebSocket: controle básico de cenas e integração
- NDI removido do MVP e movido para Post-MVP

Segurança e sessão

- Sessão opcional com `session_token` e opção de aceitar/recusar novos dispositivos
- TLS/WSS e SRTP/SRT considerados para versões futuras; no MVP, foco em LAN segura

Banco e logs

- Banco: SQLite para sessões e metadados
- Logs: Serilog com rotação

API mínima (MVP)

- `GET /api/devices` — lista devices
- `POST /api/sessions` — criar sessão
- `POST /api/commands` — enviar comando global
- WebSocket: `ws://<server>:8080/control` para telemetria/configuração

Roadmap reestruturado

V1.0 (MVP)
- Até 4 câmeras
- Descoberta automática (UDP)
- Sincronização de relógio (UDP)
- Preview contínuo + Dual Stream
- Virtual Camera
- OBS WebSocket
- Gravação por câmera
- Desktop como câmera
- Tally

V1.5 (após MVP — Should-have)
- Relay Mode (Android → Desktop → Plataformas)
- Teste de Rede integrado
- Download automático de gravações
- Melhorias de performance e escala

V2.0 (Post-MVP)
- Suporte a 16+ câmeras
- WebRTC para ingest/low-latency P2P
- Cliente iOS, Linux, macOS
- API pública e plugins
- IA (tracking, detecção)
- NDI e ferramentas profissionais (waveform, histogram)

Notas técnicas (requisitos atualizados)

Desktop
- Linguagem: C# (.NET 9)
- UI: WinUI 3 (Windows-priority)
- Vídeo/Render: Media Foundation + Direct3D11
- Processamento/gravação: FFmpeg (muxagem/encoders quando necessário)
- DB: SQLite
- Logs: Serilog

Android
- Linguagem: Kotlin
- APIs: CameraX, MediaCodec
- Uso de hardware encoder
- Foreground Service para estabilidade de background

Entrega e próximos passos imediatos

1. Atualizar `SPEC.md` com protocolos e modelos de mensagens (já iniciado)
2. Prototipar discovery + clock-sync (servidor .NET console) — validar descoberta e precisão de tempo em LAN
3. Criar Android stub que anuncie e responda ao clock-sync
4. Desenvolver ingest preview (H.264 360p) e request de programa

Manter: não remover funcionalidades compatíveis com o MVP; reorganizar o documento para refletir arquitetura profissional.

Deseja que eu execute o protótipo do servidor agora (`multicam-server` em C#) com discovery UDP e clock-sync, ou prefere revisar `SPEC.md` primeiro?
