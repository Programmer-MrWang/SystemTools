#Requires -Version 7.0
param(
    [Parameter(Mandatory)] [string] $PackagePath,
    [Parameter(Mandatory)] [string] $TargetFramework
)

$ErrorActionPreference = 'Stop'
$channel, $runtime = switch ($TargetFramework) {
    'net8.0-windows10.0.19041.0'  { '2.1', '8.0' }
    'net10.0-windows10.0.19041.0' { '2.2', '10.0' }
    default { throw "未知目标框架 $TargetFramework" }
}

function Read-PackageText([IO.Compression.ZipArchive] $Archive, [string] $Name) {
    $reader = [IO.StreamReader]::new($Archive.GetEntry($Name).Open())
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}

$source = Get-Item -LiteralPath $PackagePath
$archive = [IO.Compression.ZipFile]::OpenRead($source.FullName)
try {
    $names = @($archive.Entries.FullName)
    $invalid = @($names | Where-Object {
        $_ -match '[/\\:]|OpenCvSharp|Dlib|VoskWorker|codex-tests|^version\.json$|^(ClassIsland|Avalonia|WinRT|Microsoft\.Windows\.SDK)\.|\.(pdb|zip|cipx)$'
    })
    if ($invalid.Count -or ($names | Group-Object | Where-Object Count -gt 1)) {
        throw "安装包中存在多余路径、重复条目或非发布文件 $invalid"
    }
    foreach ($required in 'SystemTools.dll','SystemTools.deps.json','manifest.yml','README.md','icon.png',
             'NPOI.Core.dll','NPOI.OOXML.dll','NPOI.OpenXml4Net.dll','NPOI.OpenXmlFormats.dll') {
        if ($archive.GetEntry($required).Length -le 0) { throw "安装包缺少 $required" }
    }
    if (($names -contains 'SuperAutoIsland.Interface.dll') -ne ($channel -eq '2.2')) {
        throw 'SuperAutoIsland 接口与目标宿主不匹配。'
    }

    $manifest = Read-PackageText $archive 'manifest.yml'
    if ($manifest -notmatch '(?m)^id:[ \t]+SystemTools[ \t]*\r?$' -or
        $manifest -notmatch ('(?m)^apiVersion:[ \t]+' + [regex]::Escape("$channel.0.0") + '[ \t]*\r?$') -or
        $manifest -notmatch '(?m)^version:[ \t]+(\d+\.\d+\.\d+\.\d+)[ \t]*\r?$') {
        throw "插件 ID、版本或 API 与 CI-$channel 不符。"
    }
    $version = $Matches[1]
    $deps = (Read-PackageText $archive 'SystemTools.deps.json') | ConvertFrom-Json -AsHashtable
    if ($deps.runtimeTarget.name -ne ".NETCoreApp,Version=v$runtime") { throw '插件运行时版本与宿主不匹配。' }

    # MD5 仅供原有插件市场识别，下载校验文件使用 SHA-256。
    $md5 = (Get-FileHash -LiteralPath $source.FullName -Algorithm MD5).Hash
    $sha = (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $releaseDir = Join-Path $PSScriptRoot '../artifacts/release'
    New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
    $name = "SystemTools-$version-CI-$channel.cipx"
    $destination = Join-Path $releaseDir $name
    Copy-Item -LiteralPath $source.FullName -Destination $destination -Force
    foreach ($file in $source, (Get-Item -LiteralPath $destination)) {
        "$sha  $($file.Name)" | Set-Content -LiteralPath "$($file.FullName).sha256" -Encoding ascii
        $summary = @{ $file.Name = $md5 } | ConvertTo-Json -Compress
        "<!-- CLASSISLAND_PKG_MD5 $summary -->" | Set-Content -LiteralPath (Join-Path $file.DirectoryName 'checksums.md') -Encoding ascii
    }
    Write-Output "Verified $name ($($names.Count) files) SHA-256 $sha"
} finally {
    $archive.Dispose()
}
