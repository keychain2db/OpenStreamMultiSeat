; OpenStreamMS — Inno Setup Script
; Requiere Inno Setup 6.7+ https://jrsoftware.org/isinfo.php (fondos y tema claro/oscuro: theme.iss)
;
; Antes de compilar ejecuta: build-installer.bat
; El instalador resultante se genera en ..\dist\

#define AppName      "OpenStreamMS"
; La CI pasa la versión con /DAppVersion=x.y.z (sale del tag de la release).
#ifndef AppVersion
  #define AppVersion "2.0.0"
#endif
#define AppPublisher "OpenstreamCo"
#define AppURL       "https://github.com/OpenstreamCo/OpenStreamMultiSeat"
#define AppExeName   "OpenStreamMS.exe"
#define AppService   "OpenStreamMS"

[Setup]
AppId={{F2A1B3C4-D5E6-7890-ABCD-EF1234567891}
AppName={#AppName}
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoTextVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}
AppUpdatesURL={#AppURL}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=OpenStreamMS-Setup-{#AppVersion}
; Cada archivo por separado y con diccionario moderado: con compresión sólida ultra64 un
; solo byte mal leído al descomprimir tumba la instalación entera, y gasta mucha más memoria.
Compression=lzma2/max
SolidCompression=no
; Log de la instalación en %TEMP%\Setup Log *.txt (para ver el error exacto si falla)
SetupLogging=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExeName}
CloseApplications=yes
; Windows 10 1607 (compilación 14393) o posterior: lo comprueba InitializeSetup con un mensaje
; traducido (el de MinVersion solo da el número de versión). RemoteIdd necesita 1903 y en un
; Windows anterior no se instala (MinVersion en sus entradas de [Run]).
MinVersion=10.0

[Languages]
#include "languages.generated.iss"

[CustomMessages]
#include "messages.generated.iss"

; Tema claro/oscuro y fondo propio: necesitan Inno Setup 6.7. Con uno anterior (p. ej. el de la
; imagen de la CI) sale el instalador de siempre.
#if Ver >= EncodeVer(6, 7, 0)
  #include "theme.iss"
#else
  #pragma warning "Inno Setup anterior a 6.7: instalador sin tema claro/oscuro ni fondo propio."
[Setup]
WizardStyle=modern
SetupIconFile=..\..\app.ico
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startservice"; Description: "{cm:TaskStartService}"; GroupDescription: "{cm:GroupService}"
; RemoteIdd (pantalla de los puestos) no es una tarea: se instala siempre (ver [Run], 1b).

[Files]
; Toda la salida de dotnet publish (runtime incluido)
Source: "publish\*"; DestDir: "{app}"; Excludes: "service.config.json,\steam\osms-steamhook.dll"; Flags: ignoreversion recursesubdirs createallsubdirs
; El gancho de Steam lo carga steam.exe en las sesiones aisladas, que no es de {app} y sigue
; abierto: si está en uso se cambia al reiniciar (el instalador ya pide reiniciar). Sin esto, la
; instalación fallaba al reemplazarlo y en silencio (actualizar desde el panel) se deshacía entera.
Source: "publish\steam\osms-steamhook.dll"; DestDir: "{app}\steam"; Flags: ignoreversion restartreplace uninsrestartdelete
; service.config.json: solo si no existe ya (no sobreescribir configuración del usuario)
Source: "publish\service.config.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Parameters: "--open"; \
  Comment: "{cm:IconComment}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{commondesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Parameters: "--open"; \
  Tasks: desktopicon

[Run]
; 1. Instalar el servicio Windows (y registrar el tray en inicio automático)
Filename: "{app}\{#AppExeName}"; Parameters: "--install --silent"; \
  Flags: runhidden waituntilterminated; \
  StatusMsg: "{cm:StatusInstallService}"

; Los paquetes RemoteIdd y OsmsPad son compilaciones de calificación independientes.
; No se importan certificados de prueba ni se cambia RDP-Tcp durante la instalación normal.

; 2. Iniciar el servicio (solo si el usuario marcó la tarea)
Filename: "net.exe"; Parameters: "start ""{#AppService}"""; \
  Flags: runhidden waituntilterminated; \
  Tasks: startservice; \
  StatusMsg: "{cm:StatusStartService}"

; 3. Ofrecer arrancar el icono de bandeja al terminar
Filename: "{app}\{#AppExeName}"; Parameters: "--open"; \
  Flags: nowait postinstall skipifsilent; \
  Description: "{cm:LaunchProgram,{#AppName}}"

[UninstallRun]
; Los drivers experimentales requieren retirada manual verificada; nunca ejecutar sus
; scripts de rollback desde la desinstalación normal.
; Detener y eliminar el servicio antes de borrar archivos
Filename: "{app}\{#AppExeName}"; Parameters: "--uninstall --silent"; \
  Flags: runhidden waituntilterminated; \
  RunOnceId: "UninstallService"

; Respuestas a las preguntas del principio de la desinstalación (InitializeUninstall).
Filename: "{app}\{#AppExeName}"; Parameters: "--purge-data"; \
  Flags: runhidden waituntilterminated; \
  RunOnceId: "PurgeData"; Check: ShouldPurgeData
Filename: "{app}\{#AppExeName}"; Parameters: "--remove-deps"; \
  Flags: runhidden waituntilterminated; \
  RunOnceId: "RemoveDeps"; Check: ShouldRemoveDeps

[UninstallDelete]
; Logs siempre. Sesiones, puestos y configuración solo si se pidió borrar los datos
; (CurUninstallStepChanged); si no, se conservan para una reinstalación.
Type: files;     Name: "{app}\openstream*.log"

[Code]
function HasRemoteIddInstallation(): Boolean;
var
  Stations: TArrayOfString;
  I: Integer;
  Protocol: String;
  StationRoot, Station: String;
begin
  // Fail closed if the provider install record or registry state cannot be verified.
  Result := True;
  if FileExists(ExpandConstant('{commonappdata}\OpenStreamMS\remoteidd-install.json')) or
     DirExists(ExpandConstant('{commonappdata}\OpenStreamMS\remoteidd-install.json')) or
     DirExists(ExpandConstant('{autopf}\OpenStreamMS\RemoteIdd')) or
     RegKeyExists(HKLM64, 'SOFTWARE\Classes\CLSID\{8B0F3C51-2D7A-4F6E-A1C9-5E4D2B7F0A36}') then Exit;
  StationRoot := 'SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations';
  if not RegGetSubkeyNames(HKLM64, StationRoot, Stations) then Exit;
  for I := 0 to GetArrayLength(Stations) - 1 do
  begin
    Station := StationRoot + '\' + Stations[I];
    if RegValueExists(HKLM64, Station, 'LoadableProtocol_Object') then
    begin
      if not RegQueryStringValue(HKLM64, Station, 'LoadableProtocol_Object', Protocol) then Exit;
      if (CompareText(Protocol, '{8B0F3C51-2D7A-4F6E-A1C9-5E4D2B7F0A36}') = 0) or
         (CompareText(Protocol, '8B0F3C51-2D7A-4F6E-A1C9-5E4D2B7F0A36') = 0) then Exit;
    end;
  end;
  Result := False;
end;

function RemoteIddRemovalNotice(): String;
begin
  Result := 'Experimental RemoteIdd installation detected, or its absence could not be verified. ' +
    'Complete reviewed manual provider/driver removal and restart Windows before proceeding. ' +
    'The installer will not execute legacy rollback scripts.';
end;
var
  ServiceWasRunning: Boolean;   // el servicio estaba en marcha antes de instalar
  InstallFinished:   Boolean;   // se llegó al final (ssPostInstall)

// Detiene el servicio y mata todo proceso que se ejecute desde {app} (bandeja,
// sunshine.exe y FreeRDP en cualquier sesión). Restart Manager no puede cerrar
// servicios ni procesos de otras sesiones, y dejarían DLLs bloqueadas.
procedure StopAppProcesses(const AppDir: String);
var
  Script: String;
  ScriptFile: String;
  ResultCode: Integer;
begin
  Script :=
    'param([string]$AppDir)' + #13#10 +
    // Antes de pararlo: si estaba en marcha, se vuelve a arrancar si la instalación no acaba
    // (salida 10 → ServiceWasRunning, ver DeinitializeSetup).
    '$wasRunning = (Get-Service -Name ''{#AppService}'' -ErrorAction SilentlyContinue).Status -eq ''Running''' + #13#10 +
    'Stop-Service -Name ''{#AppService}'' -Force -ErrorAction SilentlyContinue' + #13#10 +
    '$dir = $AppDir.TrimEnd(''\'') + ''\''' + #13#10 +
    'Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($dir, [StringComparison]::OrdinalIgnoreCase) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }' + #13#10 +
    'Start-Sleep -Seconds 2' + #13#10 +
    'if ($wasRunning) { exit 10 }' + #13#10;
  ScriptFile := ExpandConstant('{tmp}\stop-openstreamms.ps1');
  if SaveStringToFile(ScriptFile, Script, False) then
    if Exec('powershell.exe',
      '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptFile + '" -AppDir "' + AppDir + '"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      ServiceWasRunning := ResultCode = 10;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if HasRemoteIddInstallation() then
  begin
    Result := RemoteIddRemovalNotice();
    Exit;
  end;
  StopAppProcesses(ExpandConstant('{app}'));
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then InstallFinished := True;
end;

// Instalación cancelada o deshecha (p. ej. un fichero en uso en modo silencioso) después de
// parar el servicio: se vuelve a arrancar el que había, para no dejar el equipo sin OpenStreamMS.
procedure DeinitializeSetup();
var
  ResultCode: Integer;
begin
  if ServiceWasRunning and not InstallFinished then
    Exec(ExpandConstant('{sys}\net.exe'), 'start "{#AppService}"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

var
  PurgeData:  Boolean;
  RemoveDeps: Boolean;

// Dos preguntas al empezar. En silencioso: /PURGEDATA y /REMOVEDEPS.
//  - Borrar todos los datos: sesiones, puestos y configuración de {app}, y lo que OpenStreamMS
//    deja fuera (usuarios osms- y sus perfiles, carpetas _OpenStreamMS_Stream,
//    %ProgramData%\OpenStreamMS, registro y temporales). Si no, se conservan para reinstalar.
//  - Quitar también ViGEmBus y HidHide (otras aplicaciones pueden usarlos). El multi-RDP no:
//    OpenStreamMS no lo instala, así que tampoco lo quita.
// Texto de [CustomMessages] con los %n convertidos en saltos de línea.
function Msg(const Name: String): String;
begin
  Result := CustomMessage(Name);
  StringChangeEx(Result, '%n', #13#10, True);
end;

// Aviso tras la bienvenida: OpenStreamMS ya no instala nada para tener varias sesiones a la vez;
// la vía oficial es Windows Server con RDS y CAL, y lo demás es responsabilidad del usuario.
procedure InitializeWizard();
begin
  CreateOutputMsgPage(wpWelcome, CustomMessage('MultiSessionTitle'), CustomMessage('MultiSessionSubtitle'),
    Msg('MultiSessionNotice'));
end;

// Antes que nada: en un Windows anterior a 10 1607 se avisa y no se instala.
function InitializeSetup(): Boolean;
var
  Version: TWindowsVersion;
begin
  GetWindowsVersionEx(Version);
  Result := (Version.Major > 10) or ((Version.Major = 10) and (Version.Build >= 14393));
  if not Result then
    SuppressibleMsgBox(FmtMessage(Msg('WindowsTooOld'), [IntToStr(Version.Build)]),
      mbCriticalError, MB_OK, IDOK);
end;

function InitializeUninstall(): Boolean;
begin
  Result := False;
  if HasRemoteIddInstallation() then
  begin
    SuppressibleMsgBox(RemoteIddRemovalNotice(), mbCriticalError, MB_OK, IDOK);
    Exit;
  end;
  if UninstallSilent then
  begin
    PurgeData  := Pos('/PURGEDATA',  Uppercase(GetCmdTail)) > 0;
    RemoveDeps := Pos('/REMOVEDEPS', Uppercase(GetCmdTail)) > 0;
  end
  else
  begin
    PurgeData := MsgBox(Msg('AskPurgeData'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
    RemoveDeps := MsgBox(Msg('AskRemoveDeps'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  end;
  Result := True;
end;

function ShouldPurgeData(): Boolean;
begin
  Result := PurgeData;
end;

function ShouldRemoveDeps(): Boolean;
begin
  Result := RemoveDeps;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    StopAppProcesses(ExpandConstant('{app}'));
  // Lo que generó el programa (sessions\, sessions.json, seats.json, service.config.json…)
  // no lo instaló el setup y Inno no lo borra solo.
  if (CurUninstallStep = usPostUninstall) and PurgeData then
    DelTree(ExpandConstant('{app}'), True, True, True);
end;
