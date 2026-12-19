param([switch]$Vulkan, [string]$VulkanZip, [string]$CudaZip, [string]$CudaRuntime)
$ErrorActionPreference = 'Stop'
$build = Join-Path $PSScriptRoot 'build'
$src = Join-Path $build 'llama-src'
$dest = Join-Path $build 'local'
$out = if ($Vulkan) { Join-Path $build 'local-vulkan' } else { $dest }
$target = if ($CudaZip) { 'finedu-cuda' } elseif ($VulkanZip) { 'finedu-vulkan' } else { 'finedu-local' }
$cuda = if ($CudaZip) { 'ON' } else { 'OFF' }
if ($CudaZip) {
    if ($Vulkan -or $VulkanZip -or (Get-FileHash -LiteralPath $CudaZip).Hash -ne '332db710437eda65f4b98e487126be314e9ecbe7ec1ec8394feb6f5af34a16bb') {
        throw 'Expected llama-b6500-bin-win-cuda-12.4-x64.zip only'
    }
    $cudaDir = Join-Path $dest 'cuda'
    New-Item -ItemType Directory -Force -Path $cudaDir | Out-Null
    tar -xf $CudaZip -C $cudaDir ggml-cuda.dll ggml-base.dll
    if ($LASTEXITCODE) { throw 'CUDA extraction failed' }
    foreach ($lib in 'cublas64_12.dll','cublasLt64_12.dll','cudart64_12.dll') {
        Copy-Item -LiteralPath (Join-Path $CudaRuntime $lib) -Destination $cudaDir
    }
}
$plugin = if ($VulkanZip) { 'ON' } else { 'OFF' }
if ($VulkanZip) {
    if ($Vulkan -or (Get-FileHash -LiteralPath $VulkanZip).Hash -ne 'd485ce9cdda9967d2b27a054bb7e16b57a56a332a4b54b2f02964b95ee591548') {
        throw 'Expected llama-b6500-bin-win-vulkan-x64.zip only'
    }
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    tar -xf $VulkanZip -C $dest ggml-vulkan.dll ggml-base.dll
    if ($LASTEXITCODE) { throw 'Vulkan extraction failed' }
}
$withVulkan = if ($Vulkan) { 'ON' } else { 'OFF' }
$tools = Join-Path $build 'tools'
$bin = Join-Path $env:LOCALAPPDATA 'Programs\WinLibs\mingw64\bin'
$vsTools = "${env:ProgramFiles}\Microsoft Visual Studio\18\Community\Common7\IDE\CommonExtensions\Microsoft\CMake"
$env:PATH = "$vsTools\CMake\bin;$vsTools\Ninja;$tools\cmake\data\bin;$tools\ninja\data\bin;$bin;$env:PATH"
if (!(Test-Path $src)) {
    git clone --depth 1 --branch b6500 https://github.com/ggml-org/llama.cpp.git $src
    if ($LASTEXITCODE) { throw 'llama.cpp clone failed' }
}
if ((git -C $src rev-parse HEAD) -ne 'a7a98e0fffed794396b3fbad4dcdbbc184963645') {
    throw 'Unexpected llama.cpp revision'
}
cmake -S "$PSScriptRoot\local-ai" -B $out -G Ninja -DCMAKE_BUILD_TYPE=Release -DCMAKE_C_COMPILER=gcc -DCMAKE_CXX_COMPILER=g++ "-DGGML_VULKAN=$withVulkan" "-DFINEDU_VK_PLUGIN=$plugin" "-DFINEDU_CUDA_PLUGIN=$cuda"
if ($LASTEXITCODE) { throw 'Configure failed' }
cmake --build $out --target $target --parallel 2
if ($LASTEXITCODE) { throw 'Build failed' }
if ($Vulkan) {
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    Copy-Item -LiteralPath "$out\finedu-local.exe" -Destination "$dest\finedu-vulkan.exe"
}
Copy-Item -LiteralPath "$src\LICENSE" -Destination "$dest\LICENSE-llama.cpp.txt"
