multicam-android-stub

Simula um cliente Android (Kotlin JVM) que anuncia presença via UDP e responde a `time_request`.

Requisitos

- JDK 17+
- Gradle (ou use `./gradlew` wrapper se adicionar)

Como executar

```bash
cd multicam-android-stub
# com gradle instalado
gradle run

# ou usando o wrapper (se você gerar o wrapper)
./gradlew run
```

O stub envia `announce` a cada 3 segundos e responde a `probe` e `time_request` mensagens no porto UDP 54321.

Próximo: posso ajustar para usar Android (Kotlin/Android Studio) com Foreground Service, ou manter este stub JVM para testes rápidos em LAN.
