@echo off
REM Build webclient (only if webclient/src changed) + .NET engine
REM Mirrors build.sh incremental logic — standalone, webclient required
setlocal

set "SCRIPT_DIR=%~dp0"
if "%SCRIPT_DIR:~-1%"=="\" set "SCRIPT_DIR=%SCRIPT_DIR:~0,-1%"
set "WEBCLIENT_DIR=%SCRIPT_DIR%\webclient"
set "DEST_WWWROOT=%SCRIPT_DIR%\src\Atheriz.Server\wwwroot"
set "SRC_HASH_FILE=%DEST_WWWROOT%\.webclient-hash"
set "XTERM_REVISION_FILE=%DEST_WWWROOT%\.xterm-overlay-revision"
set "FORCE=0"
set "SRC_DIST=%WEBCLIENT_DIR%\dist"
for %%a in (%*) do (
  if "%%a"=="--force" set "FORCE=1"
  if "%%a"=="-f" set "FORCE=1"
  if "%%a"=="--help" goto :usage
  if "%%a"=="-h" goto :usage
)
goto :main

:usage
echo Usage: %~nx0 [--force] [--help]
echo   --force  force rebuild of webclient even if unchanged
echo   --help   show this help
exit /b 0

:main
if not exist "%WEBCLIENT_DIR%\package.json" (
  echo error: webclient\package.json not found at %WEBCLIENT_DIR% 1>&2
  exit /b 1
)
where node >nul 2>nul
if %errorlevel% neq 0 (
  echo error: node ^>=18 required 1>&2
  exit /b 1
)
where npm >nul 2>nul
if %errorlevel% neq 0 (
  echo error: npm required 1>&2
  exit /b 1
)
where dotnet >nul 2>nul
if %errorlevel% neq 0 (
  echo error: dotnet 11.0.100+ required 1>&2
  exit /b 1
)

REM --- compute hash of webclient/src + fonts + config ---
REM Paths reach PowerShell through the environment ($env:HASH_*), never
REM pasted into the command text: quotes, %, !, & and spaces in the repo
REM path stay harmless.
set "HASH_SRC_DIR=%WEBCLIENT_DIR%\src"
set "HASH_FONTS_DIR=%WEBCLIENT_DIR%\fonts"
set "HASH_PUBLIC_DIR=%WEBCLIENT_DIR%\public"
set "HASH_DRAW_HTML=%WEBCLIENT_DIR%\index.html"
set "HASH_TERMINAL_HTML=%WEBCLIENT_DIR%\webclient\index.html"
set "HASH_VITE_CONFIG=%WEBCLIENT_DIR%\vite.config.ts"
set "HASH_PACKAGE_JSON=%WEBCLIENT_DIR%\package.json"
set "SRC_HASH="
for /f "delims=" %%h in ('powershell -NoProfile -Command "$hash=''; $files=@(Get-Item -LiteralPath $env:HASH_VITE_CONFIG, $env:HASH_PACKAGE_JSON, $env:HASH_DRAW_HTML, $env:HASH_TERMINAL_HTML -ErrorAction SilentlyContinue; Get-ChildItem -LiteralPath $env:HASH_SRC_DIR, $env:HASH_FONTS_DIR, $env:HASH_PUBLIC_DIR -Recurse -File -ErrorAction SilentlyContinue) | Sort-Object FullName; $sha=[System.Security.Cryptography.SHA256]::Create(); foreach($f in $files){ $bytes=[System.IO.File]::ReadAllBytes($f.FullName); $null=$sha.TransformBlock($bytes,0,$bytes.Length,$null,$null)}; $sha.TransformFinalBlock([byte[]]::new(0),0,0) | Out-Null; [System.BitConverter]::ToString($sha.Hash).Replace('-','').ToLower()"') do set "SRC_HASH=%%h"

if "%SRC_HASH%"=="" (
  echo error: failed to compute webclient/src hash 1>&2
  exit /b 1
)

set "XTERM_REVISION="
for /f "delims=" %%r in ('node "%WEBCLIENT_DIR%\scripts\sync-xterm-overlay.mjs" --revision') do set "XTERM_REVISION=%%r"
if "%XTERM_REVISION%"=="" (
  echo error: failed to look up the xterm.js overlay branch 1>&2
  exit /b 1
)
set "STORED_XTERM_REVISION="
if exist "%XTERM_REVISION_FILE%" set /p STORED_XTERM_REVISION=<"%XTERM_REVISION_FILE%"

set "NEED_WEB_BUILD=1"
if "%FORCE%"=="0" if exist "%SRC_HASH_FILE%" call :webclient_hash_matches
if "%FORCE%"=="1" set "NEED_WEB_BUILD=1"
if not "%STORED_XTERM_REVISION%"=="%XTERM_REVISION%" set "NEED_WEB_BUILD=1"
if not exist "%SRC_HASH_FILE%" set "NEED_WEB_BUILD=1"
if not exist "%DEST_WWWROOT%\webclient\index.html" set "NEED_WEB_BUILD=1"
dir /b "%DEST_WWWROOT%\assets\webclient-*.js" >nul 2>nul
if %errorlevel% neq 0 set "NEED_WEB_BUILD=1"

if "%NEED_WEB_BUILD%"=="0" (
  echo Webclient unchanged ^(%SRC_HASH%^) — skipping vite build
) else (
  echo Webclient changed ^(%SRC_HASH%^) — rebuilding...
  pushd "%WEBCLIENT_DIR%"
  call npm ci --silent
  if errorlevel 1 call npm install
  call npm run build
  if errorlevel 1 (
    echo error: vite build failed 1>&2
    popd
    exit /b 1
  )
  popd

  if not exist "%SRC_DIST%" (
    echo error: vite build did not produce %SRC_DIST% 1>&2
    exit /b 1
  )
  if not exist "%DEST_WWWROOT%" mkdir "%DEST_WWWROOT%"
  REM clean old
  if exist "%DEST_WWWROOT%\assets" rmdir /s /q "%DEST_WWWROOT%\assets%"
  if exist "%DEST_WWWROOT%\atheriz_draw" rmdir /s /q "%DEST_WWWROOT%\atheriz_draw"
  if exist "%SRC_DIST%\gfonts" if exist "%DEST_WWWROOT%\gfonts" rmdir /s /q "%DEST_WWWROOT%\gfonts%"
  if exist "%SRC_DIST%\chafa.wasm" del /q "%DEST_WWWROOT%\chafa.wasm" 2>nul

  xcopy /E /Y /I "%SRC_DIST%\assets" "%DEST_WWWROOT%\assets\" >nul
  if exist "%WEBCLIENT_DIR%\fonts" xcopy /E /Y /I "%WEBCLIENT_DIR%\fonts" "%DEST_WWWROOT%\fonts\" >nul
  if not exist "%DEST_WWWROOT%\webclient" mkdir "%DEST_WWWROOT%\webclient"
  copy /Y "%SRC_DIST%\webclient\index.html" "%DEST_WWWROOT%\webclient\index.html" >nul
  if not exist "%DEST_WWWROOT%\atheriz_draw" mkdir "%DEST_WWWROOT%\atheriz_draw"
  copy /Y "%SRC_DIST%\index.html" "%DEST_WWWROOT%\atheriz_draw\index.html" >nul
  REM Stable server-log viewer name for the landing page (hashed names
  REM change per build, same as chafa.wasm above). It lives next to its
  REM hashed chunk neighbors so their relative imports keep resolving.
  for %%f in ("%SRC_DIST%\assets\serverlog-*.js") do copy /Y "%%f" "%DEST_WWWROOT%\assets\serverlog.js" >nul 2>nul
  if exist "%SRC_DIST%\chafa.wasm" (
    copy /Y "%SRC_DIST%\chafa.wasm" "%DEST_WWWROOT%\chafa.wasm" >nul
  ) else (
    for %%f in ("%SRC_DIST%\assets\chafa-*.wasm") do copy /Y "%%f" "%DEST_WWWROOT%\chafa.wasm" >nul 2>nul
  )
  if exist "%SRC_DIST%\gfonts" xcopy /E /Y /I "%SRC_DIST%\gfonts" "%DEST_WWWROOT%\gfonts\" >nul

  copy /Y "%WEBCLIENT_DIR%\node_modules\.xterm-overlay-revision" "%XTERM_REVISION_FILE%" >nul
  if errorlevel 1 exit /b 1
  echo %SRC_HASH%>"%SRC_HASH_FILE%"
  REM no space before the redirect above: a trailing space would land in the
  REM hash file and break the unchanged-skip comparison on the next run
  echo Webclient deployed to %DEST_WWWROOT%
)

echo Building .NET...
dotnet build "%SCRIPT_DIR%\Atheriz.sln" -c Release
if %errorlevel% neq 0 exit /b %errorlevel%

if "%NEED_WEB_BUILD%"=="0" (
  echo Build complete — webclient unchanged + engine built
) else (
  echo Build complete — webclient rebuilt + engine built
)
echo Run atheriz.cmd --help
exit /b 0

:webclient_hash_matches
REM Unchanged when the stored hash matches AND both deployed index pages
REM and a hashed webclient bundle are present. A subroutine rather than a
REM parenthesised block: each line expands %STORED_HASH% at execution time,
REM so no delayed expansion (and no `!` corruption) is needed.
set "STORED_HASH="
set /p STORED_HASH=<"%SRC_HASH_FILE%"
if not "%STORED_HASH%"=="%SRC_HASH%" exit /b 0
if not exist "%DEST_WWWROOT%\webclient\index.html" exit /b 0
if not exist "%DEST_WWWROOT%\atheriz_draw\index.html" exit /b 0
dir /b "%DEST_WWWROOT%\assets\webclient-*.js" >nul 2>nul
if errorlevel 1 exit /b 0
set "NEED_WEB_BUILD=0"
exit /b 0
