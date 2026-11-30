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
; Los drivers experimentales no se instalan automáticamente.

[Files]
; Recover with the Setup-owned helper from the protected temporary directory.
Source: "Recovery\bin\installer\OpenStreamMS.Recovery.exe"; Flags: dontcopy
Source: "publish\installer-files.json"; DestName: "OpenStreamMS.UpgradeInventory.json"; Flags: dontcopy
; Toda la salida de dotnet publish (runtime incluido)
Source: "publish\*"; DestDir: "{app}"; Excludes: "service.config.json"; Flags: ignoreversion recursesubdirs createallsubdirs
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
  Flags: runhidden waituntilterminated logoutput; \
  Check: ShouldRunOpenStreamMS; \
  StatusMsg: "{cm:StatusInstallService}"

; Los paquetes RemoteIdd y OsmsPad son compilaciones de calificación independientes.
; No se importan certificados de prueba ni se cambia RDP-Tcp durante la instalación normal.

; 2. Iniciar el servicio (solo si el usuario marcó la tarea)
Filename: "net.exe"; Parameters: "start ""{#AppService}"""; \
  Flags: runhidden waituntilterminated; \
  Check: ShouldRunOpenStreamMS; \
  Tasks: startservice; \
  StatusMsg: "{cm:StatusStartService}"

; 3. Ofrecer arrancar el icono de bandeja al terminar
Filename: "{app}\{#AppExeName}"; Parameters: "--open"; \
  Flags: nowait postinstall skipifsilent; \
  Check: ShouldRunOpenStreamMS; \
  Description: "{cm:LaunchProgram,{#AppName}}"

[UninstallRun]
; Los drivers experimentales requieren retirada manual verificada; nunca ejecutar sus
; scripts de rollback desde la desinstalación normal.
; Detener y eliminar el servicio antes de borrar archivos
Filename: "{app}\{#AppExeName}"; Parameters: "--uninstall --silent"; \
  Flags: runhidden waituntilterminated; \
  RunOnceId: "UninstallService"

; Respuestas a las preguntas del principio de la desinstalación (InitializeUninstall).
Filename: "{app}\{#AppExeName}"; Parameters: "--remove-deps"; \
  Flags: runhidden waituntilterminated; \
  RunOnceId: "RemoveDeps"; Check: ShouldRemoveDeps

[UninstallDelete]
; Logs always. Generated configuration and session trees remain for reviewed cleanup.
Type: files;     Name: "{app}\openstream*.log"

[Code]
type
  TRecoveryStartupInfo = record
    Size, Reserved, Desktop, Title, X, Y, XSize, YSize, XCount, YCount,
      Fill, Flags: Cardinal;
    ShowWindow, Reserved2Size: Word;
    Reserved2, StdInput, StdOutput, StdError: Cardinal;
  end;
  TRecoveryProcessInfo = record
    ProcessHandle, ThreadHandle: THandle;
    ProcessId, ThreadId: Cardinal;
  end;

function CreateRecoveryProcess(Application, CommandLine: String;
  ProcessSecurity, ThreadSecurity: Cardinal; InheritHandles: Integer; Flags: Cardinal;
  Environment, CurrentDirectory: String; var Startup: TRecoveryStartupInfo;
  var Process: TRecoveryProcessInfo): Integer;
  external 'CreateProcessW@kernel32.dll stdcall setuponly';
function WaitForRecoveryProcess(Handle: THandle; Timeout: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall setuponly';
function ReadRecoveryExitCode(Handle: THandle; var Code: Cardinal): Integer;
  external 'GetExitCodeProcess@kernel32.dll stdcall setuponly';
function CloseRecoveryHandle(Handle: THandle): Integer;
  external 'CloseHandle@kernel32.dll stdcall setuponly';

var
  ServiceWasRunning: Boolean;   // el servicio estaba en marcha antes de instalar
  InstallFilesStarted: Boolean;
  InstallFinished:   Boolean;   // se llegó al final (ssPostInstall)
  UpgradeSnapshotSaved: Boolean;
  RecoveryFilesExtracted: Boolean;
  RecoveryFailed: Boolean;

// Detiene el servicio y mata todo proceso que se ejecute desde {app} (bandeja,
// sunshine.exe y FreeRDP en cualquier sesión). Restart Manager no puede cerrar
// servicios ni procesos de otras sesiones, y dejarían DLLs bloqueadas.
procedure StopAppProcesses(const AppDir: String; CaptureServiceState: Boolean);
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
      if CaptureServiceState then ServiceWasRunning := ResultCode = 10;
end;

function RunInstallerRecovery(Command: String): Boolean;
var
  Helper, Arguments, Environment, PrivateDirectory: String;
  Startup: TRecoveryStartupInfo;
  Process: TRecoveryProcessInfo;
  Code: Cardinal;
begin
  Result := False;
  try
    if not RecoveryFilesExtracted then
    begin
      ExtractTemporaryFile('OpenStreamMS.Recovery.exe');
      ExtractTemporaryFile('OpenStreamMS.UpgradeInventory.json');
      RecoveryFilesExtracted := True;
    end;
    Helper := ExpandConstant('{tmp}\OpenStreamMS.Recovery.exe');
    PrivateDirectory := ExpandConstant('{tmp}');
    Arguments := '"' + Helper + '" ' + Command + ' "' + ExpandConstant('{app}') + '"';
    if Command = 'save-installer-upgrade' then
      Arguments := Arguments + ' "' + ExpandConstant('{tmp}\OpenStreamMS.UpgradeInventory.json') + '"';
    Environment := 'DOTNET_BUNDLE_EXTRACT_BASE_DIR=' + PrivateDirectory + #0 +
      'DOTNET_EnableDiagnostics=0' + #0 +
      'ProgramData=' + ExpandConstant('{commonappdata}') + #0 +
      'SystemDrive=' + ExtractFileDrive(ExpandConstant('{win}')) + #0 +
      'SystemRoot=' + ExpandConstant('{win}') + #0 +
      'TEMP=' + PrivateDirectory + #0 + 'TMP=' + PrivateDirectory + #0 +
      'windir=' + ExpandConstant('{win}') + #0#0;
    Startup.Size := 68;
    Startup.Reserved := 0;
    Startup.Desktop := 0;
    Startup.Title := 0;
    Startup.X := 0;
    Startup.Y := 0;
    Startup.XSize := 0;
    Startup.YSize := 0;
    Startup.XCount := 0;
    Startup.YCount := 0;
    Startup.Fill := 0;
    Startup.Flags := 0;
    Startup.ShowWindow := 0;
    Startup.Reserved2Size := 0;
    Startup.Reserved2 := 0;
    Startup.StdInput := 0;
    Startup.StdOutput := 0;
    Startup.StdError := 0;
    if CreateRecoveryProcess(Helper, Arguments, 0, 0, 0, $08000400,
        Environment, ExpandConstant('{sys}'), Startup, Process) = 0 then
    begin
      Log('Could not launch the installer recovery helper for ' + Command + '.');
      Exit;
    end;
    try
      if WaitForRecoveryProcess(Process.ProcessHandle, $FFFFFFFF) <> 0 then Exit;
      if ReadRecoveryExitCode(Process.ProcessHandle, Code) = 0 then Exit;
      Log('Installer recovery ' + Command + ' returned ' + IntToStr(Integer(Code)) + '.');
      Result := Code = 0;
    finally
      CloseRecoveryHandle(Process.ThreadHandle);
      CloseRecoveryHandle(Process.ProcessHandle);
    end;
  except
    Log('Installer recovery failed: ' + GetExceptionMessage());
  end;
end;

function RecoverInstallerUpgrade: Boolean;
var
  ResultCode: Integer;
begin
  Result := UpgradeSnapshotSaved and RunInstallerRecovery('recover-installer-upgrade');
  if not Result then Exit;
  Result := RunInstallerRecovery('discard-installer-upgrade');
  if not Result then Exit;
  if ServiceWasRunning then
  begin
    Result := Exec(ExpandConstant('{sys}\net.exe'), 'start "{#AppService}"', '',
      SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
    if not Result then Log('The restored OpenStreamMS service could not be restarted.');
  end;
end;

// An experimental provider may still be registered or loaded by TermService.
// Do not replace/delete its files or discard its rollback record automatically.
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

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if HasRemoteIddInstallation() then
  begin
    Result := RemoteIddRemovalNotice();
    Exit;
  end;
  StopAppProcesses(ExpandConstant('{app}'), True);
  if FileExists(ExpandConstant('{app}\OpenStreamMS.exe')) then
  begin
    if not RunInstallerRecovery('recover-installer-upgrade') or
        not RunInstallerRecovery('discard-installer-upgrade') or
        not RunInstallerRecovery('save-installer-upgrade') then
    begin
      Log('The existing OpenStreamMS installation could not be snapshotted for upgrade.');
      Result := CustomMessage('RecoverySetupFailed');
      Exit;
    end;
    UpgradeSnapshotSaved := True;
  end;
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then InstallFilesStarted := True;
  if CurStep = ssPostInstall then
  begin
    InstallFinished := True;
    if not RunInstallerRecovery('verify') then
    begin
      RecoveryFailed := True;
      if UpgradeSnapshotSaved then
      begin
        if not RecoverInstallerUpgrade then
          Log('The installer payload failed verification and automatic rollback failed. The service remains stopped.');
      end
      else
        Log('The installer payload failed verification and no previous snapshot exists. The service remains stopped.');
      SuppressibleMsgBox(CustomMessage('RecoverySetupFailed'), mbError, MB_OK, IDOK);
    end;
  end;
  if (CurStep = ssDone) and UpgradeSnapshotSaved and not RecoveryFailed then
    if not RunInstallerRecovery('discard-installer-upgrade') then
    begin
      RecoveryFailed := True;
      Log('The verified upgrade could not retire its recovery snapshot; attempting rollback.');
      StopAppProcesses(ExpandConstant('{app}'), False);
      if not RecoverInstallerUpgrade then
        Log('Automatic rollback failed. The service remains stopped and its snapshot is retained.');
      SuppressibleMsgBox(CustomMessage('RecoverySetupFailed'), mbError, MB_OK, IDOK);
    end;
end;

function GetCustomSetupExitCode(): Integer;
begin
  Result := 0;
  if RecoveryFailed then Result := 1;
end;

function ShouldRunOpenStreamMS(): Boolean;
begin
  Result := not RecoveryFailed;
end;

// Instalación cancelada o deshecha (p. ej. un fichero en uso en modo silencioso) después de
// parar el servicio: se vuelve a arrancar el que había, para no dejar el equipo sin OpenStreamMS.
procedure DeinitializeSetup();
var
  ResultCode: Integer;
begin
  if ServiceWasRunning and not InstallFinished then
  begin
    if InstallFilesStarted then
    begin
      if not RecoverInstallerUpgrade then
      begin
        Log('OpenStreamMS files may have been replaced. Service restart was skipped because verified recovery failed.');
        Exit;
      end;
    end
    else
    begin
      Exec(ExpandConstant('{sys}\net.exe'), 'start "{#AppService}"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end;
  end;
end;

var
  PurgeData:  Boolean;
  RemoveDeps: Boolean;

// Dos preguntas al empezar. En silencioso: /PURGEDATA y /REMOVEDEPS.
//  - Borrar los datos verificados fuera de {app}. Los restos no vinculados, los
//    perfiles ajenos y los temporales compartidos se conservan para revisión.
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
    PurgeData := MsgBox('Attempt verified external data cleanup? This may permanently delete ' +
      'verified dedicated accounts and their profiles (including saved applications and settings), ' +
      'administratively controlled ProgramData and product registry data. Generated application ' +
      'files, unverified accounts, unrelated profiles and shared temporary files are retained. ' +
      'Uncertain ownership or failed service shutdown blocks cleanup; normal uninstallation may still continue.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
    RemoveDeps := MsgBox(Msg('AskRemoveDeps'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  end;
  Result := True;
end;

function ShouldRemoveDeps(): Boolean;
begin
  Result := RemoveDeps;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopAppProcesses(ExpandConstant('{app}'), False);
    if PurgeData then
    begin
      if (not Exec(ExpandConstant('{app}\{#AppExeName}'), '--purge-data', '',
        SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
      begin
        Log('Verified data purge failed; generated data will be retained for manual review.');
        SuppressibleMsgBox('Verified data purge failed. Generated data will be retained for manual review.',
          mbError, MB_OK, IDOK);
      end;
    end;
    // Never recursively remove the application root: session-writable trees and
    // unknown legacy files require a separate reviewed cleanup. Inno removes its
    // own installed files through its normal uninstall inventory.
  end;
end;
