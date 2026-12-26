# build.ps1 — 构建全部模块（C++ Windows Audio APO、驱动库、AI 助手、桌面控制面板、CLI）、运行单元测试与实机自检
param(
    [switch]$SkipApo,
    [switch]$SkipHardwareVerify
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $root
try {
    if (-not $SkipApo) {
        Write-Host '== 1. Build Native Windows Audio APO (PixelBarApo.dll) + ABI/DSP Test ==' -ForegroundColor Cyan
        & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'src\PixelBar.Apo\build-apo.ps1')
        if ($LASTEXITCODE -ne 0) { throw 'APO build or self-test failed' }
    }

    Write-Host '== 2. Build .NET Projects (Driver / Assistant / Studio GUI / CLI / Tests) ==' -ForegroundColor Cyan
    foreach ($proj in @(
        'src\PixelBar.Driver\PixelBar.Driver.csproj',
        'src\PixelBar.Assistant\PixelBar.Assistant.csproj',
        'src\PixelBar.App\PixelBar.App.csproj',
        'src\PixelBar.Cli\PixelBar.Cli.csproj',
        'tests\PixelBar.Tests\PixelBar.Tests.csproj'
    )) {
        dotnet build $proj -m:1 -v q --nologo
        if ($LASTEXITCODE -ne 0) { throw "Build failed: $proj" }
    }

    Write-Host '== 3. Run Unit Tests ==' -ForegroundColor Cyan
    dotnet run --project tests\PixelBar.Tests\PixelBar.Tests.csproj --no-build
    if ($LASTEXITCODE -ne 0) { throw 'Unit tests failed' }

    if (-not $SkipHardwareVerify) {
        Write-Host '== 4. Live Hardware & EQ Protocol Verification ==' -ForegroundColor Cyan
        $exe = Join-Path $root 'src\PixelBar.Cli\bin\Debug\net10.0-windows\pixelbar.exe'
        & $exe verify
        if ($LASTEXITCODE -ne 0) { throw 'Live hardware verification failed' }
    }

    Write-Host '== All Green ==' -ForegroundColor Green
}
finally {
    Pop-Location
}
