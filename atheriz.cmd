@echo off
REM Port of atheriz = "atheriz.atheriz:main" — C# Windows analogue
REM Mirrors atheriz/atheriz.py:1559 CLI: start|stop|restart|reload|reset|create|new|test
REM Usage: atheriz.cmd [--help] [start|new|create|...]
REM Engine requires webclient — run build.cmd first on fresh clone
setlocal DisableDelayedExpansion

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

set "SERVER_DLL=%SERVER_DLL_RELEASE%"
if exist "%SERVER_DLL%" goto :dispatch
if exist "%SERVER_DLL_DEBUG%" set "SERVER_DLL=%SERVER_DLL_DEBUG%"
if exist "%SERVER_DLL%" goto :dispatch
if exist "%PUBLISH_DLL%" set "SERVER_DLL=%PUBLISH_DLL%"
if exist "%SERVER_DLL%" goto :dispatch
dotnet build "%SERVER_PROJ%" -c Release --nologo
if errorlevel 1 exit /b %errorlevel%

:dispatch
if /i not "%~1"=="start" goto :run_dll
set "WEBCLIENT_DIR=%PROJECT_ROOT%\webclient"
set "WWWROOT=%PROJECT_ROOT%\src\Atheriz.Server\wwwroot"
set "SRC_HASH_FILE=%WWWROOT%\.webclient-hash"
if not exist "%WEBCLIENT_DIR%\src\" goto :web_l1_done
if not exist "%SRC_HASH_FILE%" goto :web_l1_stale
if not exist "%WWWROOT%\webclient\index.html" goto :web_l1_stale
if not exist "%WWWROOT%\atheriz_draw\index.html" goto :web_l1_stale
where node >nul 2>nul
if errorlevel 1 goto :web_l1_done
pushd "%WEBCLIENT_DIR%"
if errorlevel 1 goto :web_l1_stale
set "SRC_HASH="
for /f "delims=" %%h in ('node hash-build-inputs.mjs .') do set "SRC_HASH=%%h"
popd
if "%SRC_HASH%"=="" goto :web_l1_stale
set "STORED_HASH="
if exist "%SRC_HASH_FILE%" set /p STORED_HASH=<"%SRC_HASH_FILE%"
if "%STORED_HASH%"=="" goto :web_l1_stale
if "%STORED_HASH%"=="%SRC_HASH%" goto :web_l1_done
REM tolerate legacy hash files with trailing space (build.cmd used to echo one)
if "%STORED_HASH%"=="%SRC_HASH% " goto :web_l1_done
:web_l1_stale
echo WARNING: webclient sources are newer than the staged server copy. 1>&2
echo   Rebuild with: "%PROJECT_ROOT%\build.cmd" 1>&2
:web_l1_done
set "GAME_ASSETS_STALE=0"
call :check_staged_entry "web\static\atheriz_draw\index.html" "%WWWROOT%\atheriz_draw\index.html" draw
call :check_staged_entry "web\static\webclient\index.html" "%WWWROOT%\webclient\index.html" webclient
if "%GAME_ASSETS_STALE%"=="1" echo   Refresh this game's copy with: dotnet "%SERVER_DLL%" deploy game --web-root "%CD%\web" 1>&2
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
if "%~1"=="" goto :help
if /i "%~1"=="new" goto :run_new
dotnet "%SERVER_DLL%" %*
exit /b %errorlevel%
:help
dotnet "%SERVER_DLL%" --help
exit /b %errorlevel%
:run_new
dotnet "%SERVER_DLL%" %*
if not "%errorlevel%"=="0" exit /b %errorlevel%
REM Walk the original arguments once. ENDLOCAL also restores the caller's directory.
set "CD_DIR="
set "CD_LITERAL="
:cd_after_new
shift
if "%~1"=="" goto :cd_done
if defined CD_LITERAL goto :cd_folder
if /i "%~1"=="--help" exit /b 0
if /i "%~1"=="-h" exit /b 0
if /i "%~1"=="-?" exit /b 0
if /i "%~1"=="/h" exit /b 0
if /i "%~1"=="/?" exit /b 0
if "%~1"=="--" goto :cd_literal_args
for %%F in (--port -p --host --telnet-port) do if "%~1"=="%%F" goto :cd_value
for %%F in (--overwrite --force --foreground -f) do if "%~1"=="%%F" goto :cd_bool
set "CD_T=%~1"
if "%CD_T:~0,1%"=="-" goto :cd_after_new
:cd_folder
if not defined CD_DIR set "CD_DIR=%~1"
goto :cd_after_new
:cd_literal_args
set "CD_LITERAL=1"
goto :cd_after_new
:cd_bool
if /i "%~2"=="true" goto :cd_value
if /i not "%~2"=="false" goto :cd_after_new
:cd_value
shift
goto :cd_after_new
:cd_done
if not defined CD_DIR exit /b 0
if not exist "%CD_DIR%\" exit /b 0
endlocal & cd /d "%CD_DIR%"
exit /b 0
