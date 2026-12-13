# GLoop

Cables MIDI virtuales y MIDI por red para Windows 11, en una sola app de bandeja.

- **Cables virtuales** (como LoopBe1/loopMIDI): cada cable es un puerto MIDI que ven todos tus
  programas. Lo que uno envía, los demás lo reciben. Puedes tener varios cables, encenderlos y
  apagarlos desde el ícono, y GLoop **silencia el cable si detecta un bucle MIDI** (avisa con una
  notificación; lo reactivas desde el mismo ícono).
- **MIDI por red** (como rtpMIDI): cada sesión crea un puerto MIDI con su nombre y lo comparte por
  RTP-MIDI (AppleMIDI). Funciona con la "Red MIDI" de macOS/iOS, rtpMIDI de Tobias Erichsen y otros
  PC con GLoop. Las sesiones se anuncian por Bonjour y los equipos de la red aparecen solos.

No usa drivers propios. Crea los puertos MIDI con lo que encuentre en la PC:

| Windows | Con qué crea los puertos | Qué necesitas |
|---|---|---|
| Windows 11 25H2 o más reciente | **Windows MIDI Services**, que ya viene en Windows | Nada más |
| Windows 10 (1809+) u 11 anterior | El driver **virtualMIDI** de loopMIDI/rtpMIDI (Tobias Erichsen) | Tener instalado [loopMIDI](https://www.tobias-erichsen.de/software/loopmidi.html) o rtpMIDI (gratis) |

La parte de red (RTP-MIDI y Bonjour) es propia de GLoop en los dos casos. El driver virtualMIDI es
de Tobias Erichsen: usarlo en tu propia PC está bien, pero para distribuir GLoop a otras personas
con ese modo hace falta su licencia.

## Instalar

1. Descarga `GLoop-Setup.exe` (de la pestaña *Releases* o de los artefactos de *Actions* en GitHub).
2. Ejecútalo. Revisa tu Windows (y en Windows 10, que esté el driver de loopMIDI/rtpMIDI), instala GLoop, le da permiso en el
   firewall (así Windows no pregunta nada) y, si lo dejas marcado, lo pone a iniciar con Windows.
3. Para quitarlo: *Configuración > Aplicaciones > GLoop > Desinstalar*.

Si falta algo, el instalador te avisa y te lleva a la página de loopMIDI.

**Sin instalar (portable):** descarga `GLoop-Portable-x64.exe` (o `-ARM64` en PCs con Snapdragon),
ponlo en cualquier carpeta o en una USB y ábrelo. La primera vez que uses una sesión de red,
Windows pregunta por el firewall: marca "Redes privadas" y acepta. Para que arranque con Windows,
usa "Iniciar con Windows" en el menú del ícono.

## Uso

1. Abre `GLoop.exe`. Aparece un conector MIDI junto al reloj (gris = apagado, verde = activo,
   verde claro = pasando MIDI, naranja = cable silenciado o error).
2. Clic derecho para el menú rápido; clic izquierdo para la ventana completa.
3. **Cable:** en tu DAW/sintetizador elige "GLoop Cable 1" como salida en un programa y como entrada
   en el otro.
4. **Red:** "Nueva sesión de red…". En la Mac abre *Configuración de Audio MIDI → Ventana → Mostrar
   red MIDI*: tu PC aparece en "Directorio"; conéctalo, o conéctate desde GLoop con "Conectar a".
   Usa el puerto UDP elegido y el siguiente (5004 y 5005 por defecto); el instalador ya los dejó
   permitidos en el firewall para redes privadas.

La configuración se guarda en `%AppData%\GLoop\settings.json`.

## Compilar

No hace falta compilar en tu PC: al subir el proyecto a GitHub, la acción
`.github/workflows/build.yml` corre la autoprueba, compila GLoop para x64 y ARM64 y arma
`GLoop-Setup.exe`. Si creas una etiqueta `v1.0.0`, el instalador queda publicado en *Releases*.

Para hacerlo a mano en Windows (.NET 10 SDK + Inno Setup 6):

```
dotnet run --project tests/GLoop.SelfTest
dotnet publish src/GLoop.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o publish/win-x64
dotnet publish src/GLoop.App -c Release -r win-arm64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o publish/win-arm64
iscc installer\GLoop.iss
```

## Estructura

| Carpeta | Qué hay |
|---|---|
| `src/GLoop.Core` | Protocolo RTP-MIDI/AppleMIDI (invitaciones, sincronía de reloj, SysEx segmentado), Bonjour/mDNS mínimo y conversión MIDI 1.0 ↔ UMP. Sin dependencias. |
| `src/GLoop.App` | App de bandeja (WinForms). `Midi/MidiServices.cs` concentra todo el uso del SDK de Windows MIDI Services. |
| `installer/GLoop.iss` | Instalador (Inno Setup): revisa la versión de Windows, firewall, inicio automático, desinstalador. |
| `tests/GLoop.SelfTest` | Prueba de dos sesiones conversando por la red local, SysEx de 10 KB, conversión UMP y Bonjour. |

## Notas y límites

- Con Windows MIDI Services, cada cable o sesión es un loopback A/B: tus programas usan el puerto con
  el nombre que elegiste y GLoop usa el otro, "(GLoop interno)", que no debes elegir.
- Con el driver virtualMIDI (Windows 10) cada cable o sesión es un solo puerto con su nombre, igual
  que en loopMIDI. Si rtpMIDI está abierto con una sesión en el puerto 5004, GLoop usa el siguiente
  libre (5006…). Para no duplicar, puedes cerrar rtpMIDI y usar solo GLoop.
- Los cables y sesiones son "transitorios": existen mientras GLoop está abierto. Si GLoop se cierra
  de golpe, al volver a abrir intenta borrar los que quedaron.
- El envío por red no usa "journal" de recuperación (igual que muchas implementaciones en red
  local). En Wi‑Fi con pérdidas puede perderse algún mensaje suelto.
- Bonjour usa el puerto 5353; si otro programa no lo comparte, aún puedes conectar por IP.
