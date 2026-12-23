# Run from PowerShell 7 with the x64 .NET 11 SDK, CMake and MSVC installed.
[CmdletBinding()]
param(
    [string] $WorkDir = (Join-Path ([IO.Path]::GetTempPath()) "pldotnet-$([guid]::NewGuid())"),
    [int] $Port = 55432,
    [ValidateSet('10', '11')]
    [string] $Runtime = '11',
    [ValidateSet('15', '16', '17', '18', '19')]
    [string] $PostgresMajor = '19',
    [ValidateSet('All', 'Build', 'Test')]
    [string] $Phase = 'All'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = Split-Path $PSScriptRoot -Parent
$logs = Join-Path $repo 'logs'
New-Item -ItemType Directory -Path $logs -Force | Out-Null
# Never reuse a database or overwrite a pre-existing PG installation.
if ($Phase -eq 'Test') {
    $WorkDir = (Resolve-Path $WorkDir).Path
} else {
    $WorkDir = (New-Item -ItemType Directory -Path $WorkDir).FullName
}
$pg = Join-Path $WorkDir 'pgsql'
$bin = Join-Path $pg 'bin'
$build = Join-Path $WorkDir 'build'
$data = Join-Path $WorkDir 'data'
$serverLog = Join-Path $logs 'postgres.log'
$env:DOTNET_ROOT = Split-Path (Get-Command dotnet.exe).Source -Parent
$env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
$env:PGCLIENTENCODING = 'UTF8'
$env:PLDOTNET_RUNTIME = $Runtime
$env:PYTHONUTF8 = '1'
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

# Fixed EDB archives, with SHA-256 published next to each archive.
$pgPin = switch ($PostgresMajor) {
    '15' { @{ Version = '15.20'; Archive = 'postgresql-15.20-4-windows-x64-binaries.zip'; Sha256 = '7a46d3448bc08273fad5006a66d3ec1d93ceaf3690ab6a2cf5a3b1de937ec911' } }
    '16' { @{ Version = '16.16'; Archive = 'postgresql-16.16-4-windows-x64-binaries.zip'; Sha256 = '0e826c1a89861d42ebd2cbbb39a98a6ee500e5a4777851b28649351813a9dd96' } }
    '17' { @{ Version = '17.12'; Archive = 'postgresql-17.12-4-windows-x64-binaries.zip'; Sha256 = 'a8cc32b7b87f849fe02f53a07a08f5f3fea1941bd607d347f1454e0502806a08' } }
    '18' { @{ Version = '18.7'; Archive = 'postgresql-18.7-4-windows-x64-binaries.zip'; Sha256 = 'c9bf7cec5fc3943bd89a3212db22d23394b1b14fa021432395bd1cbd05e77347' } }
    '19' { @{ Version = '19.0'; Archive = 'postgresql-19.0-1-windows-x64-binaries.zip'; Sha256 = 'bc397f1e58f018e364262074c2e9d960f6169e7436892dbe6e73313d1bb201ff' } }
}

function Assert-PostgresTarget {
    $program = Join-Path $bin 'pg_config.exe'
    $actual = & $program --version
    if ($LASTEXITCODE -ne 0 -or $actual -cne "PostgreSQL $($pgPin.Version)") {
        throw "PGROOT does not contain the pinned PostgreSQL $($pgPin.Version)"
    }
}

function Build-Extension {
    $archive = $pgPin.Archive
    $zip = Join-Path $WorkDir $archive
    $url = "https://get.enterprisedb.com/postgresql/$archive"
    $digest = $pgPin.Sha256
    Invoke-Logged 'download' 'curl.exe' @('-fsSL', '--retry', '2', '--connect-timeout', '15',
        '--max-time', '120', '-o', $zip, $url)
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $digest) {
        throw 'PostgreSQL archive checksum mismatch'
    }
    Invoke-Logged 'download' 'tar.exe' @('-xf', $zip, '-C', $WorkDir)
    if ($PostgresMajor -ne '19') { Assert-PostgresTarget }
    Invoke-Logged 'versions' "$bin\pg_config.exe" @('--version')
    Invoke-Logged 'versions' 'dotnet.exe' @('--info')
    Invoke-Logged 'build' 'cmake.exe' @('-S', $repo, '-B', $build, '-A', 'x64',
        "-DPGROOT=$pg", "-DDOTNET_ROOT=$env:DOTNET_ROOT")
    Invoke-Logged 'build' 'cmake.exe' @('--build', $build, '--config', 'Release', '--parallel')
    $stage = Join-Path $WorkDir 'stage'
    Invoke-Logged 'build' 'cmake.exe' @('--install', $build, '--config', 'Release', '--prefix', $stage)
    $package = Join-Path $logs 'pldotnet-win-x64.zip'
    Compress-Archive -Path "$stage\*" -DestinationPath $package -Force
    Invoke-Logged 'package' 'python.exe' @('scripts/check-package.py', $package, 'windows')
    Expand-Archive -Path $package -DestinationPath $pg -Force
    Invoke-Logged 'versions' 'dotnet.exe' @('list', 'dotnet_src/PlDotNET.csproj', 'package', '--include-transitive', '--no-restore')
}

function Test-Extension {
    if ($PostgresMajor -ne '19') { Assert-PostgresTarget }
    if (Test-Path $data) { throw "Refusing to use an existing data directory $data" }
    Invoke-Logged 'initdb' "$bin\initdb.exe" @('-D', $data, '-U', 'postgres', '-A', 'trust', '-E', 'UTF8', '--no-locale')
    try {
        # No pipeline here. A long-lived child on Windows can inherit the
        # pipe handles and keep PowerShell waiting after pg_ctl has exited.
        $env:PLDOTNET_CACHE_KEY = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
        $start = [Diagnostics.ProcessStartInfo]::new("$bin\pg_ctl.exe")
        $start.UseShellExecute = $false
        foreach ($item in @('-D', $data, '-l', $serverLog, '-o',
            "-p $Port -c listen_addresses=127.0.0.1", '-w', 'start')) {
            $start.ArgumentList.Add($item)
        }
        $process = [Diagnostics.Process]::Start($start)
        try {
            if (!$process.WaitForExit(90000)) { throw 'pg_ctl start timed out' }
            if ($process.ExitCode -ne 0) { throw "pg_ctl start failed with code $($process.ExitCode)" }
        }
        finally {
            $process.Dispose()
        }
        $env:PGHOST = '127.0.0.1'
        $env:PGPORT = "$Port"
        $env:PGUSER = 'postgres'
        $env:PGDATABASE = 'postgres'
        Invoke-Logged 'tests' 'python.exe' @('scripts/verify.py', "$pg\lib\pldotnet-managed", $Runtime, '--postgres-major', $PostgresMajor, '--xunit')
        Invoke-Logged 'cache' 'python.exe' @('scripts/test-cache.py', $data)
        if ($PostgresMajor -eq '19') {
            Invoke-Logged 'benchmarks' 'python.exe' @('scripts/benchmark.py', "$pg\lib\pldotnet-managed", $Runtime)
        }
    }
    finally {
        if (Test-Path "$data\postmaster.pid") {
            Invoke-Logged 'server' "$bin\pg_ctl.exe" @('-D', $data, '-m', 'fast', '-w', 'stop')
        }
    }
}

Push-Location $repo
try {
    if ($Phase -ne 'Test') { Build-Extension }
    if ($Phase -ne 'Build') { Test-Extension }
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
