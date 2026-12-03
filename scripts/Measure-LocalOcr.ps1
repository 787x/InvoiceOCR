[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Config,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$GpuPciBusId,
    [int]$TargetMiB
)

$ErrorActionPreference = 'Stop'
$directory = New-Item -ItemType Directory -Force -Path $OutputDirectory
$configPath = (Resolve-Path -LiteralPath $Config).Path
$settings = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
if ($TargetMiB -lt 0) { throw 'TargetMiB must be zero or positive.' }
$index = if ($settings.Device -match '^CUDA([0-9]+)$') { [int]$Matches[1] }
    elseif ($null -ne $settings.Gpu -and $settings.Gpu -ge 0) { [int]$settings.Gpu } else { 0 }
$boardFile = Join-Path $directory.FullName 'gpu.csv'
$processFile = Join-Path $directory.FullName 'process.csv'
$wddmFile = Join-Path $directory.FullName 'process-wddm.csv'
$trxName = "inference-$([guid]::NewGuid().ToString('N')).trx"
$trx = Join-Path $directory.FullName $trxName
$resultLog = Join-Path $directory.FullName 'inference.log'
$board = $null
$process = $null
$wddm = $null
$target = $null
$oldConfig = $env:INVOICE_DESK_OCR_TEST_CONFIG
$env:INVOICE_DESK_OCR_TEST_CONFIG = $configPath

function PciKey([string]$Value) {
    if ($Value -match '^([0-9a-f]{4,8}):([0-9a-f]{2}:[0-9a-f]{2}\.[0-7])$') {
        return ('{0:x8}:{1}' -f [Convert]::ToInt32($Matches[1], 16), $Matches[2].ToLowerInvariant())
    }
    return ''
}

function Start-Sample([string]$Program, [string]$Query, [string]$Id, [string]$Output) {
    $parameters = @{
        FilePath = $Program
        ArgumentList = @($Query, '-i', $Id, '--format=csv,noheader,nounits', '--loop-ms=100')
        WindowStyle = 'Hidden'
        PassThru = $true
        RedirectStandardOutput = $Output
        RedirectStandardError = "$Output.errors"
    }
    Start-Process @parameters
}

function Read-Samples([string]$Path, [string[]]$Columns) {
    if (Test-Path -LiteralPath $Path) {
        Get-Content -LiteralPath $Path | Where-Object { $_.Trim() } | ConvertFrom-Csv -Header $Columns
    }
}

try {
    $smi = (Get-Command nvidia-smi.exe -ErrorAction SilentlyContinue).Source
    if ($smi) {
        $inventory = @(& $smi --query-gpu=uuid,pci.bus_id,name,driver_version,memory.total,memory.used --format=csv,noheader,nounits |
            ConvertFrom-Csv -Header UUID,Pci,Name,Driver,Total,Used |
            Where-Object { PciKey ([string]$_.Pci).Trim() } | Sort-Object { PciKey ([string]$_.Pci).Trim() })
        if ($GpuPciBusId) {
            $wanted = PciKey $GpuPciBusId.Trim()
            $target = $inventory | Where-Object { (PciKey $_.Pci.Trim()) -eq $wanted } | Select-Object -First 1
        } elseif ($index -ge 0 -and $index -lt $inventory.Count) { $target = $inventory[$index] }
        if ($target) {
            $id = $target.UUID.Trim()
            $target | Export-Csv -LiteralPath (Join-Path $directory.FullName 'baseline.csv') -NoTypeInformation
            $board = Start-Sample $smi '--query-gpu=timestamp,uuid,pci.bus_id,memory.used,utilization.gpu' $id $boardFile
            $process = Start-Sample $smi '--query-compute-apps=gpu_uuid,pid,used_gpu_memory' $id $processFile
            if (Get-Command Get-Counter -ErrorAction SilentlyContinue) {
                # NVIDIA's process API cannot report allocations in WDDM mode.
                if (Test-Path -LiteralPath $wddmFile) { Clear-Content -LiteralPath $wddmFile }
                $wddm = Start-Job -ArgumentList $wddmFile -ScriptBlock {
                    param($Output)
                    while ($true) {
                        # Expand the wildcard again so newly spawned CUDA children enter the sample.
                        $sample = Get-Counter '\GPU Process Memory(*)\Dedicated Usage','\GPU Process Memory(*)\Shared Usage' -ErrorAction Stop
                        $timestamp = $sample.Timestamp.ToString('o')
                        $sample.CounterSamples | Where-Object { $_.CookedValue -gt 0 } | ForEach-Object {
                            [pscustomobject]@{ Time = $timestamp; Instance = $_.InstanceName; Bytes = [long]$_.CookedValue
                                Kind = if ($_.Path.EndsWith('shared usage')) { 'Shared' } else { 'Dedicated' } }
                        } | Export-Csv -LiteralPath $Output -Append -NoTypeInformation
                        Start-Sleep -Milliseconds 500
                    }
                }
            }
        }
    }

    Push-Location (Split-Path $PSScriptRoot -Parent)
    try {
        $arguments = @('test', 'InvoiceDesk.slnx', '--no-restore', '--filter', 'Category=RealOcr',
            '--logger', 'console;verbosity=detailed', '--logger', "trx;LogFileName=$trxName", '--results-directory', $directory.FullName)
        dotnet @arguments 2>&1 | Tee-Object -FilePath $resultLog
        $testExit = $LASTEXITCODE
    } finally { Pop-Location }
} finally {
    foreach ($sampler in $board,$process) {
        if ($sampler -and !$sampler.HasExited) { Stop-Process -InputObject $sampler; $sampler.WaitForExit() }
    }
    if ($wddm) {
        Stop-Job -Job $wddm
        $wddm.ChildJobs.Error | Out-File -LiteralPath "$wddmFile.errors"
        Remove-Job -Job $wddm
    }
    $env:INVOICE_DESK_OCR_TEST_CONFIG = $oldConfig
}

$test = $null
if (Test-Path -LiteralPath $trx) {
    $report = [xml](Get-Content -LiteralPath $trx -Raw)
    $test = $report.SelectNodes("//*[local-name()='UnitTestResult']") |
        Where-Object { $_.GetAttribute('testName') -match 'SyntheticInvoicesThroughActualLocalEngines' } | Select-Object -First 1
}
$real = if (!$test) { 'NotExecuted' } elseif ($test.GetAttribute('outcome') -in 'NotExecuted','Skipped') { 'Skipped' }
    elseif ($testExit -eq 0 -and $test.GetAttribute('outcome') -eq 'Passed') { 'Passed' } else { 'Failed' }
$runtime = @()
if ($test) {
    $executionLog = $test.InnerText
    if ($executionLog -notmatch 'OCR-CUDA' -and (Test-Path -LiteralPath $resultLog)) {
        $executionLog = Get-Content -LiteralPath $resultLog -Raw
    }
    foreach ($match in [regex]::Matches($executionLog, '(?m)^[^\r\n]*?OCR-CUDA (\{[^\r\n]+\})\s*$')) {
        $runtime += ($match.Groups[1].Value | ConvertFrom-Json)
    }
}
$matchedGpu = $target -and $runtime.Count -gt 0 -and @($runtime | Where-Object {
    $_.GpuLayers -gt 0 -and (PciKey $_.PciBusId) -eq (PciKey $target.Pci.Trim())
}).Count -eq $runtime.Count
$start = [datetimeoffset]::MinValue
$end = [datetimeoffset]::MaxValue
if ($test) {
    [void][datetimeoffset]::TryParse($test.GetAttribute('startTime'), [ref]$start)
    [void][datetimeoffset]::TryParse($test.GetAttribute('endTime'), [ref]$end)
}
$boards = @(Read-Samples $boardFile @('Time','UUID','Pci','Used','Utilization') | ForEach-Object {
    $usage = 0
    $time = [datetimeoffset]::MinValue
    if ($target -and ([string]$_.UUID).Trim() -eq $target.UUID.Trim() -and
        [datetimeoffset]::TryParse($_.Time, [ref]$time) -and $time -ge $start -and $time -le $end -and
        [int]::TryParse(([string]$_.Used).Trim(), [ref]$usage) -and $usage -ge 0) { $usage }
})
$boardStats = $boards | Measure-Object -Maximum
$runtimeProcessIds = @($runtime | ForEach-Object { $_.ProcessId; $_.EarlierProcessIds } |
    Where-Object { $_ -gt 0 } | ForEach-Object { "$_" } | Sort-Object -Unique)
$procStats = Read-Samples $processFile @('UUID','Pid','Used') | ForEach-Object {
    $usage = 0
    if ($target -and ([string]$_.UUID).Trim() -eq $target.UUID.Trim() -and
        ([string]$_.Pid).Trim() -in $runtimeProcessIds -and
        [int]::TryParse(([string]$_.Used).Trim(), [ref]$usage) -and $usage -gt 0) { $usage }
} | Measure-Object -Maximum
$telemetry = if (!$target) { 'TargetUnavailable' } elseif (!$matchedGpu) { 'InferenceGpuUnverified' }
    elseif ($boardStats.Count -ge 2 -and $boardStats.Maximum -gt 0) { 'Measured' } else { 'Unavailable' }
$processSource = if ($procStats.Count) { 'NvidiaSmi' } else { 'Unavailable' }
$processPeak = if ($procStats.Count) { $procStats.Maximum } else { $null }
$sharedPeak = $null
if ($matchedGpu -and (Test-Path -LiteralPath $wddmFile)) {
    $samples = @(Import-Csv -LiteralPath $wddmFile | Where-Object {
        $_.Instance -match '^pid_([0-9]+)_' -and $Matches[1] -in $runtimeProcessIds
    })
    function WddmPeak([string]$Kind) {
        $stats = $samples | Where-Object Kind -EQ $Kind |
            Group-Object -Property { "$($_.Time)/$(([regex]::Match($_.Instance, '^pid_([0-9]+)_')).Groups[1].Value)" } |
            ForEach-Object { ($_.Group | Measure-Object -Property Bytes -Sum).Sum / 1MB } | Measure-Object -Maximum
        if ($stats.Count -gt 0) { return [math]::Round($stats.Maximum, 1) }
        return $null
    }
    $sharedPeak = WddmPeak 'Shared'
    if (!$processPeak) {
        $processPeak = WddmPeak 'Dedicated'
        if ($processPeak) { $processSource = 'WddmDedicatedUsage' }
    }
}
$baseline = 0
$validBaseline = $target -and [int]::TryParse($target.Used.Trim(), [ref]$baseline)
$verdict = if (!$TargetMiB -or $telemetry -ne 'Measured') { 'NotEvaluated' }
    elseif ($boardStats.Maximum -lt $TargetMiB) { 'Passed' } else { 'Exceeded' }

$summary = [pscustomobject]@{
    RealOcr = $real
    GpuPciBusId = if ($target) { $target.Pci.Trim() } else { $null }
    Gpu = if ($target) { $target.Name.Trim() } else { $null }
    Driver = if ($target) { $target.Driver.Trim() } else { $null }
    BoardTelemetry = $telemetry
    BoardSamples = $boardStats.Count
    PeakBoardMiB = if ($boardStats.Maximum -gt 0) { $boardStats.Maximum } else { $null }
    BaselineBoardMiB = if ($validBaseline) { $baseline } else { $null }
    PeakOcrProcessMiB = $processPeak
    PeakSharedOcrProcessMiB = $sharedPeak
    SharedProcessTelemetry = if ($null -eq $sharedPeak) { 'Unavailable' } else { 'WddmAllAdaptersForOcrProcess' }
    ProcessTelemetry = $processSource
    ProcessTelemetryScope = switch ($processSource) {
        'NvidiaSmi' { 'TargetAdapter' }
        'WddmDedicatedUsage' { 'AllAdaptersForOcrProcess' }
        default { 'Unavailable' }
    }
    TestDurationSeconds = if ($test -and $test.GetAttribute('duration')) { ([timespan]::Parse($test.GetAttribute('duration'))).TotalSeconds } else { $null }
    LogBufferMiB = @($runtime.LogBufferMiB | Sort-Object -Unique)
    TargetMiB = $TargetMiB
    TargetVerdict = $verdict
    ProcessTargetVerdict = if (!$TargetMiB -or !$matchedGpu -or !$processPeak -or $processSource -ne 'NvidiaSmi') { 'NotEvaluated' }
        elseif ($processPeak -lt $TargetMiB) { 'Passed' } else { 'Exceeded' }
    Execution = $runtime
}
$summary | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $directory.FullName 'summary.json') -Encoding utf8
$summary
if ($real -ne 'Passed') { exit 1 }
