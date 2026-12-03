#Requires -Version 5.1
<#
.SYNOPSIS
    AtheriZ game server launcher (start|stop|restart|reload|reset|create|new|test …).

.DESCRIPTION
    PowerShell port of atheriz.sh (which ports atheriz.atheriz:main).
    Prefers the built Atheriz.Server.dll so the game folder (current
    directory) is preserved; falls back to `dotnet run --project` when
    nothing is built yet. Engine requires webclient — run build.ps1
    first on a fresh clone.

    Webclient staleness handling:
      L1: webclient/src newer than the staged server copy (wwwroot).
          Start warns without blocking. New, restart, reset and reload
          refresh the webclient through the server.
      L2: this game's staged copy (CWD/web/static) differs from wwwroot
          -> dotnet <server.dll> deploy game --web-root "<game>/web".
    L2 compares the entry HTML files: they embed the hashed asset
    names, so any rebuild changes them.

    Runs on Windows PowerShell 5.1 and PowerShell 7+.

.NOTES
    House rule (same as build.ps1): status lines use Write-Output and
    flow to stdout uncaptured; errors use [Console]::Error so
    `2>`-style redirection keeps working; the process exit code is the
    only return channel ($script:AtherizExitCode, never captured calls).

    Hash note: atheriz.sh hashes 6 inputs (src + fonts + vite.config.ts +
    package.json + package-lock.json + tsconfig.json) with a
    hash-of-hashes. On Windows the staged hash file is written by
    build.cmd/build.ps1 (4 inputs: src + fonts + vite.config.ts +
    package.json, raw SHA256 concat), so this script uses the same
    4-input raw hash — computed by the same snippet, so all Windows
    scripts agree byte-for-byte. Lockfile/tsconfig-only changes
    therefore do not trigger the warning; everything else behaves
    exactly like atheriz.sh.
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $Remaining
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:AtherizExitCode = 0

function Write-Stderr {
    param([Parameter(Mandatory = $true)][string] $Message)
    [Console]::Error.WriteLine($Message)
}

function Fail-Run {
    param([Parameter(Mandatory = $true)][int] $Code)
    $script:AtherizExitCode = $Code
}

function Test-WebSrcStale {
    <#
    .SYNOPSIS
        $true when webclient sources differ from the last staged build.
    .DESCRIPTION
        Compares the same content hash the build scripts record. Node.js
        is optional when starting the server with prebuilt assets.
    #>
    param(
        [Parameter(Mandatory = $true)][string] $WebclientDir,
        [Parameter(Mandatory = $true)][string] $Wwwroot,
        [Parameter(Mandatory = $true)][string] $SrcHashFile
    )

    if (-not (Test-Path (Join-Path $WebclientDir 'src') -PathType Container)) {
        return $false
    }
    if (-not (Test-Path $SrcHashFile -PathType Leaf)) {
        return $true
    }
    if (-not (Test-Path (Join-Path $Wwwroot 'atheriz_draw/index.html') -PathType Leaf)) {
        return $true
    }
    if ($null -eq (Get-Command node -ErrorAction SilentlyContinue)) {
        return $false
    }
    $current = & node (Join-Path $WebclientDir 'hash-build-inputs.mjs') $WebclientDir
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrEmpty($current)) {
        return $true
    }
    try {
        $stored = [System.IO.File]::ReadAllText($SrcHashFile)
    }
    catch {
        return $true
    }
    # Whitespace-stripped: unreadable/empty counts as stale, and legacy
    # trailing-space hash files compare clean.
    $stored = $stored.Trim()
    if ([string]::IsNullOrEmpty($stored)) {
        return $true
    }
    return ($stored -cne $current)
}

function Test-StagedEntry {
    <#
    .SYNOPSIS
        $true (stale) when the game's staged copy needs refreshing.
    .DESCRIPTION
        $GameEntry = game copy, $Reference = wwwroot reference, $Label
        for messages. Warns (does not throw) when stale.
    #>
    param(
        [Parameter(Mandatory = $true)][string] $GameEntry,
        [Parameter(Mandatory = $true)][string] $Reference,
        [Parameter(Mandatory = $true)][string] $Label
    )

    if (-not (Test-Path $Reference -PathType Leaf)) {
        return $false
    }
    if (-not (Test-Path $GameEntry -PathType Leaf)) {
        if (-not (Test-Path './web' -PathType Container)) {
            return $false
        }
        Write-Stderr "WARNING: this game has no staged $Label entry ($GameEntry missing)."
        return $true
    }
    # Resolve against the PowerShell location, not the process CWD:
    # Push-Location does not move [Environment]::CurrentDirectory, so
    # .NET APIs would resolve a game-relative path against the wrong
    # directory (Test-Path above is provider-based and unaffected).
    $gameFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($GameEntry)
    $refFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Reference)
    try {
        $a = [System.IO.File]::ReadAllBytes($gameFull)
        $b = [System.IO.File]::ReadAllBytes($refFull)
        $same = ($a.Length -eq $b.Length)
        if ($same) {
            $same = [System.Linq.Enumerable]::SequenceEqual($a, $b)
        }
    }
    catch {
        return $false
    }
    if (-not $same) {
        Write-Stderr "WARNING: this game's staged $Label differs from the server copy."
        return $true
    }
    return $false
}

function Move-ToNewGame {
    <#
    .SYNOPSIS
        cd into a freshly created game folder after a successful `new`.
    .DESCRIPTION
        Only the `new` verb moves the location, and only on success. The
        folder is the first bare token after the verb (flags and flag
        values skipped). Set-Location in a script persists for the
        interactive caller, so `./atheriz.ps1 new <folder>` lands there.
    #>
    param([string[]] $ServerArgs)

    if (($null -eq $ServerArgs) -or ($ServerArgs.Count -lt 2)) {
        return
    }
    if ($ServerArgs[0].ToLowerInvariant() -ne 'new') {
        return
    }
    $valueFlags = @('--port', '-p', '--host', '--telnet-port')
    $booleanFlags = @('--overwrite', '--force', '--foreground', '-f')
    $skip = ''
    $dir = ''
    $literal = $false
    foreach ($a in $ServerArgs[1..($ServerArgs.Count - 1)]) {
        if ($skip -eq 'value') { $skip = ''; continue }
        if ($skip -eq 'bool') {
            $skip = ''
            if ($a -in @('true', 'false')) { continue }
        }
        if (-not $literal) {
            if ($a -in @('--help', '-h', '-?', '/h', '/?')) { return }
            if ($a -eq '--') { $literal = $true; continue }
            if ($a -in $valueFlags) { $skip = 'value'; continue }
            if ($a -in $booleanFlags) { $skip = 'bool'; continue }
            if ($a.StartsWith('-')) { continue }
        }
        if ($dir -eq '') { $dir = $a }
    }
    if (($dir -ne '') -and (Test-Path $dir -PathType Container)) {
        Set-Location $dir
    }
}

function Invoke-Atheriz {
    <#
    .SYNOPSIS
        Main launcher flow. Never call with $x = ... (see .NOTES).
    #>
    param([string[]] $ServerArgs)

    if ($PSScriptRoot) {
        $projectRoot = $PSScriptRoot
    }
    else {
        $projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
    }
    $serverProj = Join-Path $projectRoot 'src/Atheriz.Server/Atheriz.Server.csproj'
    $serverDllDebug = Join-Path $projectRoot 'src/Atheriz.Server/bin/Debug/net11.0/Atheriz.Server.dll'
    $serverDllRelease = Join-Path $projectRoot 'src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll'
    $publishDll = Join-Path $projectRoot 'publish/Atheriz.Server.dll'

    if ($null -eq (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Stderr 'error: dotnet SDK 11.0.100+ required (see global.json, dotnet --version)'
        Fail-Run 1
        return
    }

    $dlls = @($serverDllRelease, $serverDllDebug, $publishDll)
    $haveDll = $false
    foreach ($d in $dlls) {
        if (Test-Path $d -PathType Leaf) {
            $haveDll = $true
            break
        }
    }

    $webclientDir = Join-Path $projectRoot 'webclient'
    $wwwroot = Join-Path $projectRoot 'src/Atheriz.Server/wwwroot'
    $srcHashFile = Join-Path $wwwroot '.webclient-hash'

    # --- webclient staleness handling (mirrors atheriz.sh) ---
    $verb = ''
    if (($null -ne $ServerArgs) -and ($ServerArgs.Count -gt 0)) {
        $verb = $ServerArgs[0].ToLowerInvariant()
    }
    if ($verb -eq 'start') {
        if (Test-WebSrcStale -WebclientDir $webclientDir -Wwwroot $wwwroot -SrcHashFile $srcHashFile) {
            Write-Stderr 'WARNING: webclient sources are newer than the staged server copy.'
            Write-Stderr "  Rebuild with: $projectRoot\build.ps1  (build.cmd also works)"
        }
        $gameAssetsStale = $false
        if (Test-StagedEntry -GameEntry './web/static/atheriz_draw/index.html' -Reference (Join-Path $wwwroot 'atheriz_draw/index.html') -Label 'draw') {
            $gameAssetsStale = $true
        }
        if (Test-StagedEntry -GameEntry './web/static/webclient/index.html' -Reference (Join-Path $wwwroot 'webclient/index.html') -Label 'webclient') {
            $gameAssetsStale = $true
        }
        if ($gameAssetsStale) {
            foreach ($d in $dlls) {
                if (Test-Path $d -PathType Leaf) {
                    $cwd = (Get-Location).Path
                    Write-Stderr "  Refresh this game's copy with: dotnet `"$d`" deploy game --web-root `"$cwd/web`""
                    break
                }
            }
        }
    }
    elseif ($verb -eq 'create') {
        if (Test-WebSrcStale -WebclientDir $webclientDir -Wwwroot $wwwroot -SrcHashFile $srcHashFile) {
            Write-Stderr 'webclient sources are newer than the staged server copy — rebuilding first...'
            $buildPs1 = Join-Path $projectRoot 'build.ps1'
            & $buildPs1
            if ($LASTEXITCODE -ne 0) {
                Fail-Run $LASTEXITCODE
                return
            }
        }
    }

    if ($haveDll) {
        # Built DLL exists: run it directly so its stderr surfaces (no
        # silent fallback). Fall back to dotnet-run only when nothing is
        # built yet.
        foreach ($d in $dlls) {
            if (Test-Path $d -PathType Leaf) {
                if (($null -eq $ServerArgs) -or ($ServerArgs.Count -eq 0)) {
                    & dotnet $d --help
                }
                else {
                    & dotnet $d @ServerArgs
                }
                Fail-Run $LASTEXITCODE
                if ($script:AtherizExitCode -eq 0) {
                    Move-ToNewGame -ServerArgs $ServerArgs
                }
                return
            }
        }
    }

    Write-Stderr 'note: no built Atheriz.Server.dll found — building via dotnet run --project (will be slower)'
    Write-Stderr 'hint: run .\build.ps1 to pre-build webclient + engine'
    if (($null -eq $ServerArgs) -or ($ServerArgs.Count -eq 0)) {
        & dotnet run --project $serverProj -- --help
    }
    else {
        & dotnet run --project $serverProj -- @ServerArgs
    }
    Fail-Run $LASTEXITCODE
    if ($script:AtherizExitCode -eq 0) {
        Move-ToNewGame -ServerArgs $ServerArgs
    }
    return
}

if ($MyInvocation.InvocationName -ne '.') {
    Invoke-Atheriz -ServerArgs $Remaining
    exit $script:AtherizExitCode
}
