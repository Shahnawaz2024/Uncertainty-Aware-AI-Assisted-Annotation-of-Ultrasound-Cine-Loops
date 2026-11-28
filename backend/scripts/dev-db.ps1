[CmdletBinding()]
param(
    [ValidateSet("start", "stop", "status")]
    [string] $Action = "status"
)

$ErrorActionPreference = "Stop"

function Find-PostgresBin {
    if ($env:ECHOWAVE_PG_BIN) {
        return $env:ECHOWAVE_PG_BIN
    }

    $pgCtl = Get-Command pg_ctl.exe -ErrorAction SilentlyContinue
    if ($pgCtl) {
        return Split-Path -Parent $pgCtl.Source
    }

    $standard = Join-Path $env:ProgramFiles "PostgreSQL\16\bin"
    if (Test-Path -LiteralPath (Join-Path $standard "pg_ctl.exe")) {
        return $standard
    }

    $portable = Join-Path $env:LOCALAPPDATA "EchoWave\postgres-16.16\bin"
    if (Test-Path -LiteralPath (Join-Path $portable "pg_ctl.exe")) {
        return $portable
    }

    throw "PostgreSQL 16 was not found. Install it, add its bin directory to PATH, or set ECHOWAVE_PG_BIN."
}

$pgBin = Find-PostgresBin
$pgCtl = Join-Path $pgBin "pg_ctl.exe"
$defaultData = Join-Path $env:LOCALAPPDATA "EchoWave\pgdata16"
$installerData = Join-Path $env:ProgramFiles "PostgreSQL\16\data"
$data = if ($env:ECHOWAVE_PG_DATA) {
    $env:ECHOWAVE_PG_DATA
} elseif (Test-Path -LiteralPath (Join-Path $installerData "PG_VERSION")) {
    $installerData
} else {
    $defaultData
}
$log = Join-Path $env:LOCALAPPDATA "EchoWave\postgres16.log"

if (-not (Test-Path -LiteralPath (Join-Path $data "PG_VERSION"))) {
    throw "No PostgreSQL cluster exists at '$data'. Initialize it with initdb.exe, or set ECHOWAVE_PG_DATA to an existing PostgreSQL 16 data directory."
}

switch ($Action) {
    "start" {
        & $pgCtl -D $data status *> $null
        if ($LASTEXITCODE -eq 0) {
            Write-Output "PostgreSQL is already running."
            break
        }

        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $log) | Out-Null
        & $pgCtl -D $data -l $log -o "-c listen_addresses=localhost -p 5432" -w start
        if ($LASTEXITCODE -ne 0) { throw "PostgreSQL failed to start (exit code $LASTEXITCODE)." }
    }
    "stop" {
        & $pgCtl -D $data -w stop
        if ($LASTEXITCODE -ne 0) { throw "PostgreSQL failed to stop (exit code $LASTEXITCODE)." }
    }
    "status" {
        & $pgCtl -D $data status
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}
