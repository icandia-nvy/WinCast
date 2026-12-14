# WinCast

Receptor inalámbrico ligero y de baja latencia para **Windows 10 / Windows 11**, inspirado en el funcionamiento de **AirServer**, que permite proyectar la pantalla y el audio de teléfonos, tablets y otros PCs mediante **Miracast**, **YouTube TV (DIAL)**, **DLNA**, **Google Cast** y un **Puente Universal WebRTC por código QR (HTTPS)**.

---

## Características principales (v1.1)

- **3 tarjetas independientes en pantalla principal:**
  1. **Miracast nativo (`Windows.Media.Miracast`):** Conexión directa por Wi-Fi Direct y LAN (*MS-MICE*) con decodificación por hardware Direct3D 11 (`RealTimePlayback`) y retorno de entrada **UIBC** (teclado/mando cuando el emisor lo soporta).
  2. **YouTube TV (DIAL):** Tarjeta dedicada; aparece en el botón **Cast (`📺`)** de YouTube (Android e iOS) en el puerto `8008` y permite abrir `youtube.com/tv` (con *User-Agent* de Smart TV) en 1 clic para vinculación por código de TV (funciona incluso sin permisos de Administrador).
  3. **DLNA & QR Universal:** Reproductor `UPnP MediaRenderer` (VLC, Web Video Caster, Galería Samsung, BubbleUPnP, Kodi) + puente HTTPS/WSS WebRTC por código QR (`https://<IP-LAN>:8088/`).
  - Activa o desactiva Miracast y DLNA/QR directamente haciendo clic en cada tarjeta.

- **4 Modos de recepción en vivo:**
  1. `Pantalla + Audio + UIBC` (vídeo, audio y control remoto de entrada cuando esté disponible).
  2. `Pantalla + Audio` (solo visualización y sonido).
  3. `Solo Pantalla (Sin Audio)` (silencia el audio entrante).
  4. `Solo Audio` (oculta el vídeo para ahorrar recursos y muestra la vista compacta de audio).

- **Icono de tuerca flotante arrastrable (`⚙`) y controles de escenario:**
  - **Tuerca flotante (`⚙`):** Siempre visible y compacta mientras hay transmisión activa; se puede arrastrar a cualquier punto de la pantalla y despliega el menú completo solo al hacer clic (rotar `90°`, ajustar/rellenar, silencio rápido, PiP, salir de `F11`, estado real de UIBC y desconectar).
  - **`F11` / Doble clic sobre el vídeo:** Pantalla completa instantánea (`Esc` para salir).
  - **Modo flotante PiP (`Ctrl + P`):** Ventana *Picture-in-Picture* siempre visible (`CompactOverlay`).
  - **Selector de salida de audio:** Elige en vivo por qué altavoces o auriculares de Windows reproducir el audio recibido.

- **Seguridad, Firewall y cierre limpio:**
  - **Asistente Firewall en 1 clic:** Elimina bloqueos de perfil Público (necesario para Miracast por Wi-Fi Direct) y abre los puertos `5353/UDP`, `1900/UDP`, `8008/TCP`, `8009/TCP` y `8088/TCP`.
  - **Cierre limpio prioritario:** Libera la sesión Miracast y el proceso del sistema `CastSrv.exe` sin residuos al salir.
  - **Aceptación automática** por defecto con interruptor **"Bloquear nuevas conexiones si alguien está conectado"**.
  - **Modo opcional de aprobación (*Permitir y recordar / Rechazar*)** para dispositivos nuevos y **filtro LAN-Only (RFC1918)** en Cast/QR.
  - **Bloqueo de suspensión (`ScreenWakeLock`)** para evitar que el monitor se apague mientras WinCast está abierto.
  - **Persistencia automática** de ajustes en `%LocalAppData%\WinCast\settings.json`.

---

## Descarga y uso rápido (Versión Portable)

1. Descarga **`WinCast-v1.1-Portable-x64.zip`** desde la sección [Releases](../../releases).
2. Descomprímelo en cualquier carpeta o unidad USB (Windows 10 build 19041+ / Windows 11 de 64 bits).
3. Haz doble clic en **`WinCast.vbs`** (inicia `app\WinCast.exe` sin ventana de consola y sin necesidad de instalar .NET ni Windows App SDK).
4. Si Windows Defender Firewall muestra una alerta la primera vez, permite el acceso tanto en **Redes privadas** como en **Redes públicas** (necesario para Miracast por Wi-Fi Direct), o usa el botón *"Habilitar Firewall LAN (1 clic)"* / `setup-network.ps1`.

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
- `src/AirCastWin.GoogleCast` — Servidor DIAL (YouTube TV) y DLNA (`DialDlnaServer.cs`), anunciador mDNS, servidor TLS CastV2, filtro LAN y puente HTTPS/WSS WebRTC QR.
- `src/AirCastWin.App` — Interfaz WinUI 3 (`MicaAlt`), controles de escenario, ajustes y asistente de Firewall.
- `scripts/setup-network.ps1` — Reglas de Firewall de Windows (`5353/UDP`, `1900/UDP`, `8008/TCP`, `8009/TCP`, `8088/TCP`) y desbloqueo de perfil Público para Miracast.
