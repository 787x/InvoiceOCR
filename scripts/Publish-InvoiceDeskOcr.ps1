[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$ComponentCache,
    [ValidateSet('Q4_K_M','Q8_0')][string]$Quantization = 'Q4_K_M',
    [switch]$WithoutXiaomi,
    [string]$ExistingXiaomiQ4
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = [IO.Path]::GetFullPath($OutputDirectory)
$cache = [IO.Path]::GetFullPath($ComponentCache)
if ((Test-Path -LiteralPath $output) -and @(Get-ChildItem -LiteralPath $output -Force).Count -gt 0) {
    throw "Publish to a new or empty directory to avoid mixing OCR releases: $output"
}
$params = @{ Directory = $cache; WithoutXiaomi = $WithoutXiaomi }
if ($PSBoundParameters.ContainsKey('Quantization')) { $params.Quantization = $Quantization }
if ($ExistingXiaomiQ4) { $params.ExistingXiaomiQ4 = $ExistingXiaomiQ4 }
$prepared = & (Join-Path $PSScriptRoot 'Prepare-LocalOcrModels.ps1') @params
$config = Get-Content -LiteralPath $prepared -Raw | ConvertFrom-Json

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
uv pip install --python (Join-Path $runtime 'python.exe') --target (Join-Path $runtime 'Lib/site-packages') --link-mode copy --no-deps -r (Join-Path $PSScriptRoot 'requirements-ocr-win-x64.txt')
if ($LASTEXITCODE -ne 0) { throw 'Unable to install the pinned OCR worker packages.' }
Copy-Item -Path (Join-Path (Split-Path $config.Server) '*') -Destination $llama -Recurse -Force
if (!$WithoutXiaomi) {
    Copy-Item -LiteralPath $config.Model -Destination (Join-Path $models 'Xiaomi-OCR-0.gguf') -Force
    Copy-Item -LiteralPath $config.Projector -Destination (Join-Path $models 'mmproj-f16.gguf') -Force
}
foreach ($directory in $config.Detection,$config.Recognition) {
    $target = Join-Path $models (Split-Path $directory -Leaf)
    $null = New-Item -ItemType Directory -Force -Path $target
    foreach ($file in 'inference.onnx','inference.yml') {
        Copy-Item -LiteralPath (Join-Path $directory $file) -Destination $target
    }
}
$licenses = Join-Path $output 'licenses/ocr'
$null = New-Item -ItemType Directory -Force -Path $licenses
Copy-Item -Path (Join-Path $cache 'ocr-licenses/*') -Destination $licenses
$required = @(
    (Join-Path $output 'InvoiceDesk.exe'), (Join-Path $ocr 'paddle_worker.py'),
    (Join-Path $llama 'llama-server.exe'), (Join-Path $llama 'ggml-cuda.dll'), (Join-Path $llama 'cudart64_12.dll'),
    (Join-Path $runtime 'python.exe'), (Join-Path $runtime 'LICENSE.txt'),
    (Join-Path $licenses 'llama-LICENSE.txt'), (Join-Path $licenses 'ocr-APACHE-2.0.txt'),
    (Join-Path $output 'licenses/local-ocr.md')
)
if (!$WithoutXiaomi) {
    $required += (Join-Path $models 'Xiaomi-OCR-0.gguf'), (Join-Path $models 'mmproj-f16.gguf')
}
foreach ($file in $required) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Incomplete OCR release: $file" }
}
& (Join-Path $runtime 'python.exe') -I -B -c "import onnxruntime as ort; from paddleocr import PaddleOCR; assert 'CPUExecutionProvider' in ort.get_available_providers()"
if ($LASTEXITCODE -ne 0) { throw 'Bundled PP-OCRv6 CPU runtime validation failed.' }
Write-Output (Join-Path $output 'InvoiceDesk.exe')
