param(
    [string]$OutputPath = "",
    [string]$InstallTo = "",
    [string]$OpenCvVersion = "4.9.0.20240103",
    [string]$RuntimeIdentifier = "win-x64",
    [string]$YuNetUrl = "https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx",
    [string]$SFaceUrl = "https://github.com/opencv/opencv_zoo/raw/main/models/face_recognition_sface/face_recognition_sface_2021dec.onnx"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot "artifacts\FaceModels-v2.zip"
}

$nugetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME ".nuget\packages" }
$managedDll = Join-Path $nugetRoot "opencvsharp4\$OpenCvVersion\lib\net6.0\OpenCvSharp.dll"
$nativeDll = Join-Path $nugetRoot "opencvsharp4.runtime.win\$OpenCvVersion\runtimes\$RuntimeIdentifier\native\OpenCvSharpExtern.dll"

if (-not (Test-Path -LiteralPath $managedDll)) {
    throw "未能找到 OpenCvSharp.dll：$managedDll，请先执行 dotnet restore。"
}
if (-not (Test-Path -LiteralPath $nativeDll)) {
    throw "未能找到 OpenCvSharpExtern.dll：$nativeDll，请先执行 dotnet restore。"
}

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("SystemTools-FaceModels-" + [Guid]::NewGuid().ToString("N"))
$modelsDir = Join-Path $tempRoot "Models"
$nativeOutDir = Join-Path $tempRoot "runtimes\$RuntimeIdentifier\native"

try {
    New-Item -ItemType Directory -Force -Path $modelsDir, $nativeOutDir | Out-Null

    $yuNetPath = Join-Path $modelsDir "face_detection_yunet_2023mar.onnx"
    $sFacePath = Join-Path $modelsDir "face_recognition_sface_2021dec.onnx"

    Write-Host "下载 YuNet 模型：$YuNetUrl"
    Invoke-WebRequest -Uri $YuNetUrl -OutFile $yuNetPath -UseBasicParsing
    if ((Get-Item -LiteralPath $yuNetPath).Length -lt 51200) {
        throw "YuNet 模型文件异常偏小，请检查网络或下载地址。"
    }

    Write-Host "下载 SFace 模型：$SFaceUrl"
    Invoke-WebRequest -Uri $SFaceUrl -OutFile $sFacePath -UseBasicParsing
    if ((Get-Item -LiteralPath $sFacePath).Length -lt 1048576) {
        throw "SFace 模型文件异常偏小，请检查网络或下载地址。"
    }

    Copy-Item -LiteralPath $managedDll -Destination (Join-Path $tempRoot "OpenCvSharp.dll") -Force
    Copy-Item -LiteralPath $nativeDll -Destination (Join-Path $nativeOutDir "OpenCvSharpExtern.dll") -Force

    $outputDir = Split-Path -Parent $OutputPath
    if (-not [string]::IsNullOrWhiteSpace($outputDir)) {
        New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
    }
    if (Test-Path -LiteralPath $OutputPath) {
        Remove-Item -LiteralPath $OutputPath -Force
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $tempRoot,
        $OutputPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false)

    $zipInfo = Get-Item -LiteralPath $OutputPath
    $md5 = (Get-FileHash -LiteralPath $OutputPath -Algorithm MD5).Hash
    $zipSha = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash
    $yuNetSha = (Get-FileHash -LiteralPath $yuNetPath -Algorithm SHA256).Hash
    $sFaceSha = (Get-FileHash -LiteralPath $sFacePath -Algorithm SHA256).Hash
    $managedDllSha = (Get-FileHash -LiteralPath $managedDll -Algorithm SHA256).Hash
    $nativeDllSha = (Get-FileHash -LiteralPath $nativeDll -Algorithm SHA256).Hash

    Write-Host ""
    Write-Host "已生成新版人脸识别依赖包：$($zipInfo.FullName)"
    Write-Host ("压缩包大小：{0:F2} MB ({1} bytes)" -f ($zipInfo.Length / 1MB), $zipInfo.Length)
    Write-Host "压缩包 MD5：$md5"
    Write-Host "压缩包 SHA256：$zipSha"
    Write-Host "YuNet SHA256：$yuNetSha"
    Write-Host "SFace SHA256：$sFaceSha"
    Write-Host "OpenCvSharp.dll SHA256：$managedDllSha"
    Write-Host "OpenCvSharpExtern.dll ($RuntimeIdentifier) SHA256：$nativeDllSha"

    if (-not [string]::IsNullOrWhiteSpace($InstallTo)) {
        $installModelsDir = Join-Path $InstallTo "Models"
        $installNativeDir = Join-Path $InstallTo "runtimes\$RuntimeIdentifier\native"
        New-Item -ItemType Directory -Force -Path $installModelsDir, $installNativeDir | Out-Null
        Copy-Item -LiteralPath $yuNetPath -Destination (Join-Path $installModelsDir "face_detection_yunet_2023mar.onnx") -Force
        Copy-Item -LiteralPath $sFacePath -Destination (Join-Path $installModelsDir "face_recognition_sface_2021dec.onnx") -Force
        Copy-Item -LiteralPath $managedDll -Destination (Join-Path $InstallTo "OpenCvSharp.dll") -Force
        Copy-Item -LiteralPath $nativeDll -Destination (Join-Path $installNativeDir "OpenCvSharpExtern.dll") -Force
        Write-Host "已安装到：$InstallTo"
    }
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
