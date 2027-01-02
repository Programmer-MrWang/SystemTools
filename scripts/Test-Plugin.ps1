#Requires -Version 7.0
param(
    [string] $HostDirectory = $env:CLASSISLAND_SMOKE_HOST,
    [string] $FaceArchive,
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
$previousHost = $env:CLASSISLAND_SMOKE_HOST
Push-Location (Join-Path $PSScriptRoot '..')
try {
    if ($HostDirectory) {
        $env:CLASSISLAND_SMOKE_HOST = (Resolve-Path -LiteralPath $HostDirectory).Path
        if (!(Test-Path -LiteralPath "$env:CLASSISLAND_SMOKE_HOST/ClassIsland.dll")) {
            throw 'HostDirectory 应指向包含 ClassIsland.dll 的桌面版输出目录。'
        }
    }
    if ($FaceArchive) { $FaceArchive = (Resolve-Path -LiteralPath $FaceArchive).Path }

    # GlassSmoke 随液态玻璃实现暂停维护。主项目在测试阶段不生成安装包。
    $suites = 'ActionSmoke','AiCoreSmoke','ConfigPersistenceSmoke','FaceRecognitionSmoke',
        'FloatingWindowRowRulesSmoke','RulesetAndHotkeySmoke','SettingsPageLifecycleSmoke',
        'VoskWorkerSmoke','ThemeRuntimeSmoke'
    foreach ($suite in $suites) {
        Write-Output "=== $suite ==="
        $project = ".codex-tests/$suite/$suite.csproj"
        $options = @('build', $project, '-c', 'Release', '-p:CreateCipx=false', '-v:q')
        if ($NoRestore) { $options += '--no-restore' }
        dotnet @options
        if ($LASTEXITCODE) { throw "$suite 编译失败" }

        if ($suite -eq 'ThemeRuntimeSmoke' -and !$HostDirectory) {
            Write-Output '[SKIP] ThemeRuntimeSmoke 运行时检查需要 HostDirectory。'
            continue
        }
        $options = @('run','-c','Release','--no-build','--project',$project,'--')
        if ($suite -eq 'FaceRecognitionSmoke') {
            if (!$HostDirectory) { $options += '--sdk-only' }
            if ($FaceArchive) { $options += $FaceArchive }
        }
        dotnet @options
        if ($LASTEXITCODE) { throw "$suite 未通过" }
    }
} finally {
    $env:CLASSISLAND_SMOKE_HOST = $previousHost
    Pop-Location
}
