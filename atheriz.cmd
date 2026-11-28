@echo off
REM Port of atheriz = "atheriz.atheriz:main" — C# Windows analogue
REM Mirrors atheriz/atheriz.py:1559 CLI: start|stop|restart|reload|reset|create|new|test
REM Usage: atheriz.cmd [--help] [start|new|create|...]
REM Engine requires webclient — run build.cmd first on fresh clone
setlocal EnableDelayedExpansion

set "SCRIPT_DIR=%~dp0"
REM strip trailing backslash
if "%SCRIPT_DIR:~-1%"=="\" set "SCRIPT_DIR=%SCRIPT_DIR:~0,-1%"
set "PROJECT_ROOT=%SCRIPT_DIR%"
set "SERVER_PROJ=%PROJECT_ROOT%\src\Atheriz.Server\Atheriz.Server.csproj"
  set "SERVER_DLL_DEBUG=%PROJECT_ROOT%\src\Atheriz.Server\bin\Debug\net11.0\Atheriz.Server.dll"
  set "SERVER_DLL_RELEASE=%PROJECT_ROOT%\src\Atheriz.Server\bin\Release\net11.0\Atheriz.Server.dll"
set "PUBLISH_DLL=%PROJECT_ROOT%\publish\Atheriz.Server.dll"

where dotnet >nul 2>nul
if %errorlevel% neq 0 (
  echo error: dotnet 11.0.100+ required ^(see global.json^) 1>&2
  exit /b 1
)

if "%~1"=="" (
  if exist "%SERVER_DLL_RELEASE%" (
    dotnet "%SERVER_DLL_RELEASE%" --help
    exit /b %errorlevel%
  )
  if exist "%SERVER_DLL_DEBUG%" (
    dotnet "%SERVER_DLL_DEBUG%" --help
    exit /b %errorlevel%
  )
  dotnet run --project "%SERVER_PROJ%" -- --help
  exit /b %errorlevel%
)

REM Prefer DLL to preserve CWD (game folder)
if exist "%SERVER_DLL_RELEASE%" goto :dispatch
if exist "%SERVER_DLL_DEBUG%" goto :dispatch
if exist "%PUBLISH_DLL%" goto :dispatch
goto :no_dll

:dispatch
REM --- webclient staleness check (warnings only, never blocks startup) ---
REM L1: webclient/src newer than staged server copy means run build.cmd
REM L2: this game's staged copy (CWD) differs from server copy means run the server's deploy game verb
REM Entry HTML files embed hashed asset names, so any rebuild changes them.
REM (new/create never warn — they rebuild when stale instead, since
REM scaffolding would otherwise bake stale assets into the new game.)
set "WEBCLIENT_DIR=%PROJECT_ROOT%\webclient"
set "WWWROOT=%PROJECT_ROOT%\src\Atheriz.Server\wwwroot"
set "SRC_HASH_FILE=%WWWROOT%\.webclient-hash"
set "DO_WEB_CHECK="
if /i "%~1"=="start" set "DO_WEB_CHECK=game"
if /i "%~1"=="restart" set "DO_WEB_CHECK=game"
if /i "%~1"=="reload" set "DO_WEB_CHECK=game"
if /i "%~1"=="new" set "DO_WEB_CHECK=src"
if /i "%~1"=="create" set "DO_WEB_CHECK=src"
if not defined DO_WEB_CHECK goto :run_dll
REM L1: same hash inputs as build.cmd
set "SRC_HASH="
for /f "delims=" %%h in ('powershell -NoProfile -Command "$hash=''; $files=@(Get-ChildItem -Recurse -File '%WEBCLIENT_DIR%\src', '%WEBCLIENT_DIR%\fonts', '%WEBCLIENT_DIR%\vite.config.ts', '%WEBCLIENT_DIR%\package.json' -ErrorAction SilentlyContinue | Sort-Object FullName); $sha=[System.Security.Cryptography.SHA256]::Create(); foreach($f in $files){ $bytes=[System.IO.File]::ReadAllBytes($f.FullName); $null=$sha.TransformBlock($bytes,0,$bytes.Length,$null,$null)}; $sha.TransformFinalBlock([byte[]]::new(0),0,0) | Out-Null; [System.BitConverter]::ToString($sha.Hash).Replace('-','').ToLower()"') do set "SRC_HASH=%%h"
if "%SRC_HASH%"=="" goto :web_l1_done
set "STORED_HASH="
if exist "%SRC_HASH_FILE%" set /p STORED_HASH=<"%SRC_HASH_FILE%"
if "%STORED_HASH%"=="" goto :web_l1_stale
if "%STORED_HASH%"=="%SRC_HASH%" goto :web_l1_done
REM tolerate legacy hash files with trailing space (build.cmd used to echo one)
if "%STORED_HASH%"=="%SRC_HASH% " goto :web_l1_done
:web_l1_stale
if "%DO_WEB_CHECK%"=="src" goto :web_rebuild
echo WARNING: webclient sources are newer than the staged server copy. 1>&2
echo   Rebuild with: %PROJECT_ROOT%\build.cmd 1>&2
goto :web_l1_done
:web_rebuild
REM Scaffolding copies wwwroot into the new game folder: a stale stage
REM would bake old assets into the game, so rebuild first instead of
REM warning. A failed rebuild aborts rather than scaffolding stale.
echo webclient sources are newer than the staged server copy -- rebuilding first... 1>&2
call "%PROJECT_ROOT%\build.cmd"
if errorlevel 1 exit /b 1
:web_l1_done
if "%DO_WEB_CHECK%"=="src" goto :run_dll
set "GAME_ASSETS_STALE=0"
call :check_staged_entry "web\static\atheriz_draw\index.html" "%WWWROOT%\atheriz_draw\index.html" draw
call :check_staged_entry "web\static\webclient\index.html" "%WWWROOT%\webclient\index.html" webclient
if "%GAME_ASSETS_STALE%"=="1" (
  REM First built DLL wins, same Release - Debug - publish order :dispatch runs.
  if exist "%SERVER_DLL_RELEASE%" (echo   Refresh this game's copy with: dotnet "%SERVER_DLL_RELEASE%" deploy game --web-root "%CD%\web" 1>&2) else if exist "%SERVER_DLL_DEBUG%" (echo   Refresh this game's copy with: dotnet "%SERVER_DLL_DEBUG%" deploy game --web-root "%CD%\web" 1>&2) else if exist "%PUBLISH_DLL%" (echo   Refresh this game's copy with: dotnet "%PUBLISH_DLL%" deploy game --web-root "%CD%\web" 1>&2)
)
goto :run_dll

:check_staged_entry
if not exist "%~2" exit /b 0
if not exist "%~1" (
  if not exist "web" exit /b 0
  echo WARNING: this game has no staged %~3 entry ^(%~1 missing^). 1>&2
  set "GAME_ASSETS_STALE=1"
  exit /b 0
)
fc /b "%~1" "%~2" >nul 2>nul
if errorlevel 1 (
  echo WARNING: this game's staged %~3 differs from the server copy. 1>&2
  set "GAME_ASSETS_STALE=1"
)
exit /b 0

:run_dll
REM `new` lands the shell in the created game on success, so it runs as a
REM child (never exec); every other verb continues below. Labels (not
REM nested blocks) keep %errorlevel% expansion exact at execution time.
if /i "%~1"=="new" goto :run_new
if exist "%SERVER_DLL_RELEASE%" goto :run_dll_release
if exist "%SERVER_DLL_DEBUG%" goto :run_dll_debug
if exist "%PUBLISH_DLL%" goto :run_dll_publish
goto :no_dll
:run_dll_release
dotnet "%SERVER_DLL_RELEASE%" %*
set "ATHERIZ_RC=%errorlevel%"
if "%ATHERIZ_RC%"=="0" call :cd_after_new %*
exit /b %ATHERIZ_RC%
:run_dll_debug
dotnet "%SERVER_DLL_DEBUG%" %*
set "ATHERIZ_RC=%errorlevel%"
if "%ATHERIZ_RC%"=="0" call :cd_after_new %*
exit /b %ATHERIZ_RC%
:run_dll_publish
dotnet "%PUBLISH_DLL%" %*
set "ATHERIZ_RC=%errorlevel%"
if "%ATHERIZ_RC%"=="0" call :cd_after_new %*
exit /b %ATHERIZ_RC%

:no_dll
echo note: no built Atheriz.Server.dll found — building via dotnet run --project (will be slower) 1>&2
echo hint: run build.cmd to pre-build webclient + engine 1>&2
dotnet run --project "%SERVER_PROJ%" -- %*
set "ATHERIZ_RC=%errorlevel%"
if "%ATHERIZ_RC%"=="0" call :cd_after_new %*
exit /b %ATHERIZ_RC%

:run_new
REM Child-run `new` (never exec): DLL when built, dotnet-run otherwise,
REM then cd into the created game on success.
set "ATHERIZ_RC=0"
if exist "%SERVER_DLL_RELEASE%" goto :run_new_dll
if exist "%SERVER_DLL_DEBUG%" goto :run_new_debug
if exist "%PUBLISH_DLL%" goto :run_new_publish
goto :run_new_project
:run_new_dll
dotnet "%SERVER_DLL_RELEASE%" %*
if errorlevel 1 set "ATHERIZ_RC=1"
goto :after_new_run
:run_new_debug
dotnet "%SERVER_DLL_DEBUG%" %*
if errorlevel 1 set "ATHERIZ_RC=1"
goto :after_new_run
:run_new_publish
dotnet "%PUBLISH_DLL%" %*
if errorlevel 1 set "ATHERIZ_RC=1"
goto :after_new_run
:run_new_project
echo note: no built Atheriz.Server.dll found — building via dotnet run --project (will be slower) 1>&2
echo hint: run build.cmd to pre-build webclient + engine 1>&2
dotnet run --project "%SERVER_PROJ%" -- %*
if errorlevel 1 set "ATHERIZ_RC=1"
goto :after_new_run
:after_new_run
if "%ATHERIZ_RC%"=="0" call :cd_after_new %*
exit /b %ATHERIZ_RC%

:cd_after_new
REM Only `new` moves the shell; every other verb returns immediately.
REM Finds the folder (first bare token after the verb, skipping flags and
REM flag values) and cds there on success. Batch files run by the
REM interactive interpreter share it, so cd persists for the normal
REM `atheriz new <folder>` use. (A `cmd /c` child still cannot move its
REM parent; nothing can fix that.)
if /i not "%~1"=="new" exit /b 0
set "CD_DIR="
set "CD_SKIP="
set "CD_GOT_VERB="
for %%A in (%*) do call :cd_pick "%%~A"
set "CD_GOT_VERB="
set "CD_SKIP="
set "CD_T="
if not defined CD_DIR exit /b 0
if not exist "%CD_DIR%\" exit /b 0
cd /d "%CD_DIR%"
set "CD_DIR="
exit /b 0
:cd_pick
if not defined CD_GOT_VERB (
  set "CD_GOT_VERB=1"
  exit /b 0
)
if defined CD_SKIP (
  set "CD_SKIP="
  exit /b 0
)
if defined CD_DIR exit /b 0
if "%~1"=="--port" (
  set "CD_SKIP=1"
  exit /b 0
)
if "%~1"=="-p" (
  set "CD_SKIP=1"
  exit /b 0
)
if "%~1"=="--host" (
  set "CD_SKIP=1"
  exit /b 0
)
if "%~1"=="--telnet-port" (
  set "CD_SKIP=1"
  exit /b 0
)
set "CD_T=%~1"
if "%CD_T:~0,1%"=="-" exit /b 0
set "CD_DIR=%~1"
exit /b 0

:cd_after_new

:cd_after_new
REM Only `new` moves the shell; every other verb returns immediately.
REM Finds the folder (first bare token after the verb, skipping flags and
REM flag values) and cds there on success. Batch files run by the
REM interactive interpreter share it, so cd persists for the normal
REM `atheriz new <folder>` use. (A `cmd /c` child still cannot move its
REM parent; nothing can fix that.)
if /i not "%~1"=="new" exit /b 0
set "CD_DIR="
set "CD_SKIP="
set "CD_GOT_VERB="
for %%A in (%*) do call :cd_pick "%%~A"
set "CD_GOT_VERB="
set "CD_SKIP="
set "CD_T="
if not defined CD_DIR exit /b 0
if not exist "%CD_DIR%\" exit /b 0
cd /d "%CD_DIR%"
set "CD_DIR="
exit /b 0
:cd_pick
if not defined CD_GOT_VERB (
  set "CD_GOT_VERB=1"
  exit /b 0
)
if defined CD_SKIP (
  set "CD_SKIP="
  exit /b 0
)
if defined CD_DIR exit /b 0
if "%~1"=="--port" (
  set "CD_SKIP=1"
  exit /b 0
)
if "%~1"=="-p" (
  set "CD_SKIP=1"
  exit /b 0
)
if "%~1"=="--host" (
  set "CD_SKIP=1"
  exit /b 0
)
if "%~1"=="--telnet-port" (
  set "CD_SKIP=1"
  exit /b 0
)
set "CD_T=%~1"
if "%CD_T:~0,1%"=="-" exit /b 0
set "CD_DIR=%~1"
exit /b 0
