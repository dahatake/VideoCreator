@echo off
rem VideoCreator launcher.
rem   run.cmd                  first run: install/configure everything, then build and start the app
rem   run.cmd --setup          run the setup again (installs what is missing, re-checks Azure), then start
rem   run.cmd --check          report what is installed / configured, change nothing
rem   options: --with-copilot (also install GitHub Copilot CLI)  --assign-roles (assign missing Azure roles)
rem            --with-audio-repair (prepare the GPU/CPU audio-repair environment)
rem            --provision-azure [--azure-location southeastasia] [--azure-env videocreator]  (create the Azure resources with azd)
rem            --skip-azure  --non-interactive  --no-start
rem   From Command Prompt or PowerShell: .\run.cmd (also works when current-directory command lookup is disabled).
setlocal EnableExtensions
cd /d "%~dp0"

set "DO_SETUP="
set "DO_CHECK="
set "NO_START="
set "PS_ARGS="
:parse
if "%~1"=="" goto :parsed
if /i "%~1"=="--setup"           ( set "DO_SETUP=1" & goto :next )
if /i "%~1"=="--check"           ( set "DO_CHECK=1" & goto :next )
if /i "%~1"=="--no-start"        ( set "NO_START=1" & goto :next )
if /i "%~1"=="--with-copilot"    ( set "PS_ARGS=%PS_ARGS% -WithCopilot" & goto :next )
if /i "%~1"=="--with-audio-repair" ( set "DO_SETUP=1" & set "PS_ARGS=%PS_ARGS% -WithAudioRepair" & goto :next )
if /i "%~1"=="--assign-roles"    ( set "PS_ARGS=%PS_ARGS% -AssignRoles" & goto :next )
if /i "%~1"=="--provision-azure" ( set "PS_ARGS=%PS_ARGS% -ProvisionAzure" & goto :next )
if /i "%~1"=="--azure-location"  ( set "PS_ARGS=%PS_ARGS% -AzureLocation %~2" & shift & goto :next )
if /i "%~1"=="--azure-env"       ( set "PS_ARGS=%PS_ARGS% -AzureEnvName %~2" & shift & goto :next )
if /i "%~1"=="--skip-azure"      ( set "PS_ARGS=%PS_ARGS% -SkipAzure" & goto :next )
if /i "%~1"=="--non-interactive" ( set "PS_ARGS=%PS_ARGS% -NonInteractive" & goto :next )
if /i "%~1"=="--help" goto :help
if /i "%~1"=="-h" goto :help
echo [ERROR] Unknown option: %~1
goto :help_fail
:next
shift
goto :parse
:parsed

rem Windows PowerShell 5.1 ships with Windows, so setup needs nothing preinstalled.
rem Clear PSModulePath inherited from a PowerShell 7 terminal; 5.1 then rebuilds its own default module path.
set "PSModulePath="
set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
set "SETUP=%PS% -NoProfile -ExecutionPolicy Bypass -File scripts\setup.ps1"

if defined DO_CHECK (
  %SETUP% -CheckOnly %PS_ARGS%
  exit /b %errorlevel%
)

if defined DO_SETUP goto :setup
if not exist "tools\setup-state.json" goto :setup
if exist "tools\setup-env.cmd" call "tools\setup-env.cmd"
rem Quick health check: SDK matching global.json and every file setup.ps1 requires ($needed), so a
rem checkout that later added a required file (e.g. CJK fonts) re-runs setup instead of failing at export.
dotnet --version >nul 2>&1 || goto :setup
for %%F in (ffmpeg\bin\ffmpeg.exe ffmpeg\bin\ffprobe.exe fonts\MPLUS1p-Bold.ttf fonts\MPLUS1p-ExtraBold.ttf fonts\NotoSansCJKsc-Bold.otf fonts\NotoSansCJKkr-Bold.otf fonts\NotoSansCJK-LICENSE.txt models\ultraface.onnx models\realesr-animevideov3.onnx) do if not exist "tools\%%F" goto :setup
goto :start

:setup
echo Setting up VideoCreator (installs only what is missing)...
%SETUP% %PS_ARGS%
if errorlevel 1 (
  echo [ERROR] Setup did not complete. Fix the FAIL items above, then run: run.cmd --setup
  if not defined NO_START pause
  exit /b 1
)
call "tools\setup-env.cmd"

:start
if defined NO_START exit /b 0
set "APP_DIR=%~dp0src\VideoCreator.App"
set "APP_EXE=%APP_DIR%\bin\Release\net10.0-windows\VideoCreator.App.exe"
set "APP_ARGS=--VideoCreator:OpenBrowser=true --VideoCreator:AllowPortFallback=true"
rem VideoCreator stays resident in the notification area after its windows are closed, and the running copy locks its files:
rem open that copy instead of rebuilding.
%PS% -NoProfile -Command "if (Get-Process VideoCreator.App -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $env:APP_EXE }) { exit 0 } else { exit 1 }"
if not errorlevel 1 (
  echo VideoCreator is already running in the notification area. Opening it in your web browser...
  echo To run newer source code, quit it first: right-click its icon in the notification area and choose Quit.
  start "" /d "%APP_DIR%" "%APP_EXE%" %APP_ARGS%
  exit /b 0
)
echo Building VideoCreator from the current source...
dotnet build src\VideoCreator.App -c Release
set "RC=%errorlevel%"
if not "%RC%"=="0" (
  echo [ERROR] Build failed with code %RC%. VideoCreator was not started.
  pause
  exit /b %RC%
)
echo Starting VideoCreator and opening its URL in your default web browser...
echo VideoCreator keeps running in the notification area (right end of the taskbar) after you close the browser or this window,
echo so generation and exports run to the end. To quit, right-click its icon there and choose Quit.
echo Log: %LOCALAPPDATA%\VideoCreator\logs (or the logs folder of VideoCreator:DataDir)
rem Start the built program directly as its own process (not "dotnet run", whose console owns it), from the project folder
rem (its content root: wwwroot, appsettings.json). It opens the actual listening URL, even if the configured port is in use.
start "" /d "%APP_DIR%" "%APP_EXE%" %APP_ARGS%
set "RC=%errorlevel%"
if not "%RC%"=="0" (
  echo [ERROR] VideoCreator could not be started ^(code %RC%^). To diagnose: run.cmd --check
  pause
)
exit /b %RC%

:help
echo Usage: run.cmd [--setup ^| --check] [--with-copilot] [--with-audio-repair] [--assign-roles] [--provision-azure [--azure-location ^<region^>] [--azure-env ^<name^>]] [--skip-azure] [--non-interactive] [--no-start]
echo From Command Prompt or PowerShell, run: .\run.cmd
echo Use the explicit .\ path if cmd does not recognize run.cmd in the current folder.
exit /b 0
:help_fail
echo Usage: run.cmd [--setup ^| --check] [--with-copilot] [--with-audio-repair] [--assign-roles] [--provision-azure [--azure-location ^<region^>] [--azure-env ^<name^>]] [--skip-azure] [--non-interactive] [--no-start]
echo From Command Prompt or PowerShell, run: .\run.cmd
echo Use the explicit .\ path if cmd does not recognize run.cmd in the current folder.
exit /b 2