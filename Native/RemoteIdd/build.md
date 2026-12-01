# Compilar RemoteIdd

```
Native\RemoteIdd\build.cmd [carpeta de salida]     (por defecto Native\RemoteIdd\bin)
```

Solo hace falta **Visual Studio / Build Tools con C++**. **No se instala el WDK**: el
script descarga una vez el paquete NuGet oficial `Microsoft.Windows.WDK.x64`
(10.0.26100.6584, ~110 MB) en `%LOCALAPPDATA%\OpenStreamMS\wdk-nuget` y compila contra él.
Para limpiarlo basta con borrar esa carpeta.

Qué hace, en orden (para en el primer fallo):
1. Compila y ejecuta las pruebas portables de identidad, topología, admisión y captura.
2. Compila y ejecuta `NamedFrameGpuTest.exe` con superficies sintéticas en la GPU real;
   `set RIDD_SKIP_GPU_TESTS=1` omite únicamente su ejecución.
3. Compila y prueba `OsmsRdsProvider.dll` y compila `RemoteIdd.dll` con `/W4 /WX`
   contra **IddCx 1.4** y **UMDF 2.31**.
4. Sella `RemoteIdd.inf` con `stampinf`. `infverif /u` valida ambos destinos y
   `infverif /w /wbuild 10.0.22000` comprueba el aislamiento del paquete desde
   Windows 11. En Windows 10 el INF asocia el reflector del sistema mediante
   `AddService`. En Windows 11 usa el `WUDFRD.inf` del sistema.

**No firma ni instala nada.**

El driver tiene un único transporte de captura autorizado para el monitor primario.
`RIDD_DUAL_MONITOR=1` habilita dos monitores nativos extendidos; sin esta variable
se conserva la configuración de un monitor. CI compila ambas configuraciones con
`RIDD_SKIP_GPU_TESTS=1`, sin instalar ni publicar controladores. La compilación CI
no equivale a calificación del controlador en una sesión real.

## Calificación y firma

La compilación genera archivos sin firmar. Los antiguos scripts de instalación
RemoteIdd y OsmsPad están deshabilitados: no se importan certificados de prueba,
no se modifica el arranque, no se cambia TermService y no se registra el proveedor.
La calificación necesita una revisión del paquete firmado de forma confiable y de
su instalación transaccional, además de un entorno Windows con acceso independiente
a la consola. No desactivar Secure Boot, HVCI ni la verificación de firmas.

Los puntos de entrada `Core/Installer/package-remoteidd.ps1` y
`Native/OsmsPad/package.ps1` ahora solo copian los archivos de compilación a una
carpeta nueva. No generan catálogo ni firma, no verifican firmas preexistentes y no son instaladores. Usar directorios de compilación y salida controlados por el operador, sin modificaciones concurrentes. Mantener estos
archivos fuera de la publicación normal. Un proceso de firma autorizado debe
establecer la procedencia y compatibilidad de cada binario y catálogo antes de
una futura instalación revisada.

Para instalaciones antiguas, consultar [LEGACY-REMOVAL.md](LEGACY-REMOVAL.md).
La validación de GPU sintética no certifica una sesión remota real.

Para el contrato de estado v5 y la recuperación de un dispositivo nuevo, consultar [remoteidd-device-recovery.md](../../docs/remoteidd-device-recovery.md).
