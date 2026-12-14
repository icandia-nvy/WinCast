# WinCast

Receptor inalámbrico ligero y de baja latencia para **Windows 10 / Windows 11**, inspirado en el funcionamiento de **AirServer**, que permite proyectar la pantalla y el audio de teléfonos, tablets y otros PCs mediante **Miracast**, **Google Cast** y un **Puente Universal WebRTC por código QR**.

---

## Características principales (v1.0)

- **Multiprotocolo con selector interactivo:**
  - **Miracast nativo (`Windows.Media.Miracast`):** Conexión directa por Wi-Fi Direct y LAN (*MS-MICE*) con decodificación por hardware Direct3D 11 (`RealTimePlayback`) y soporte de retorno de entrada **UIBC** (teclado/mando cuando el emisor lo soporta).
  - **YouTube TV (DIAL) + DLNA MediaRenderer + QR HTTPS:**
    - **YouTube (Android e iOS):** Aparece en el botón **Cast (`📺`)** de YouTube mediante SSDP/DIAL (puerto `8008`) y abre `youtube.com/tv` con *User-Agent* de Smart TV (incluye también acceso directo para vinculación por código de TV).
    - **DLNA (`UPnP AVTransport`):** Recibe vídeos, música y flujos de apps como **VLC, Web Video Caster, Galería de Samsung, BubbleUPnP o Kodi** directamente en el reproductor acelerado por hardware.
    - **Puente Universal QR (`https://<IP-LAN>:8088/`):** Conexión WebRTC segura sobre LAN para compartir pantalla desde otros PCs o cámara/audio desde móviles.
  - **Tarjetas interactivas:** Activa o desactiva cada protocolo con un clic directamente desde la pantalla de espera.

- **4 Modos de recepción en vivo:**
  1. `Pantalla + Audio + UIBC` (vídeo, audio y control remoto de entrada cuando esté disponible).
  2. `Pantalla + Audio` (solo visualización y sonido).
  3. `Solo Pantalla (Sin Audio)` (silencia el audio entrante).
  4. `Solo Audio` (oculta el vídeo para ahorrar recursos y muestra la vista compacta de audio).

- **Controles de escenario estilo AirServer:**
  - **`F11` / Doble clic sobre el vídeo:** Pantalla completa instantánea (`Esc` para salir).
  - **Modo flotante PiP (`Ctrl + P`):** Ventana *Picture-in-Picture* siempre visible (`CompactOverlay`).
  - **HUD auto-ocultable (`2.5 s`):** Barra flotante con indicador real de estado UIBC, rotación `90°`, ajuste de escala (`Uniform` / `UniformToFill`), silencio rápido y desconexión inmediata; oculta el cursor en pantalla completa tras inactividad.
  - **Selector de salida de audio:** Elige en vivo por qué altavoces o auriculares de Windows reproducir el audio recibido.

- **Seguridad y comodidad:**
  - **Aceptación automática** por defecto con interruptor **"Bloquear nuevas conexiones si alguien está conectado"**.
  - **Modo opcional de aprobación (*Permitir y recordar / Rechazar*)** para dispositivos nuevos.
  - **Filtro LAN-Only (RFC1918)** en Cast/QR y asistente **Firewall en 1 clic** integrado.
  - **Bloqueo de suspensión (`ScreenWakeLock`)** para evitar que el monitor se apague mientras WinCast está abierto.
  - **Persistencia automática** de ajustes en `%LocalAppData%\WinCast\settings.json`.

---

## Descarga y uso rápido (Versión Portable)

1. Descarga **`WinCast-v1.0-Portable-x64.zip`** desde la sección [Releases](../../releases).
2. Descomprímelo en cualquier carpeta o unidad USB (Windows 10 build 19041+ / Windows 11 de 64 bits).
3. Haz doble clic en **`WinCast.vbs`** (inicia `app\WinCast.exe` sin ventana de consola y sin necesidad de instalar .NET ni Windows App SDK).
4. Si Windows Defender Firewall muestra una alerta la primera vez, permite el acceso en **Redes privadas** (o usa `setup-network.ps1` / el botón *"Habilitar Firewall LAN (1 clic)"* dentro de la app).

---

## Compilación desde el código fuente

### Requisitos
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Windows 10/11 SDK (`10.0.22621.0` o superior)

### Comandos
```powershell
# Compilar en Debug (x64)
dotnet build src\AirCastWin.App\AirCastWin.App.csproj -p:Platform=x64 -c Debug

# Publicar paquete portable autocontenido (x64)
dotnet publish src\AirCastWin.App\AirCastWin.App.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -o dist\WinCast-Portable-x64\app
```

---

## Estructura del proyecto

- `src/AirCastWin.Core` — Contratos, modelos y políticas de sesión.
- `src/AirCastWin.Miracast` — Motor nativo `Windows.Media.Miracast` y adaptador UIBC.
- `src/AirCastWin.GoogleCast` — Anunciador mDNS, servidor TLS CastV2, filtro LAN y puente WebRTC QR.
- `src/AirCastWin.App` — Interfaz WinUI 3 (`MicaAlt`), controles de escenario, ajustes y firewall.
- `scripts/setup-network.ps1` — Reglas de Firewall de Windows para mDNS (`5353/UDP`), Cast (`8009/TCP`) y QR (`8088/TCP`).
