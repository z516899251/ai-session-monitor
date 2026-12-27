# AI 会话哨兵 — 一键编译绿色便携单文件 Windows EXE
$ErrorActionPreference = 'Stop'

$projectRoot = $PSScriptRoot
$appDir = Join-Path $projectRoot 'pc-app'
$csproj = Join-Path $appDir 'AISessionMonitor.csproj'
$publishDir = Join-Path $appDir 'bin\publish-win-x64'
$deliveryDir = Join-Path $projectRoot '交付'

Write-Output '==> [1/2] 编译自包含单文件 win-x64 桌面端 EXE...'
if (Test-Path -LiteralPath $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }

dotnet publish $csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败！' }

$builtExe = Join-Path $publishDir 'AI会话哨兵.exe'
if (!(Test-Path -LiteralPath $builtExe)) { throw "未找到构建产物：$builtExe" }

Write-Output '==> [2/2] 复制至交付目录...'
New-Item -ItemType Directory -Path $deliveryDir -Force | Out-Null
$finalExe = Join-Path $deliveryDir 'AI会话哨兵.exe'
Copy-Item -LiteralPath $builtExe -Destination $finalExe -Force

$sizeMb = [Math]::Round((Get-Item -LiteralPath $finalExe).Length / 1MB, 2)
Write-Output ("🎉 绿色便携单文件 Windows EXE 已生成：" + $finalExe + " (" + $sizeMb + " MB)")
