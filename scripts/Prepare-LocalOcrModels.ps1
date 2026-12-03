[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [ValidateSet('Q4_K_M','Q8_0')][string]$Quantization = 'Q4_K_M',
    [ValidateSet('medium','small')][string]$Variant = 'medium',
    [string]$ExistingXiaomiQ4,
    [switch]$MatchedGguf
)

$ErrorActionPreference = 'Stop'
$Root = [IO.Path]::GetFullPath($Directory)
$null = New-Item -ItemType Directory -Force -Path $Root
function Get-VerifiedFile([string]$Url, [string]$Path, [string]$Sha) {
    if ((Test-Path -LiteralPath $Path -PathType Leaf) -and (Get-FileHash -LiteralPath $Path).Hash -eq $Sha) { return }
    $partial = "$Path.partial"
    & curl.exe --fail --location --silent --show-error --retry 2 --output $partial $Url
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $partial).Hash -ne $Sha) { throw "Download or SHA-256 verification failed for $Url." }
    Move-Item -LiteralPath $partial -Destination $Path -Force
}

$llama = Join-Path $Root 'llama-cuda12.4'
$release = 'https://github.com/ggml-org/llama.cpp/releases/download/b10568'
$packages = @{
    'llama-b10568-bin-win-cuda-12.4-x64.zip' = '21ea6ac44781451ad8aec1855d71bddb60a6bd01c257be76807e3604e008895a'
    'cudart-llama-bin-win-cuda-12.4-x64.zip' = '8c79a9b226de4b3cacfd1f83d24f962d0773be79f1e7b75c6af4ded7e32ae1d6'
}
foreach ($file in $packages.Keys) {
    $zip = Join-Path $Root $file
    Get-VerifiedFile "$release/$file" $zip $packages[$file]
    Expand-Archive -LiteralPath $zip -DestinationPath $llama -Force
}

if ($ExistingXiaomiQ4 -and ($MatchedGguf -or $Quantization -ne 'Q4_K_M')) {
    throw 'ExistingXiaomiQ4 requires the default Q4_K_M family.'
}
if ($Quantization -eq 'Q4_K_M' -and !$MatchedGguf) {
    $sha = '1e497ff06b91a3d822c543066df3e9ef69c62c5423be09d739dfa1db55630d3a'
    if ($ExistingXiaomiQ4) {
        $weight = [IO.Path]::GetFullPath($ExistingXiaomiQ4)
        if ((Get-FileHash -LiteralPath $weight).Hash -ne $sha) {
            throw 'The existing Q4 weight does not match the pinned prithivMLmods conversion.'
        }
    } else {
        $weight = Join-Path $Root 'Xiaomi-OCR-0.Q4_K_M.gguf'
        Get-VerifiedFile 'https://huggingface.co/prithivMLmods/Xiaomi-OCR-0-GGUF/resolve/7bbfa072e0f3d70ac722e26fbccef5b9f64b7121/Xiaomi-OCR-0.Q4_K_M.gguf' $weight $sha
    }
    $projector = Join-Path $Root 'mmproj-f16.gguf'
    Get-VerifiedFile 'https://github.com/xzl01/Xiaomi-OCR-0-GGUF/releases/download/v1.0.0/mmproj-f16.gguf' $projector '037e6a655ff168a5decb51c16dc819c06b7e19684441e98f00cb732c2ac61084'
} else {
    $xiaomi = 'https://huggingface.co/richardyoung/Xiaomi-OCR-0-GGUF/resolve/a0cb6d2813d1bf778f06d22bb7a78e35bc4287b8'
    $weights = @{
        'Q4_K_M' = '70256e1482297608b25a79dbd43db794e75d38b4999b65fc4b75f9c66e348e1f'
        'Q8_0' = 'ceb5897cb250056f8a0b09b733692c2bc4b48f1fed580778c54311b8db3b4eac'
    }
    $weight = Join-Path $Root "Xiaomi-OCR-0-$Quantization.gguf"
    $projector = Join-Path $Root 'mmproj-Xiaomi-OCR-0-F16.gguf'
    Get-VerifiedFile "$xiaomi/Xiaomi-OCR-0-$Quantization.gguf" $weight $weights[$Quantization]
    Get-VerifiedFile "$xiaomi/mmproj-Xiaomi-OCR-0-F16.gguf" $projector 'cd6a69a6fd4c36dbc5ca56bd1a5b9cfca3deb2043e645e95b8491e2fc0f29659'
}

$models = @{
    det = @('61323801669c338b7891481ec7bac61ce31b576a','eb13b44b25bb36f89528b68720af8a61d9cf381176107f465db1757b65d086e1','7298d5ead546584af2504d03355f881ac7a7bc0eb1e282d3e159277c1d0af871')
    rec = @('50c7eacafc52fa7bcf4194e8cd08e46f8558504b','9c09abf0957f7968c7586464b7397b84ad2387a0497a351af40e9acc71b673ba','991b700facf5b50a7de193468207d5f4255b538dde0d312ae3b7c7a9b6873129')
}
if ($Variant -eq 'small') {
    $models = @{
        det = @('28fe5895c24fd108c19eb3e8479f4ab385fbfc62','d73e0058b7a8086bbd57f3d10b8bcd4ff95363f67e06e2762b5e814fe9c9410e','193f435274bf9f0b5f71a929bbfbcf148282df7e633b34e7c373e8f44741b516')
        rec = @('b8f84f0b80c529de40b4fbb3544b84fa7233a513','5435fd747c9e0efe15a96d0b378d5bd157e9492ed8fd80edf08f30d02fa24634','ab078671bb49f06228eadccd34f1bb501e157f7a047095ffb943ba81512c77d1')
    }
}
foreach ($stage in 'det','rec') {
    $name = "PP-OCRv6_${Variant}_${stage}_onnx"
    $folder = Join-Path $Root $name
    $null = New-Item -ItemType Directory -Force -Path $folder
    $spec = $models[$stage]
    $base = "https://huggingface.co/PaddlePaddle/$name/resolve/$($spec[0])"
    Get-VerifiedFile "$base/inference.onnx" (Join-Path $folder 'inference.onnx') $spec[1]
    Get-VerifiedFile "$base/inference.yml" (Join-Path $folder 'inference.yml') $spec[2]
}

$settings = @{
    Server = Join-Path $llama 'llama-server.exe'
    Model = $weight
    Projector = $projector
    Python = Join-Path $Root '.venv/Scripts/python.exe'
    Detection = Join-Path $Root "PP-OCRv6_${Variant}_det_onnx"
    Recognition = Join-Path $Root "PP-OCRv6_${Variant}_rec_onnx"
    Variant = $Variant
}
$suffix = if ($MatchedGguf -and $Quantization -eq 'Q4_K_M') { '-matched' } else { '' }
$manifest = Join-Path $Root "ocr-$Quantization-$Variant$suffix.json"
$settings | ConvertTo-Json | Set-Content -LiteralPath $manifest -Encoding utf8
Write-Output $manifest
