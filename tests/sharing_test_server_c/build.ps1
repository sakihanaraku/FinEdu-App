$ErrorActionPreference = 'Stop'

# Build the C sharing test server (MinGW-w64 gcc, 64-bit).
# Links directly against sqlite3.dll (no sqlite3.h / import library needed).
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$BuildDir = Join-Path $Here 'build'
$OutExe = Join-Path $BuildDir 'finedu_sharing_test_server_c.exe'

$SqliteDll = $env:SQLITE3_DLL
if (-not $SqliteDll) {
    $SqliteDll = Join-Path $env:LOCALAPPDATA 'Programs\Python\Python314\DLLs\sqlite3.dll'
}
if (-not (Test-Path -LiteralPath $SqliteDll)) {
    throw "sqlite3.dll not found: $SqliteDll (set SQLITE3_DLL to override)"
}

$Gcc = Get-Command gcc -ErrorAction SilentlyContinue
if (-not $Gcc) {
    throw 'gcc not found on PATH (MinGW-w64 64-bit is required)'
}

New-Item -ItemType Directory -Force -Path $BuildDir | Out-Null

$Sources = @('util.c', 'crypto.c', 'json.c', 'accounts.c', 'sharing.c', 'server.c') |
    ForEach-Object { Join-Path $Here "..\..\server-c\sharing\$_" }

$GccArgs = @(
    '-O2', '-std=c11', '-Wall', '-Wextra', '-Wno-unused-parameter',
    '-finput-charset=UTF-8', '-fexec-charset=UTF-8',
    '-o', $OutExe
) + $Sources + @(
    $SqliteDll,
    '-lws2_32', '-lbcrypt', '-lcrypt32', '-lshell32'
)

& $Gcc.Source @GccArgs
if ($LASTEXITCODE -ne 0) {
    throw "gcc failed with exit code $LASTEXITCODE"
}

$OutDll = Join-Path $BuildDir 'sqlite3.dll'
Copy-Item -LiteralPath $SqliteDll -Destination $OutDll -Force

Write-Output "built: $OutExe"
Write-Output "sqlite3.dll copied to: $OutDll"
