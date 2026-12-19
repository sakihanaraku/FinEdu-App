$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\build.ps1"
$build = Join-Path $PSScriptRoot 'build'
$package = Join-Path $build 'FinEdu-Server-win-x64.zip'
# Use an explicit allowlist: build/ also holds test sandboxes and local AI assets.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$tmp = "$package.$([guid]::NewGuid()).tmp"
$zip = [IO.Compression.ZipFile]::Open($tmp, 'Create')
try {
    foreach ($item in 'start-server.bat','build/finedu_server_c.exe','build/sqlite3.dll') {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, (Join-Path $PSScriptRoot $item), $item)
    }
} finally {
    $zip.Dispose()
}
Move-Item -LiteralPath $tmp -Destination $package -Force
Write-Output "published: $package"
