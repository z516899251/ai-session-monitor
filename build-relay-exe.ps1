# AI 会话哨兵云中继服务器 — 一键编译绿色便携单文件 Windows EXE
$ErrorActionPreference = 'Stop'

$projectRoot = $PSScriptRoot
$appDir = Join-Path $projectRoot 'cloud-relay-app'
$csproj = Join-Path $appDir 'AISessionCloudRelay.csproj'
$publishDir = Join-Path $appDir 'bin\publish-win-x64'
$deliveryDir = Join-Path $projectRoot '交付'

Write-Output '==> [1/2] 编译自包含单文件云中继服务器 EXE...'
if (Test-Path -LiteralPath $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }

dotnet publish $csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw '云中继 dotnet publish 失败！' }

$builtExe = Join-Path $publishDir 'AI会话哨兵-云中继.exe'
if (!(Test-Path -LiteralPath $builtExe)) { throw "未找到构建产物：$builtExe" }

Write-Output '==> [2/2] 复制至交付目录...'
New-Item -ItemType Directory -Path $deliveryDir -Force | Out-Null
$finalExe = Join-Path $deliveryDir 'AI会话哨兵-云中继.exe'
Copy-Item -LiteralPath $builtExe -Destination $finalExe -Force

$sizeMb = [Math]::Round((Get-Item -LiteralPath $finalExe).Length / 1MB, 2)
Write-Output ("🎉 云中继服务器单文件 EXE 已生成：" + $finalExe + " (" + $sizeMb + " MB)")
