@echo off
setlocal

:: ── Configuración ────────────────────────────────────────────────────────────
set PROJECT=%~dp0..\..\OpenStreamMS.csproj
set PUBLISH_DIR=%~dp0publish
set DIST_DIR=%~dp0..\dist

:: Ruta habitual de Inno Setup; ajusta si lo tienes en otro lugar
set ISCC="C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
if not exist %ISCC% set ISCC="%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"

:: Versión del instalador: APP_VERSION (la CI la saca del tag) o la del setup.iss
set VERSION_ARGS=
set ISCC_ARGS=
if defined APP_VERSION (
    set VERSION_ARGS=-p:Version=%APP_VERSION%
    set ISCC_ARGS=/DAppVersion=%APP_VERSION%
)
:: Versión que enseña el panel (Acerca de). La CI sin tag (1.0.N) sale como 1.0.N-dev, así el
:: panel sabe que es una compilación de desarrollo y no avisa de actualizar (UpdateChecker).
if defined APP_VERSION if defined GITHUB_ACTIONS if /I not "%GITHUB_REF_TYPE%"=="tag" (
    set VERSION_ARGS=%VERSION_ARGS% -p:InformationalVersion=%APP_VERSION%-dev
)

:: ── Limpiar salida anterior ──────────────────────────────────────────────────
echo [1/3] Limpiando publicacion anterior...
if exist "%PUBLISH_DIR%" rmdir /s /q "%PUBLISH_DIR%"
if exist "%PUBLISH_DIR%" (
    echo ERROR: could not clear previous publish directory.
    exit /b 1
)
if exist "%DIST_DIR%"    mkdir "%DIST_DIR%" 2>nul

:: ── dotnet publish ───────────────────────────────────────────────────────────
echo [2/3] Publicando con dotnet...
dotnet publish "%PROJECT%" ^
  --configuration Release ^
  -p:RestoreLockedMode=true ^
  --runtime win-x64 ^
  --self-contained true ^
  -p:PublishSingleFile=false ^
  -p:PublishReadyToRun=true ^
  %VERSION_ARGS% ^
  --output "%PUBLISH_DIR%"

if errorlevel 1 (
    echo ERROR: dotnet publish fallo.
    exit /b 1
)

echo [2b/3] Compilando osms-steamhook (x64)...
call "%~dp0..\..\Native\SteamHook\build.cmd" "%PUBLISH_DIR%\steam"
if errorlevel 1 (
    echo ERROR: no se pudo compilar Native\SteamHook.
    exit /b 1
)

:: Instaladores firmados de ViGEmBus y HidHide (version y SHA-256 fijados): --install
:: se instalan explicitamente desde el panel, sin descargar durante la instalacion.
echo [2c/3] Descargando drivers (ViGEmBus, HidHide)...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0download-drivers.ps1" -OutDir "%PUBLISH_DIR%\drivers"
if errorlevel 1 (
    echo ERROR: no se pudieron descargar los drivers.
    exit /b 1
)

:: Experimental driver packages are built separately for qualification only.
:: Never stage test certificates, drivers or privileged rollback scripts in the installer.
if exist "%PUBLISH_DIR%\remoteidd-pkg" (
    echo ERROR: experimental RemoteIdd package in normal publish directory.
    exit /b 1
)
if exist "%PUBLISH_DIR%\osmspad-pkg" (
    echo ERROR: experimental OsmsPad package in normal publish directory.
    exit /b 1
)

echo [2e/3] Verifying the package, Apollo provenance and web asset inventories...
node "%~dp0..\..\tests\verify-package.cjs" "%PUBLISH_DIR%"
if errorlevel 1 (
    echo ERROR: Installer package verification failed.
    exit /b 1
)
echo [2f/3] Recording the installer payload inventory...
node "%~dp0..\..\tests\installer-file-inventory.cjs" "%PUBLISH_DIR%"
if errorlevel 1 (
    echo ERROR: Installer payload inventory generation failed.
    exit /b 1
)

echo [2d/3] Building the self-contained installer recovery helper...
dotnet publish "%~dp0Recovery\OpenStreamMS.Recovery.csproj" --configuration Release -p:RestoreLockedMode=true --output "%~dp0Recovery\bin\installer"
if errorlevel 1 (
    echo ERROR: Installer recovery helper build failed.
    exit /b 1
)
if not exist "%~dp0Recovery\bin\installer\OpenStreamMS.Recovery.exe" (
    echo ERROR: Installer recovery helper is missing.
    exit /b 1
)

echo [3/3] Compilando instalador con Inno Setup...
if not exist %ISCC% (
    echo ERROR: No se encontro Inno Setup en %ISCC%
    echo        Descargalo en https://jrsoftware.org/isinfo.php
    exit /b 1
)

%ISCC% %ISCC_ARGS% "%~dp0setup.iss"

if errorlevel 1 (
    echo ERROR: ISCC fallo.
    exit /b 1
)

echo.
echo Instalador generado en: %DIST_DIR%
dir /b "%DIST_DIR%\*.exe" 2>nul
