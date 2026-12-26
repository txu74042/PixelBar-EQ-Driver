# build-apo.ps1 — Build native Win64 C++ Windows Audio APO DLL (PixelBarApo.dll) + run ABI/DSP self-test
$ErrorActionPreference = 'Stop'

$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$outDir = Join-Path $dir 'build'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$gpp = 'C:\msys64\mingw64\bin\g++.exe'
if (-not (Test-Path $gpp)) {
    throw "MinGW-w64 g++.exe not found at $gpp. Install via: pacman -S mingw-w64-x86_64-gcc"
}

$env:PATH = "C:\msys64\mingw64\bin;$env:PATH"

$dllPath = Join-Path $outDir 'PixelBarApo.dll'
$testExe = Join-Path $outDir 'apo_self_test.exe'

Write-Host '== Compiling PixelBarApo.dll (x64, static runtime) ==' -ForegroundColor Cyan
& $gpp -std=c++20 -O3 -shared -Wall -Wextra -Wno-missing-field-initializers `
    (Join-Path $dir 'pixelbar_apo.cpp') `
    (Join-Path $dir 'pixelbar_apo.def') `
    -o $dllPath `
    -static -static-libgcc -static-libstdc++ `
    -lole32 -luuid -ladvapi32 '-Wl,--enable-stdcall-fixup'
if ($LASTEXITCODE -ne 0) { throw "Failed to build PixelBarApo.dll" }

Write-Host '== Compiling apo_self_test.exe ==' -ForegroundColor Cyan
& $gpp -std=c++20 -O2 -Wall -Wextra -Wno-missing-field-initializers `
    (Join-Path $dir 'apo_self_test.cpp') `
    -o $testExe `
    -static -static-libgcc -static-libstdc++ `
    -lole32 -luuid
if ($LASTEXITCODE -ne 0) { throw "Failed to build apo_self_test.exe" }

Write-Host '== Running Native APO ABI & DSP Self-Test ==' -ForegroundColor Cyan
Push-Location $outDir
try {
    & $testExe
    if ($LASTEXITCODE -ne 0) { throw "APO self-test failed" }
} finally {
    Pop-Location
}

Write-Host "== Built: $dllPath ($((Get-Item $dllPath).Length) bytes) ==" -ForegroundColor Green
