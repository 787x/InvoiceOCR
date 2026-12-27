[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('lite','standard','full')][string]$Edition,
    [Parameter(Mandatory)][string]$PublishedDirectory,
    [Parameter(Mandatory)][string]$Destination
)

$ErrorActionPreference = 'Stop'
$folder = (Resolve-Path -LiteralPath $PublishedDirectory).Path
& (Join-Path $PSScriptRoot 'Test-Edition.ps1') -Edition $Edition -PublishedDirectory $folder
$null = New-Item -ItemType Directory -Force -Path $Destination
$zip = Join-Path $Destination "InvoiceDesk-win-x64-$Edition.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($folder, [IO.Path]::GetFullPath($zip))
Get-Item -LiteralPath $zip
