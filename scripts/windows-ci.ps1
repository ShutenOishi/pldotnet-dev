# Run from PowerShell 7 with the x64 .NET 11 SDK, CMake and MSVC installed.
[CmdletBinding()]
param(
    [string] $WorkDir = (Join-Path ([IO.Path]::GetTempPath()) "pldotnet-$([guid]::NewGuid())"),
    [int] $Port = 55432
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = Split-Path $PSScriptRoot -Parent
$logs = Join-Path $repo 'logs'
New-Item -ItemType Directory -Path $logs -Force | Out-Null
# Never reuse a database or overwrite a pre-existing PG installation.
$WorkDir = (New-Item -ItemType Directory -Path $WorkDir).FullName
$pg = Join-Path $WorkDir 'pgsql'
$bin = Join-Path $pg 'bin'
$build = Join-Path $WorkDir 'build'
$data = Join-Path $WorkDir 'data'
$serverLog = Join-Path $logs 'postgres.log'
$env:DOTNET_ROOT = Split-Path (Get-Command dotnet.exe).Source -Parent
$env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
$env:PGCLIENTENCODING = 'UTF8'
$env:PATH = "$bin;$env:PATH"
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

function Invoke-Logged([string] $Log, [string] $Program, [string[]] $ArgumentList) {
    $file = Join-Path $logs "$Log.log"
    "> $Program $ArgumentList" | Tee-Object -FilePath $file -Append
    & $Program @ArgumentList 2>&1 | Tee-Object -FilePath $file -Append
    if ($LASTEXITCODE -ne 0) {
        throw "$Program exited with code $LASTEXITCODE. See $file"
    }
}

Push-Location $repo
try {
    $archive = 'postgresql-19.0-1-windows-x64-binaries.zip'
    $zip = Join-Path $WorkDir $archive
    $url = "https://get.enterprisedb.com/postgresql/$archive"
    # Published by EDB at the same URL with .sha256 appended.
    $digest = 'bc397f1e58f018e364262074c2e9d960f6169e7436892dbe6e73313d1bb201ff'
    Invoke-Logged 'download' 'curl.exe' @('-fsSL', '--retry', '3', '-o', $zip, $url)
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $digest) {
        throw 'PostgreSQL archive checksum mismatch'
    }
    Invoke-Logged 'download' 'tar.exe' @('-xf', $zip, '-C', $WorkDir)
    Invoke-Logged 'versions' "$bin\pg_config.exe" @('--version')
    Invoke-Logged 'versions' 'dotnet.exe' @('--info')
    Invoke-Logged 'build' 'cmake.exe' @('-S', $repo, '-B', $build, '-A', 'x64',
        "-DPGROOT=$pg", "-DDOTNET_ROOT=$env:DOTNET_ROOT")
    Invoke-Logged 'build' 'cmake.exe' @('--build', $build, '--config', 'Release', '--parallel')
    Invoke-Logged 'build' 'cmake.exe' @('--install', $build, '--config', 'Release', '--prefix', $pg)
    Invoke-Logged 'versions' 'dotnet.exe' @('list', 'dotnet_src/PlDotNET.csproj', 'package', '--include-transitive', '--no-restore')

    Invoke-Logged 'initdb' "$bin\initdb.exe" @('-D', $data, '-U', 'postgres', '-A', 'trust', '-E', 'UTF8', '--no-locale')
    try {
        Invoke-Logged 'server' "$bin\pg_ctl.exe" @('-D', $data, '-l', $serverLog, '-o',
            "-p $Port -c listen_addresses=127.0.0.1", '-w', 'start')
        Invoke-Logged 'smoke' "$bin\psql.exe" @('-X', '-w', '-h', '127.0.0.1', '-p', "$Port",
            '-U', 'postgres', '-d', 'postgres', '-v', 'ON_ERROR_STOP=1', '-f', 'tests/smoke.sql')
    }
    finally {
        if (Test-Path "$data\postmaster.pid") {
            Invoke-Logged 'server' "$bin\pg_ctl.exe" @('-D', $data, '-m', 'fast', '-w', 'stop')
        }
    }
}
catch {
    $_.Exception.Message | Out-File (Join-Path $logs 'failure.log')
    if (Test-Path $serverLog) {
        Get-Content $serverLog -Tail 80
    }
    throw
}
finally {
    Pop-Location
}
