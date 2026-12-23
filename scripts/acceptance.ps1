param(
    [switch]$SkipBuild,
    [switch]$SkipTests,
    [switch]$RunSoak,
    [double]$SoakMinutes = 10,
    [string]$ReportPath = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ReportPath)) {
    $reportDir = Join-Path $root 'artifacts'
    New-Item -ItemType Directory -Path $reportDir -Force | Out-Null
    $ReportPath = Join-Path $reportDir ("acceptance-{0}.json" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
}

$report = [ordered]@{
    time = (Get-Date).ToString('o')
    machine = $env:COMPUTERNAME
    displays = @()
    checks = [System.Collections.Generic.List[object]]::new()
}

# 多屏 / 刷新率基线。混合刷新率不是错误，只记录下来，方便对照壁纸恢复日志。
try {
    $controllers = Get-CimInstance Win32_VideoController -ErrorAction Stop
    foreach ($item in $controllers) {
        if ($null -eq $item.CurrentHorizontalResolution -or $item.CurrentHorizontalResolution -le 0) { continue }
        $report.displays += [ordered]@{
            name = $item.Name
            width = [int]$item.CurrentHorizontalResolution
            height = [int]$item.CurrentVerticalResolution
            refreshHz = if ($null -ne $item.CurrentRefreshRate) { [int]$item.CurrentRefreshRate } else { 0 }
        }
    }
    $rates = @($report.displays | ForEach-Object { $_.refreshHz } | Where-Object { $_ -gt 1 } | Select-Object -Unique)
    $report.mixedRefresh = ($rates.Count -gt 1)
    $report.checks.Add([ordered]@{ name = 'display-baseline'; status = 'pass'; detail = "显示器 $($report.displays.Count) 块，刷新率 $($rates -join '/')" })
} catch {
    $report.checks.Add([ordered]@{ name = 'display-baseline'; status = 'fail'; detail = $_.Exception.Message })
}

$appProject = Join-Path $root 'src\DimensionalRadio.App\DimensionalRadio.App.csproj'
$testProject = Join-Path $root 'tests\DimensionalRadio.Core.Tests\DimensionalRadio.Core.Tests.csproj'

if (-not $SkipBuild) {
    & dotnet build $appProject -c Debug --nologo -v:minimal
    $code = $LASTEXITCODE
    $report.checks.Add([ordered]@{ name = 'build-debug'; status = if ($code -eq 0) { 'pass' } else { 'fail' }; detail = "exit $code" })
} else {
    $report.checks.Add([ordered]@{ name = 'build-debug'; status = 'skipped'; detail = 'SkipBuild' })
}

if (-not $SkipTests) {
    # 只跑验收分类：显示布局、网页边界、播放器画像。完整测试集按项目约定不默认跑。
    & dotnet test $testProject -c Debug --nologo --filter "Category=Acceptance"
    $code = $LASTEXITCODE
    $report.checks.Add([ordered]@{ name = 'acceptance-tests'; status = if ($code -eq 0) { 'pass' } else { 'fail' }; detail = "exit $code" })
} else {
    $report.checks.Add([ordered]@{ name = 'acceptance-tests'; status = 'skipped'; detail = 'SkipTests' })
}

if ($RunSoak) {
    $soakScript = Join-Path $PSScriptRoot 'soak-observe.ps1'
    $soakCsv = [System.IO.Path]::ChangeExtension($ReportPath, '.soak.csv')
    & $soakScript -Minutes $SoakMinutes -OutputPath $soakCsv
    $code = $LASTEXITCODE
    $report.checks.Add([ordered]@{ name = 'soak'; status = if ($code -eq 0) { 'pass' } else { 'fail' }; detail = "exit $code; csv=$soakCsv" })
} else {
    $report.checks.Add([ordered]@{ name = 'soak'; status = 'skipped'; detail = '需要先启动次元电台并加 -RunSoak' })
}

$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReportPath -Encoding utf8
Write-Host "验收报告：$ReportPath"

$failed = @($report.checks | Where-Object { $_.status -eq 'fail' })
if ($failed.Count -gt 0) {
    Write-Host ("FAIL：{0} 项未通过" -f $failed.Count)
    exit 1
}

Write-Host 'PASS：没有失败项（长稳为 skipped 时需手动启动程序后用 -RunSoak 补跑）'
exit 0