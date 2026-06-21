# MultiCam Studio

Este repositório contem o MVP do MultiCam Studio.

## Contexto do projeto

- Servidor desktop Windows em C#/.NET 9
- Cliente Android em Kotlin
- Descoberta e controle na LAN
- Preview de baixa latencia e stream de programa sob demanda
- Integracao com OBS, gravacao local e tally

## Documentos principais

- [MVP.md](MVP.md)
- [SPEC.md](SPEC.md)

## Regras de trabalho

- Priorizar funcionamento offline na LAN
- Evitar mudar o escopo do MVP sem necessidade
- Preferir alteracoes pequenas e focadas
- Seguir a estrutura e os requisitos descritos em SPEC.md
- No Windows, usar `cmd /c` para comandos de Node/npm quando o PowerShell bloquear scripts

## Convenoes

- Nao remover funcionalidades compatíveis com o MVP
- Manter mensagens, protocolos e nomenclatura alinhados com o SPEC
- Quando criar customizacoes do Claude Code, usar a pasta `.claude/`
