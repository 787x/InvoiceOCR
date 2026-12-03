[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$ComponentCache,
    [ValidateSet('Q4_K_M','Q8_0')][string]$Quantization = 'Q4_K_M',
    [string]$ExistingXiaomiQ4
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
$cache = [IO.Path]::GetFullPath($ComponentCache)
$params = @{ Directory = $cache; Quantization = $Quantization }
if ($ExistingXiaomiQ4) { $params.ExistingXiaomiQ4 = $ExistingXiaomiQ4 }
$manifest = & (Join-Path $PSScriptRoot 'Prepare-LocalOcrModels.ps1') @params
$config = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json

uv python install 3.12.14
if ($LASTEXITCODE -ne 0) { throw 'Unable to prepare the portable Python runtime.' }
$python = uv python find --managed-python 3.12.14
if ($LASTEXITCODE -ne 0) { throw 'Unable to find the portable Python runtime.' }
dotnet publish (Join-Path $root 'src/Invoice.App') -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -o $output
if ($LASTEXITCODE -ne 0) { throw 'InvoiceDesk publish failed.' }

$ocr = Join-Path $output 'Ocr'
$runtime = Join-Path $ocr 'python'
$llama = Join-Path $ocr 'llama'
$models = Join-Path $ocr 'models'
$null = New-Item -ItemType Directory -Force -Path $runtime,$llama,$models
Copy-Item -Path (Join-Path (Split-Path $python) '*') -Destination $runtime -Recurse -Force
uv pip install --python (Join-Path $runtime 'python.exe') --target (Join-Path $runtime 'Lib/site-packages') --no-deps -r (Join-Path $PSScriptRoot 'requirements-ocr-win-x64.txt')
if ($LASTEXITCODE -ne 0) { throw 'Unable to install the pinned OCR worker packages.' }
Copy-Item -Path (Join-Path (Split-Path $config.Server) '*') -Destination $llama -Recurse -Force
Copy-Item -LiteralPath $config.Model -Destination (Join-Path $models 'Xiaomi-OCR-0.gguf') -Force
Copy-Item -LiteralPath $config.Projector -Destination (Join-Path $models 'mmproj-f16.gguf') -Force
foreach ($directory in $config.Detection,$config.Recognition) {
    $target = Join-Path $models (Split-Path $directory -Leaf)
    $null = New-Item -ItemType Directory -Force -Path $target
    Copy-Item -Path (Join-Path $directory '*') -Destination $target -Force
}
Write-Output (Join-Path $output 'InvoiceDesk.exe')
