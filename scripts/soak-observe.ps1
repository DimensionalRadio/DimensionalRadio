param(
    [double]$Minutes = 30,
    [int]$IntervalSeconds = 5,
    [string]$ProcessName = 'DimensionalRadio',
    [string]$OutputPath = '',
    [long]$MaxPrivateGrowthMb = 512,
    [int]$MaxHandleGrowth = 1000
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $env:TEMP ("dradio-soak-{0}.csv" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
}

function Get-DescendantIds([int]$RootId, $AllProcesses) {
    $children = @{}
    foreach ($item in $AllProcesses) {
        $parent = [int]$item.ParentProcessId
        if (-not $children.ContainsKey($parent)) { $children[$parent] = [System.Collections.Generic.List[int]]::new() }
        $children[$parent].Add([int]$item.ProcessId)
    }

    $result = [System.Collections.Generic.List[int]]::new()
    $queue = [System.Collections.Generic.Queue[int]]::new()
    $queue.Enqueue($RootId)
    $seen = [System.Collections.Generic.HashSet[int]]::new()
    [void]$seen.Add($RootId)

    while ($queue.Count -gt 0) {
        $current = $queue.Dequeue()
        if (-not $children.ContainsKey($current)) { continue }
        foreach ($child in $children[$current]) {
            if (-not $seen.Add($child)) { continue }
            $result.Add($child)
            $queue.Enqueue($child)
        }
    }
    return $result
}

function Get-Sample {
    $main = Get-Process -Name $ProcessName -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $main) { return $null }
    $main.Refresh()

    $cim = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue
    $descendantIds = Get-DescendantIds -RootId $main.Id -AllProcesses $cim
    $descendantPrivate = 0L
    $descendantCpu = 0.0
    $descendantCount = 0
    foreach ($id in $descendantIds) {
        $child = Get-Process -Id $id -ErrorAction SilentlyContinue
        if ($null -eq $child) { continue }
        $descendantCount++
        $descendantPrivate += [long]$child.PrivateMemorySize64
        try { $descendantCpu += $child.TotalProcessorTime.TotalSeconds } catch { }
    }

    $cpu = 0.0
    try { $cpu = $main.TotalProcessorTime.TotalSeconds } catch { }

    [pscustomobject]@{
        Time = (Get-Date).ToString('o')
        MainPid = $main.Id
        MainPrivateMB = [math]::Round($main.PrivateMemorySize64 / 1MB, 1)
        MainWorkingSetMB = [math]::Round($main.WorkingSet64 / 1MB, 1)
        MainHandles = $main.HandleCount
        MainThreads = $main.Threads.Count
        MainCpuSeconds = [math]::Round($cpu, 1)
        DescendantCount = $descendantCount
        DescendantPrivateMB = [math]::Round($descendantPrivate / 1MB, 1)
        TotalPrivateMB = [math]::Round(($main.PrivateMemorySize64 + $descendantPrivate) / 1MB, 1)
    }
}

$deadline = (Get-Date).AddMinutes($Minutes)
$first = $null
$last = $null
$samples = 0

Write-Host "开始长稳采样：$ProcessName，$Minutes 分钟，每 $IntervalSeconds 秒一次"
Write-Host "CSV：$OutputPath"

while ((Get-Date) -lt $deadline) {
    $sample = Get-Sample
    if ($null -eq $sample) {
        Write-Host 'FAIL：目标进程不在了，长时间运行可能已经崩溃或退出。'
        exit 2
    }

    if ($null -eq $first) {
        $first = $sample
        $sample | Add-Member -NotePropertyName 'DeltaPrivateMB' -NotePropertyValue 0.0
        $sample | Add-Member -NotePropertyName 'DeltaHandles' -NotePropertyValue 0
    } else {
        $sample | Add-Member -NotePropertyName 'DeltaPrivateMB' -NotePropertyValue ([math]::Round($sample.TotalPrivateMB - $first.TotalPrivateMB, 1))
        $sample | Add-Member -NotePropertyName 'DeltaHandles' -NotePropertyValue ($sample.MainHandles - $first.MainHandles)
    }

    $sample | Export-Csv -LiteralPath $OutputPath -NoTypeInformation -Encoding utf8 -Append
    $last = $sample
    $samples++
    Write-Host ("[{0}] 主进程 {1} MB / 句柄 {2} / 后代 {3} 个 {4} MB / 总增量 {5} MB" -f `
        (Get-Date -Format 'HH:mm:ss'), $sample.MainPrivateMB, $sample.MainHandles, $sample.DescendantCount, $sample.DescendantPrivateMB, $sample.DeltaPrivateMB)

    $remaining = ($deadline - (Get-Date)).TotalSeconds
    if ($remaining -le 0) { break }
    Start-Sleep -Seconds ([math]::Min($IntervalSeconds, [math]::Max(1, [int]$remaining)))
}

if ($samples -eq 0) {
    Write-Host 'FAIL：一次有效采样都没有。'
    exit 3
}

$privateGrowth = [math]::Round($last.TotalPrivateMB - $first.TotalPrivateMB, 1)
$handleGrowth = $last.MainHandles - $first.MainHandles
Write-Host ("结束：{0} 次采样，私有内存增长 {1} MB，句柄增长 {2}" -f $samples, $privateGrowth, $handleGrowth)

$failed = $false
if ($privateGrowth -gt $MaxPrivateGrowthMb) {
    Write-Host ("FAIL：私有内存增长超过阈值 {0} MB" -f $MaxPrivateGrowthMb)
    $failed = $true
}
if ($handleGrowth -gt $MaxHandleGrowth) {
    Write-Host ("FAIL：句柄增长超过阈值 {0}" -f $MaxHandleGrowth)
    $failed = $true
}

if ($failed) { exit 1 }
Write-Host 'PASS：长稳采样未超过阈值'
exit 0