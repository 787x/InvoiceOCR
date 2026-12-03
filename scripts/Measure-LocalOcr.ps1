[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Config,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$directory = New-Item -ItemType Directory -Force -Path $OutputDirectory
$env:INVOICE_DESK_OCR_TEST_CONFIG = (Resolve-Path -LiteralPath $Config).Path
$smi = (Get-Command nvidia-smi.exe).Source
& $smi --query-gpu=timestamp,name,pci.bus_id,driver_version,memory.total,memory.used --format=csv |
    Set-Content -LiteralPath (Join-Path $directory.FullName 'baseline.csv') -Encoding utf8
$sampleParameters = @{
    FilePath = $smi
    ArgumentList = @('--query-gpu=timestamp,name,pci.bus_id,driver_version,memory.total,memory.used,utilization.gpu',
        '--format=csv,nounits', '--loop-ms=100')
    WindowStyle = 'Hidden'
    PassThru = $true
    RedirectStandardOutput = Join-Path $directory.FullName 'gpu.csv'
    RedirectStandardError = Join-Path $directory.FullName 'gpu-errors.txt'
}
$sample = Start-Process @sampleParameters
try {
    Push-Location (Split-Path $PSScriptRoot -Parent)
    try {
        dotnet test InvoiceDesk.slnx --no-restore --filter 'Category=RealOcr' --logger 'console;verbosity=detailed' 2>&1 |
            Tee-Object -FilePath (Join-Path $directory.FullName 'inference.log')
        $testExit = $LASTEXITCODE
    } finally { Pop-Location }
} finally {
    if (!$sample.HasExited) { Stop-Process -InputObject $sample }
}
$csv = Get-Content -LiteralPath (Join-Path $directory.FullName 'gpu.csv') | ForEach-Object { $_ -replace ',\s*', ',' }
$csv | ConvertFrom-Csv | Group-Object -Property 'pci.bus_id' | ForEach-Object {
    $usage = $_.Group | ForEach-Object {
        $value = 0
        if ([int]::TryParse($_.'memory.used [MiB]', [ref]$value)) { $value }
    }
    $stats = $usage | Measure-Object -Maximum
    [pscustomobject]@{ Device = $_.Name; PeakBoardMiB = $stats.Maximum; Samples = $stats.Count }
}
exit $testExit
