$ErrorActionPreference = 'Stop'

# Build the FinEdu unified server (authority service + sharing platform) with
# MinGW-w64 gcc (64-bit). The sharing platform sources use unsigned __int128,
# so gcc is required; the authority-c sources are compiled unchanged with a
# symbol prefix header (au_prefix.h) to avoid clashing exports.
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$BuildDir = Join-Path $Here 'build'
$ObjDir = Join-Path $BuildDir 'obj'
$OutExe = Join-Path $BuildDir 'finedu_server_c.exe'
$LocalAuthExe = Join-Path $BuildDir 'finedu-local-auth.exe'

$SharingDir = Join-Path $Here 'sharing'
$AuthorityDir = Join-Path $Here 'authority'
$PrefixHeader = Join-Path $Here 'au_prefix.h'

function Find-Gcc {
    $cmd = Get-Command gcc -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\WinLibs\mingw64\bin\gcc.exe'),
        'C:\mingw64\bin\gcc.exe',
        'C:\msys64\mingw64\bin\gcc.exe'
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) { return $c }
    }
    throw 'gcc not found (MinGW-w64 64-bit is required)'
}

$SqliteDll = $env:SQLITE3_DLL
if (-not $SqliteDll) {
    $SqliteDll = Join-Path $Here 'vendor\sqlite3.dll'
    if (!(Test-Path -LiteralPath $SqliteDll)) {
        $SqliteDll = Get-ChildItem "$env:LOCALAPPDATA\Programs\Python\Python3*\DLLs\sqlite3.dll" -ErrorAction SilentlyContinue |
            Where-Object FullName -NotMatch '-32\\' | Sort-Object FullName -Descending |
            Select-Object -First 1 -ExpandProperty FullName
    }
}
if (!$SqliteDll -or !(Test-Path -LiteralPath $SqliteDll -PathType Leaf)) {
    throw "sqlite3.dll not found: $SqliteDll (set SQLITE3_DLL to override)"
}

$Gcc = Find-Gcc
New-Item -ItemType Directory -Force -Path $ObjDir | Out-Null

$CommonFlags = @('-O2', '-std=c11', '-Wall', '-Wextra', '-Wno-unused-parameter',
                 '-finput-charset=UTF-8', '-fexec-charset=UTF-8')

$SharingSources = @('util.c', 'crypto.c', 'json.c', 'accounts.c', 'sharing.c', 'server.c') |
    ForEach-Object { Join-Path $SharingDir $_ }
$AuthoritySources = @('util.c', 'json.c', 'ed25519.c', 'tokens.c', 'store.c', 'server.c') |
    ForEach-Object { Join-Path $AuthorityDir $_ }

$Objects = @()

function Compile-One([string]$Source, [string]$Tag, [string[]]$Extra) {
    $name = [System.IO.Path]::GetFileNameWithoutExtension($Source)
    $obj = Join-Path $ObjDir ("$Tag" + "_" + $name + '.obj')
    $gccArgs = $CommonFlags + $Extra + @('-c', $Source, '-o', $obj)
    & $Gcc @gccArgs
    if ($LASTEXITCODE -ne 0) { throw "gcc failed for $Source" }
    return $obj
}

# Sharing platform sources (unchanged legacy-compatible build). server.c keeps
# its standalone main() for the test server; rename it here so the unified
# entry point owns main.
foreach ($src in $SharingSources) {
    $extra = @("-I$SharingDir")
    if ([System.IO.Path]::GetFileName($src) -eq 'server.c') {
        $extra += '-Dmain=sharing_test_server_main'
    }
    $Objects += Compile-One $src 'sh' $extra
}
# Authority sources with prefixed symbols.
foreach ($src in $AuthoritySources) {
    $Objects += Compile-One $src 'au' @("-I$AuthorityDir", '-include', $PrefixHeader)
}
# Glue + unified entry point.
$Objects += Compile-One (Join-Path $Here 'authority_glue.c') 'glue' @("-I$Here", "-I$AuthorityDir", '-include', $PrefixHeader)
$Objects += Compile-One (Join-Path $Here 'unified.c') 'uni' @("-I$Here", "-I$SharingDir")

$LinkArgs = @('-o', $OutExe) + $Objects + @($SqliteDll, '-lws2_32', '-lbcrypt', '-lcrypt32', '-lshell32')
& $Gcc @LinkArgs
if ($LASTEXITCODE -ne 0) { throw "gcc link failed with exit code $LASTEXITCODE" }

# Local-only account verifier. It has no socket listener and is not included in
# the remote server package.
$LocalAuthSources = @((Join-Path $SharingDir 'util.c'), (Join-Path $SharingDir 'crypto.c'),
                      (Join-Path $SharingDir 'accounts.c'), (Join-Path $Here 'local\auth.c'))
$LocalObjects = @()
foreach ($src in $LocalAuthSources) {
    $obj = Compile-One $src 'local' @("-I$SharingDir", "-I$(Join-Path $Here 'local')")
    $LocalObjects += $obj
}
$LocalLinkArgs = @('-o', $LocalAuthExe) + $LocalObjects + @($SqliteDll, '-lbcrypt', '-lcrypt32', '-lshell32')
& $Gcc @LocalLinkArgs
if ($LASTEXITCODE -ne 0) { throw "local auth link failed with exit code $LASTEXITCODE" }
Write-Output "built: $LocalAuthExe"

Copy-Item -LiteralPath $SqliteDll -Destination (Join-Path $BuildDir 'sqlite3.dll') -Force
Write-Output "built: $OutExe"
