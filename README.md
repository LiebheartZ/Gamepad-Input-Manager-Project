# GDM - Gamepad Device Manager

GDM es una aplicación portable para Windows que detecta mandos físicos, los identifica de forma persistente y permite **crear salidas virtuales** (Xbox 360, Xbox One, Xbox Series, DualShock 4 o DualSense) mediante HIDMaestro, con **remapeo de controles**, **perfiles automáticos por juego**, **ocultamiento de dispositivos físicos** con HidHide y **auto-actualización** desde GitHub Releases.

> Interfaz completamente en español. No requiere instalación: es un ejecutable portable.

## Funciones

- **Detección de mandos** conectados (USB y Bluetooth) mediante SDL2, con identificación persistente por serie/VID-PID/ruta.
- **Salida virtual**: convierte tu mando físico en un Xbox 360, Xbox One, Xbox Series, DualShock 4 o DualSense virtual que los juegos reconocen nativamente. El tipo puede ser fijo por perfil o resolverse automáticamente por fabricante.
- **Remapeo completo**: perfiles con botones, ejes, zonas muertas, inversión de ejes y **combos de botones** (p. ej. mantener X+Y para cambiar de perfil, cambiar el tipo de salida o apagar el mando).
- **Perfiles automáticos por juego**: asigna ejecutables (.exe) a perfiles — reglas globales que aplican a todos los mandos o reglas propias por mando. Al detectar el programa en primer plano se activa el perfil (y su tipo de mando virtual) automáticamente, con pulso de vibración de confirmación, y se revierte al salir.
- **GameInput**: soporte de botones extra de Xbox (Share/menú) e **impulse triggers** en mandos compatibles (Elite Series 2, Series X|S), reenviados desde la salida virtual.
- **Sensores Sony**: reenvío de giroscopio/acelerómetro y touchpad del DualShock 4 / DualSense a la salida virtual, control del LED (color por jugador, manual, según mando virtual) y **apagado por software** del mando Bluetooth.
- **Alertas de batería**: cambio de color del LED, efectos de parpadeo/desvanecido y notificación sonora al detectar batería baja o carga.
- **Ocultamiento con HidHide**: esconde el mando físico a otras aplicaciones (para evitar doble entrada) manteniendo el acceso desde GDM, con restauración automática al cerrar.
- **Hot-plug**: detecta conexiones y desconexiones en tiempo real, con inicio automático de salidas al conectar.
- **Tester**: vista en vivo de botones y ejes del mando seleccionado.
- **Auto-actualización**: descarga e instala nuevas versiones desde GitHub Releases con un clic (o automáticamente al iniciar, configurable).

## Requisitos

- Windows 10/11 (x64)
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (necesario para ejecutar la app)
- GameInput es una API incluida en Windows 10/11; no requiere instalación adicional

Los drivers necesarios se gestionan desde la propia app:

- **HIDMaestro** (mandos virtuales): el driver va incluido en el ejecutable y se instala automáticamente la primera vez que inicias una salida virtual (Windows pedirá confirmación UAC).
- **HidHide** (ocultamiento): no va incluido, pero la app lo descarga desde el release oficial de ViGEm, verifica su firma digital y lo instala cuando activas el ocultamiento por primera vez.

## Instalación y uso

1. Descarga el `.zip` del último [release](https://github.com/LiebheartZ/Gamepad-Input-Manager-Project/releases).
2. Extrae el contenido en la carpeta que quieras (la app es portable).
3. Ejecuta `GDM.exe`. La primera vez que actives una salida virtual, la app instalará el driver de HIDMaestro (incluido) y Windows pedirá confirmación UAC. Si usas el ocultamiento con HidHide, la app descargará e instalará su driver automáticamente la primera vez (también con UAC).
4. En **Perfiles**, asigna un perfil a tu mando guardado, elige el tipo de mando virtual y pulsa iniciar. El mando físico puede ocultarse automáticamente.
5. Opcional: en un perfil o en la tarjeta del mando, añade reglas «programa → perfil» para activarlo automáticamente al abrir un juego.

## Actualizaciones

GDM consulta los releases del repositorio de forma silenciosa al iniciar (opción configurable en `Ajustes > Actualizaciones`). Cuando hay una versión nueva muestra un aviso con opciones de ignorar o descargar e instalar; la instalación descarga el `.zip`, cierra la app y se reinstala sola con `robocopy`.

- **Canal Estándar**: versiones con nuevas funciones ya para instalar y usar.
- **Canal Nightly**: nuevas funciones para testear.

## Estructura del proyecto

- `Views` / `ViewModels`: interfaz WPF y lógica de presentación.
- `Models`: modelos de datos (mandos, perfiles, ajustes, combos, reglas por juego).
- `Services`: detección SDL2, salida virtual HIDMaestro, HidHide, LED Sony, apagado Bluetooth, GameInput, detección de proceso en primer plano, persistencia JSON y actualizador.
- `ThirdParty`: runtime SDL2 2.32.10 y SDK HIDMaestro 2.1.0 (con los paquetes de driver firmados embebidos) con sus licencias.

Las notas técnicas detalladas del desarrollo se conservan en `Otros/README-TECNICO.md` (carpeta de trabajo local, no incluida en el repo público).

## Créditos

- [SDL2](https://www.libsdl.org/) — detección y lectura de mandos.
- [HIDMaestro](https://github.com/nefarius/HIDMaestro) — mandos virtuales Xbox / DualShock / DualSense.
- [HidHide](https://github.com/ViGEm/HidHide) (ViGEm) — ocultamiento de dispositivos HID.
- [GameInput](https://learn.microsoft.com/gaming/game-input/) — API de entrada de Microsoft para botones extra e impulse triggers.

## Licencia

Proyecto personal en desarrollo activo. El código y los binarios de terceros (SDL2, HIDMaestro, HidHide) se distribuyen con sus respectivas licencias en `ThirdParty/`.
