$ErrorActionPreference = 'Stop'

# Build the C authority service with MSVC (cl.exe, 64-bit).
#
# The toolchain (MSVC toolset + Windows SDK) is located directly on disk, so the
# script does not rely on vcvars64.bat / vswhere / reg.exe and works in restricted
# shells. Override with environment variables MSVC_DIR (folder containing cl.exe
# at bin\Hostx64\x64) and WINSDK_VERSION if needed.
#
# sqlite3.dll is loaded at run time from SQLITE3_DLL or from the executable directory.
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
$BuildDir = Join-Path $Here 'build'
$ObjDir = Join-Path $BuildDir 'obj'
$OutExe = Join-Path $BuildDir 'finedu_authority_c.exe'

function Test-Pe64([string]$Path) {
    try {
        $fs = [System.IO.File]::OpenRead($Path)
        try {
            $br = New-Object System.IO.BinaryReader($fs)
            if ($fs.Length -lt 0x40) { return $false }
            $fs.Seek(0x3C, 'Begin') | Out-Null
            $peOffset = $br.ReadInt32()
            if ($peOffset -lt 0 -or ($peOffset + 6) -gt $fs.Length) { return $false }
            $fs.Seek($peOffset, 'Begin') | Out-Null
            if ($br.ReadUInt32() -ne 0x00004550) { return $false }
            return ($br.ReadUInt16() -eq 0x8664)
        } finally { $fs.Close() }
    } catch { return $false }
}

function Find-SqliteDll {
    if ($env:SQLITE3_DLL) {
        if (-not (Test-Path -LiteralPath $env:SQLITE3_DLL)) {
            throw "sqlite3.dll not found: $env:SQLITE3_DLL (from SQLITE3_DLL)"
        }
        if (-not (Test-Pe64 $env:SQLITE3_DLL)) {
            throw "sqlite3.dll is not a 64-bit (x64) DLL: $env:SQLITE3_DLL"
        }
        return $env:SQLITE3_DLL
    }
    $candidates = @()
    $local = Join-Path $env:LOCALAPPDATA 'Programs\Python'
    if (Test-Path -LiteralPath $local) {
        $candidates += Get-ChildItem -LiteralPath $local -Directory -Filter 'Python3*' |
            Where-Object { $_.Name -notmatch '-32$' } |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName 'DLLs\sqlite3.dll' }
    }
    $candidates += @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Python\Python314\DLLs\sqlite3.dll'),
        'C:/Python314/DLLs/sqlite3.dll',
        'C:/Python312/DLLs/sqlite3.dll'
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c) -and (Test-Pe64 $c)) { return $c }
    }
    throw '64-bit sqlite3.dll not found (set SQLITE3_DLL to a 64-bit sqlite3.dll)'
}

function Find-MsvcToolset {
    if ($env:MSVC_DIR) {
        $dir = $env:MSVC_DIR
        if (Test-Path -LiteralPath (Join-Path $dir 'bin\Hostx64\x64\cl.exe')) {
            return (Resolve-Path -LiteralPath $dir).Path
        }
        throw "MSVC_DIR does not contain bin\\Hostx64\\x64\\cl.exe: $dir"
    }
    $roots = @(
        (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio'),
        (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio')
    )
    $found = @()
    foreach ($root in $roots) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        $toolsDirs = Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue |
            ForEach-Object {
                Get-ChildItem -LiteralPath $_.FullName -Directory -ErrorAction SilentlyContinue |
                    ForEach-Object { Join-Path $_.FullName 'VC\Tools\MSVC' }
            } | Where-Object { Test-Path -LiteralPath $_ }
        foreach ($toolsDir in $toolsDirs) {
            Get-ChildItem -LiteralPath $toolsDir -Directory -ErrorAction SilentlyContinue | ForEach-Object {
                $cl = Join-Path $_.FullName 'bin\Hostx64\x64\cl.exe'
                if (Test-Path -LiteralPath $cl) {
                    $parts = $_.Name.Split('.')
                    $ver = 0L
                    if ($parts.Count -gt 0) { $ver = [int64]$parts[0] * 1000000L }
                    if ($parts.Count -gt 1) { $ver += [int64]$parts[1] * 1000L }
                    if ($parts.Count -gt 2) { $ver += [int64]$parts[2] }
                    $found += [pscustomobject]@{ Path = $_.FullName; Version = $ver }
                }
            }
        }
    }
    if ($found.Count -eq 0) {
        throw 'MSVC x64 toolset not found (install Visual Studio Build Tools with the C++ workload)'
    }
    return ($found | Sort-Object Version -Descending | Select-Object -First 1).Path
}

function Find-WindowsSdk {
    $root = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
    $versions = @()
    if ($env:WINSDK_VERSION) {
        $versions += $env:WINSDK_VERSION
    } elseif (Test-Path -LiteralPath (Join-Path $root 'Include')) {
        $versions += Get-ChildItem -LiteralPath (Join-Path $root 'Include') -Directory |
            Sort-Object Name -Descending | ForEach-Object { $_.Name }
    }
    foreach ($v in $versions) {
        $inc = Join-Path $root "Include\$v"
        $lib = Join-Path $root "Lib\$v"
        if ((Test-Path -LiteralPath (Join-Path $inc 'um\windows.h')) -and
            (Test-Path -LiteralPath (Join-Path $inc 'ucrt\stdio.h')) -and
            (Test-Path -LiteralPath (Join-Path $lib 'um\x64\kernel32.lib')) -and
            (Test-Path -LiteralPath (Join-Path $lib 'ucrt\x64\libucrt.lib'))) {
            return @{ Include = $inc; Lib = $lib; Bin = (Join-Path $root "bin\$v\x64"); Version = $v }
        }
    }
    throw 'Windows 10/11 SDK not found (set WINSDK_VERSION to an installed SDK version)'
}

$SqliteDll = Find-SqliteDll
$MsvcDir = Find-MsvcToolset
$Sdk = Find-WindowsSdk
$Cl = Join-Path $MsvcDir 'bin\Hostx64\x64\cl.exe'

New-Item -ItemType Directory -Force -Path $BuildDir | Out-Null
New-Item -ItemType Directory -Force -Path $ObjDir | Out-Null
Get-ChildItem -LiteralPath $ObjDir -Filter '*.obj' -ErrorAction SilentlyContinue | Remove-Item -Force

# Build a clean MSVC-only environment (drop foreign headers such as Open Watcom and
# any inherited compiler flags that could alter the build).
$oldEnv = @{}
foreach ($name in @('INCLUDE', 'LIB', 'LIBPATH', 'CL', '_CL_', 'WATCOM', 'PATH')) {
    $oldEnv[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
try {
    $env:INCLUDE = (@(
        (Join-Path $MsvcDir 'include'),
        (Join-Path $Sdk.Include 'ucrt'),
        (Join-Path $Sdk.Include 'um'),
        (Join-Path $Sdk.Include 'shared')
    ) -join ';')
    $env:LIB = (@(
        (Join-Path $MsvcDir 'lib\x64'),
        (Join-Path $Sdk.Lib 'ucrt\x64'),
        (Join-Path $Sdk.Lib 'um\x64')
    ) -join ';')
    $cleanPath = (($oldEnv['PATH'] -split ';') | Where-Object { $_ -and ($_ -notmatch 'WATCOM') }) -join ';'
    $env:PATH = (@(
        (Join-Path $MsvcDir 'bin\Hostx64\x64'),
        $Sdk.Bin
    ) -join ';') + ';' + $cleanPath
    $env:CL = ''
    $env:_CL_ = ''
    $env:WATCOM = ''

    $Core = Join-Path $Here '..\server-c\authority'
    $Sources = @((Join-Path $Here 'main.c')) + @(Get-ChildItem -LiteralPath $Core -Filter '*.c' | Sort-Object Name | ForEach-Object { $_.FullName })
    if (@($Sources).Count -eq 0) { throw "no C sources found in $Here" }

    Push-Location $ObjDir
    try {
        & $Cl /nologo /c /O2 /W3 /std:c11 /utf-8 /D_CRT_SECURE_NO_WARNINGS /GS /guard:cf "/I$Core" @Sources
        if ($LASTEXITCODE -ne 0) { throw "MSVC compile failed with exit code $LASTEXITCODE" }

        $Objects = Get-ChildItem -LiteralPath $ObjDir -Filter '*.obj' | Sort-Object Name | ForEach-Object { $_.Name }
        & $Cl /nologo /Fe:$OutExe @Objects /link /SUBSYSTEM:CONSOLE /GUARD:CF /DYNAMICBASE /NXCOMPAT bcrypt.lib ws2_32.lib shell32.lib
        if ($LASTEXITCODE -ne 0) { throw "MSVC link failed with exit code $LASTEXITCODE" }
    } finally {
        Pop-Location
    }
} finally {
    foreach ($name in @('INCLUDE', 'LIB', 'LIBPATH', 'CL', '_CL_', 'WATCOM', 'PATH')) {
        [Environment]::SetEnvironmentVariable($name, $oldEnv[$name], 'Process')
    }
}

if (-not (Test-Path -LiteralPath $OutExe)) {
    throw "MSVC build did not produce $OutExe"
}

$OutDll = Join-Path $BuildDir 'sqlite3.dll'
Copy-Item -LiteralPath $SqliteDll -Destination $OutDll -Force

Write-Output "built: $OutExe"
Write-Output "toolset: $MsvcDir"
Write-Output "sdk: $($Sdk.Version)"
Write-Output "sqlite3.dll copied to: $OutDll"
