# AI 会话哨兵 —— 一键编译并正式签名 Android APK
param(
    [string]$JavaHome = "",
    [string]$AndroidHome = "",
    [string]$OutputName = "AI会话哨兵-v2.5.0.apk"
)
$ErrorActionPreference = 'Stop'

$projectRoot = $PSScriptRoot
$androidRoot = Join-Path $projectRoot 'android'

Write-Output '==> [1/4] 检测本机 JDK 17 与 Android SDK 35...'
if ($JavaHome -and (Test-Path -LiteralPath $JavaHome)) {
    $env:JAVA_HOME = $JavaHome
}
if (!$env:JAVA_HOME -or !(Test-Path -LiteralPath (Join-Path $env:JAVA_HOME 'bin\java.exe'))) {
    $javaCmd = Get-Command java -ErrorAction SilentlyContinue
    if ($javaCmd) {
        $candidate = Split-Path -Parent (Split-Path -Parent $javaCmd.Source)
        if (Test-Path -LiteralPath (Join-Path $candidate 'bin\keytool.exe')) {
            $env:JAVA_HOME = $candidate
        }
    }
}
if ($AndroidHome -and (Test-Path -LiteralPath $AndroidHome)) {
    $env:ANDROID_HOME = $AndroidHome
} elseif (!$env:ANDROID_HOME -or !(Test-Path -LiteralPath $env:ANDROID_HOME)) {
    if ($env:ANDROID_SDK_ROOT -and (Test-Path -LiteralPath $env:ANDROID_SDK_ROOT)) {
        $env:ANDROID_HOME = $env:ANDROID_SDK_ROOT
    } elseif ($env:LOCALAPPDATA -and (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'Android\Sdk'))) {
        $env:ANDROID_HOME = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
    }
}
if (!$env:JAVA_HOME -or !(Test-Path -LiteralPath (Join-Path $env:JAVA_HOME 'bin\java.exe'))) {
    throw '未找到 JDK 17，请安装 JDK 17 并设置 JAVA_HOME（或通过 -JavaHome 参数指定）。'
}
if (!$env:ANDROID_HOME -or !(Test-Path -LiteralPath $env:ANDROID_HOME)) {
    throw '未找到 Android SDK 35，请设置 ANDROID_HOME（或通过 -AndroidHome 参数指定）。'
}
Write-Output ("    JAVA_HOME    = " + $env:JAVA_HOME)
Write-Output ("    ANDROID_HOME = " + $env:ANDROID_HOME)

$env:JAVA_TOOL_OPTIONS = "$env:JAVA_TOOL_OPTIONS -Djdk.net.unixdomain.tmpdir=__aisession_tcp__ -Dfile.encoding=UTF-8".Trim()

# 写入 local.properties（对中文路径执行标准 Java Properties Unicode 转义）
$sdkPath = $env:ANDROID_HOME.Replace('\', '/')
$escapedSdkPath = -join ($sdkPath.ToCharArray() | ForEach-Object { if ([int]$_ -gt 127) { '\u{0:x4}' -f [int]$_ } else { [string]$_ } })
[System.IO.File]::WriteAllText((Join-Path $androidRoot 'local.properties'), "sdk.dir=$escapedSdkPath", (New-Object System.Text.UTF8Encoding($false)))

Write-Output '==> [2/4] 准备独立正式发布签名密钥...'
$signingRoot = Join-Path $projectRoot '.local-signing'
$signingConfig = Join-Path $signingRoot 'signing.properties'
if (!(Test-Path -LiteralPath $signingConfig)) {
    New-Item -ItemType Directory -Path $signingRoot -Force | Out-Null
    $bytes = New-Object byte[] 24
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($bytes)
    $rng.Dispose()
    # 仅首次构建生成本地签名口令，避免覆盖 PowerShell 当前目录变量。
    $signingPassword = [Convert]::ToBase64String($bytes)
    $env:ASM_SIGN_PWD = $signingPassword
    try {
        & (Join-Path $env:JAVA_HOME 'bin\keytool.exe') -genkeypair `
            -keystore (Join-Path $signingRoot 'aisession-release.jks') `
            -storetype PKCS12 -alias aisession -keyalg RSA -keysize 3072 -validity 10000 `
            -dname 'CN=AI Session Monitor, OU=Tools, O=LocalDev, C=CN' `
            -storepass:env ASM_SIGN_PWD -keypass:env ASM_SIGN_PWD
        if ($LASTEXITCODE -ne 0) { throw '发布签名密钥生成失败！' }
    } finally {
        Remove-Item Env:ASM_SIGN_PWD -ErrorAction SilentlyContinue
    }
    $cfgText = "storeFile=.local-signing/aisession-release.jks`nstorePassword=$signingPassword`nkeyAlias=aisession`nkeyPassword=$signingPassword`n"
    [System.IO.File]::WriteAllText($signingConfig, $cfgText, (New-Object System.Text.UTF8Encoding($false)))
}

Write-Output '==> [3/4] 编译并签名正式发布 APK...'
Push-Location -LiteralPath $androidRoot
try {
    & (Join-Path $androidRoot 'gradlew.bat') assembleRelease --console=plain --offline
    if ($LASTEXITCODE -ne 0) {
        Write-Output '离线缓存未命中部分依赖，切换联网模式继续构建...'
        & (Join-Path $androidRoot 'gradlew.bat') assembleRelease --console=plain
        if ($LASTEXITCODE -ne 0) { throw 'Gradle APK 构建失败！' }
    }
} finally {
    Pop-Location
}

$apkOut = Join-Path $androidRoot 'app\build\outputs\apk\release\app-release.apk'
if (!(Test-Path -LiteralPath $apkOut)) { throw '未找到构建产物 app-release.apk！' }

$deliveryDir = Join-Path $projectRoot '交付'
New-Item -ItemType Directory -Path $deliveryDir -Force | Out-Null
$finalApk = Join-Path $deliveryDir $OutputName
Copy-Item -LiteralPath $apkOut -Destination $finalApk -Force

Write-Output '==> [4/4] 使用 apksigner 校验 APK 签名完整性...'
$apksigner = Join-Path $env:ANDROID_HOME 'build-tools\35.0.0\apksigner.bat'
if (Test-Path -LiteralPath $apksigner) {
    & $apksigner verify --verbose $finalApk
    if ($LASTEXITCODE -ne 0) { throw 'APK 签名校验失败！' }
}

$sizeKb = [Math]::Round((Get-Item -LiteralPath $finalApk).Length / 1024, 1)
Write-Output ("🎉 正式签名安卓 APK 已生成：" + $finalApk + " (" + $sizeKb + " KB)")
