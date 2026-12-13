; Instalador de GLoop (Inno Setup 6.3 o más reciente)
; Compilar:  iscc installer\GLoop.iss /DAppVersion=0.1.0
; Espera los ejecutables ya publicados en publish\win-x64 y publish\win-arm64.

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

[Setup]
AppId={{6F3C2A41-8B7E-4C1D-9A55-0E7B2D4F9C13}
AppName=GLoop
AppVersion={#AppVersion}
AppVerName=GLoop {#AppVersion}
AppPublisher=grobotcr
AppPublisherURL=https://github.com/grobotcr/gloop
DefaultDirName={autopf}\GLoop
DefaultGroupName=GLoop
DisableProgramGroupPage=yes
OutputDir=..\publish
OutputBaseFilename=GLoop-Setup
SetupIconFile=..\assets\GLoop.ico
UninstallDisplayIcon={app}\GLoop.exe
UninstallDisplayName=GLoop
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
; Hace falta para registrar GLoop en el firewall (así Windows no pregunta nada).
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Cierra GLoop si está abierto antes de actualizar o desinstalar.
AppMutex=GLoop.SingleInstance
CloseApplications=yes

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "autostart"; Description: "Iniciar GLoop junto con Windows (recomendado)"; GroupDescription: "Opciones:"
Name: "desktopicon"; Description: "Crear un acceso directo en el escritorio"; GroupDescription: "Opciones:"; Flags: unchecked

[Files]
Source: "..\publish\win-x64\GLoop.exe"; DestDir: "{app}"; Flags: ignoreversion; Check: not IsArm64
Source: "..\publish\win-arm64\GLoop.exe"; DestDir: "{app}"; Flags: ignoreversion; Check: IsArm64

[Icons]
Name: "{autoprograms}\GLoop"; Filename: "{app}\GLoop.exe"
Name: "{autodesktop}\GLoop"; Filename: "{app}\GLoop.exe"; Tasks: desktopicon

[Registry]
; Mismo valor que usa la opción "Iniciar con Windows" dentro de la app.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; \
  ValueName: "GLoop"; ValueData: """{app}\GLoop.exe"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
; Permiso de firewall para las sesiones de red (UDP 5004/5005…) y Bonjour (UDP 5353).
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""GLoop"""; \
  Flags: runhidden waituntilterminated
Filename: "{sys}\netsh.exe"; \
  Parameters: "advfirewall firewall add rule name=""GLoop"" dir=in action=allow program=""{app}\GLoop.exe"" enable=yes profile=private,domain"; \
  Flags: runhidden waituntilterminated; StatusMsg: "Configurando el firewall de Windows…"
Filename: "{app}\GLoop.exe"; Description: "Abrir GLoop ahora"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""GLoop"""; \
  Flags: runhidden waituntilterminated; RunOnceId: "QuitarFirewall"

[Code]
const
  MinBuild = 17763;          { Windows 10 versión 1809 }
  MidiServicesBuild = 26200; { Windows 11 25H2: trae Windows MIDI Services }

function MidiServiceInstalled(): Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\MidiSrv');
end;

function VirtualMidiDriverInstalled(): Boolean;
begin
  { Lo instalan loopMIDI y rtpMIDI de Tobias Erichsen. }
  Result := FileExists(ExpandConstant('{sys}\teVirtualMIDI64.dll'));
end;

function InitializeSetup(): Boolean;
var
  V: TWindowsVersion;
  ErrorCode: Integer;
begin
  Result := True;
  GetWindowsVersionEx(V);

  if (V.Major < 10) or (V.Build < MinBuild) then
  begin
    MsgBox('GLoop necesita Windows 10 versión 1809 o más reciente.', mbError, MB_OK);
    Result := False;
    exit;
  end;

  if (V.Build >= MidiServicesBuild) and MidiServiceInstalled() then
    exit; { Windows 11 25H2+: no hace falta nada más }

  if VirtualMidiDriverInstalled() then
    exit; { Windows 10/11: se usa el driver de loopMIDI/rtpMIDI }

  if MsgBox('En esta versión de Windows, GLoop crea los puertos MIDI con el driver de loopMIDI ' +
            '(o rtpMIDI), de Tobias Erichsen, y no lo encontré instalado.' + #13#10#13#10 +
            'Instala loopMIDI (es gratis) y vuelve a abrir GLoop. ¿Quieres abrir la página de ' +
            'descarga de loopMIDI ahora? GLoop se instalará de todos modos.',
            mbConfirmation, MB_YESNO) = IDYES then
    ShellExec('open', 'https://www.tobias-erichsen.de/software/loopmidi.html', '', '',
              SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;
