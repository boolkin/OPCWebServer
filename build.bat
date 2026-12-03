@echo off
rem ============================================================================
rem  OPCWebServer build script.
rem
rem  No Visual Studio, no NuGet, no internet.
rem  Uses the C# compiler shipped with .NET Framework 4.x:
rem    %WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
rem
rem  Output: build\OPCWebServer.exe (x86, .NET Framework 4.6.2)
rem
rem  OPC Core Components libraries are in libs\ (committed to the repo).
rem ============================================================================
setlocal EnableExtensions

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "SRC=%ROOT%\src"
set "OUT=%ROOT%\build"
set "LIB=%ROOT%\libs"
set "WEB=%ROOT%\wwwroot"

echo.
echo === OPCWebServer build ===
echo Root: %ROOT%

rem --------------------------------------------------------------- sanity check
if not exist "%SRC%" goto :no_sources
if not exist "%WEB%" goto :no_wwwroot

rem ------------------------------------------------------------------ compiler
set "FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"
set "CSC=%FW%\csc.exe"

if not exist "%CSC%" (
    set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
    set "CSC=%FW%\csc.exe"
)

if not exist "%CSC%" goto :no_dotnet
if not exist "%FW%\System.Windows.Forms.dll" goto :no_dotnet

rem ------------------------------------------------------------- OPC libraries
if not exist "%LIB%\OpcNetApi.dll"     goto :no_opc
if not exist "%LIB%\OpcNetApi.Com.dll" goto :no_opc
if not exist "%LIB%\OpcComRcw.dll"     goto :no_opc

rem ---------------------------------------------- keep runtime data on rebuild
set "KEEP=%TEMP%\opcwebserver-build-keep"
if exist "%KEEP%" rd /s /q "%KEEP%"
mkdir "%KEEP%" 2>nul
if exist "%OUT%\config.json"    copy /y "%OUT%\config.json" "%KEEP%\" >nul
if exist "%OUT%\dashboard.json" copy /y "%OUT%\dashboard.json" "%KEEP%\" >nul
if exist "%OUT%\wwwroot\dashboard.json" copy /y "%OUT%\wwwroot\dashboard.json" "%KEEP%\dashboard-wwwroot.json" >nul
if exist "%OUT%\backups" xcopy "%OUT%\backups" "%KEEP%\backups\" /e /i /y >nul
if exist "%OUT%\logs"           xcopy "%OUT%\logs" "%KEEP%\logs\" /e /i /y >nul

echo [1/3] Preparing output...
if exist "%OUT%" rd /s /q "%OUT%"
mkdir "%OUT%"

rem -------------------------------------------------------------- compile step
echo [2/3] Compiling...

rem Работаем из src: все пути в файле ответа относительные и ASCII, поэтому
rem кириллица в пути (C:\Users\Иван\...) не ломает компилятор.
pushd "%SRC%"

set "RSP=..\build\build.rsp"
> "%RSP%" (
    echo /nologo
    echo /target:winexe
    echo /platform:x86
    echo /optimize+
    echo /debug:pdbonly
    echo /warn:4
    echo /define:TRACE
    echo /utf8output
    echo /out:"..\build\OPCWebServer.exe"
    echo /win32icon:"freepik__minimalist_vector_app_icon.ico"
    echo /reference:"%FW%\System.dll"
    echo /reference:"%FW%\System.Core.dll"
    echo /reference:"%FW%\System.Drawing.dll"
    echo /reference:"%FW%\System.Windows.Forms.dll"
    echo /reference:"..\libs\OpcNetApi.dll"
    echo /reference:"..\libs\OpcNetApi.Com.dll"
    echo /reference:"..\libs\OpcComRcw.dll"
)

rem Список исходников дописываем отдельной командой: имена файлов латиницей,
rem без пробелов, поэтому их можно передать как есть.
dir /b *.cs >> "%RSP%"

"%CSC%" @"%RSP%"
set "RESULT=%errorlevel%"

popd

if not "%RESULT%"=="0" goto :compile_failed
if not exist "%OUT%\OPCWebServer.exe" goto :compile_failed

rem ----------------------------------------------------------- runtime payload
echo [3/3] Copying runtime files...

copy /y "%LIB%\OpcNetApi.dll"     "%OUT%\" >nul
copy /y "%LIB%\OpcNetApi.Com.dll" "%OUT%\" >nul
copy /y "%LIB%\OpcComRcw.dll"     "%OUT%\" >nul
copy /y "%SRC%\App.config"        "%OUT%\OPCWebServer.exe.config" >nul

xcopy "%WEB%" "%OUT%\wwwroot\" /e /i /y >nul

if exist "%KEEP%\config.json" (
    copy /y "%KEEP%\config.json" "%OUT%\config.json" >nul
) else (
    copy /y "%SRC%\config.json" "%OUT%\config.json" >nul
)

if exist "%KEEP%\dashboard.json" copy /y "%KEEP%\dashboard.json" "%OUT%\dashboard.json" >nul
if exist "%KEEP%\dashboard-wwwroot.json" copy /y "%KEEP%\dashboard-wwwroot.json" "%OUT%\wwwroot\dashboard.json" >nul
if exist "%KEEP%\backups" xcopy "%KEEP%\backups" "%OUT%\backups\" /e /i /y >nul
if exist "%KEEP%\logs" xcopy "%KEEP%\logs" "%OUT%\logs\" /e /i /y >nul

rem One-time port setup (requires Administrator).
> "%OUT%\setup-urlacl.bat" (
    echo @echo off
    echo rem One-time setup: allow HttpListener to bind all interfaces.
    echo rem Run as Administrator. Port must match WebSettings.Port in config.json.
    echo netsh http add urlacl url=http://*:8085/ user=%%USERNAME%%
    echo netsh advfirewall firewall add rule name="OPCWebServer 8085" dir=in action=allow protocol=TCP localport=8085
    echo echo Done.
    echo pause
)

rem Файл ответа компилятора нужен только на время сборки.
if exist "%OUT%\build.rsp" del /q "%OUT%\build.rsp" >nul 2>nul

echo.
echo BUILD OK
echo   %OUT%\OPCWebServer.exe
for %%F in ("%OUT%\OPCWebServer.exe") do echo   size: %%~zF bytes
if exist "%OUT%\OPCWebServer.pdb" echo   OPCWebServer.pdb - debug symbols (readable stack traces; safe to delete)
echo.
echo Next steps:
echo   1. Run build\setup-urlacl.bat as Administrator (only if BindHost = "*").
echo   2. Run build\OPCWebServer.exe
echo.
goto :done

:no_sources
echo ERROR: src folder not found: %SRC%
goto :failed

:no_wwwroot
echo ERROR: wwwroot folder not found: %WEB%
goto :failed

:no_dotnet
echo ERROR: .NET Framework 4.x not found.
echo        Expected: %WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
echo        Install .NET Framework 4.6.2 or later.
goto :failed

:no_opc
echo ERROR: OPC libraries not found in %LIB%
echo        Need: OpcNetApi.dll, OpcNetApi.Com.dll, OpcComRcw.dll
echo        They are part of the repository; restore them from git
echo        or take them from OPC Core Components Redistributable.
goto :failed

:compile_failed
echo.
echo BUILD FAILED - see compiler messages above.
if exist "%OUT%\build.rsp" echo Response file: %OUT%\build.rsp
goto :failed

:failed
if exist "%KEEP%" rd /s /q "%KEEP%" 2>nul
endlocal
exit /b 1

:done
if exist "%KEEP%" rd /s /q "%KEEP%" 2>nul
endlocal
exit /b 0
