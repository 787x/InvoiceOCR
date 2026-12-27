[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('lite','standard','full')][string]$Edition,
    [Parameter(Mandatory)][string]$PublishedDirectory,
    [Parameter(Mandatory)][string]$Destination,
    [string]$Version
)
$ErrorActionPreference = 'Stop'
$folder = (Resolve-Path -LiteralPath $PublishedDirectory).Path
if (!$Version) { $Version = (Get-Item -LiteralPath (Join-Path $folder 'InvoiceDesk.exe')).VersionInfo.FileVersion }
$output = (New-Item -ItemType Directory -Force -Path $Destination).FullName
$compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if (!$compiler) { $compiler = Get-Command "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" }
& $compiler.Source /Q "/O$output" "/DPublishDir=$folder" "/DEdition=$Edition" "/DVersion=$Version" (Join-Path $PSScriptRoot 'InvoiceDesk.iss') | Out-Host
if ($LASTEXITCODE) { throw "Inno Setup failed: $LASTEXITCODE" }
Get-Item -LiteralPath (Join-Path $output "InvoiceDesk-$Edition-Setup.exe")
