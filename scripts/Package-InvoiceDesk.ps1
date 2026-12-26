[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('lite','standard','full')][string]$Edition,
    [Parameter(Mandatory)][string]$PublishedDirectory,
    [Parameter(Mandatory)][string]$Destination
)

$ErrorActionPreference = 'Stop'
$folder = (Resolve-Path -LiteralPath $PublishedDirectory).Path
& (Join-Path $PSScriptRoot 'Test-Publish.ps1') -PublishedDirectory $folder
$ocr = Join-Path $folder 'Ocr'
$models = Join-Path $ocr 'models'
foreach ($file in 'Xiaomi-OCR-0.gguf','mmproj-f16.gguf') {
    if ((Test-Path -LiteralPath (Join-Path $models $file) -PathType Leaf) -ne ($Edition -eq 'full')) {
        throw "Unexpected model layout for $Edition ($file)"
    }
}
if ($Edition -eq 'lite') {
    foreach ($dir in 'python','llama','models') {
        if (Test-Path -LiteralPath (Join-Path $ocr $dir)) { throw "Unexpected OCR directory: $dir" }
    }
} else {
    if (!(Test-Path -LiteralPath (Join-Path $ocr 'llama/llama-server.exe') -PathType Leaf)) {
        throw 'Missing llama-server.exe'
    }
    & (Join-Path $ocr 'python/python.exe') -I -B (Join-Path $PSScriptRoot 'check_cpu_ocr.py') $models (Join-Path $ocr 'paddle_worker.py')
    if ($LASTEXITCODE) { throw 'PP-OCRv6 test failed' }
}
$null = New-Item -ItemType Directory -Force -Path $Destination
$zip = Join-Path $Destination "InvoiceDesk-win-x64-$Edition.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($folder, [IO.Path]::GetFullPath($zip))
Get-Item -LiteralPath $zip
