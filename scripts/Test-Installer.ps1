param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][ValidateSet('lite','standard','full')][string]$Edition
)
$ErrorActionPreference = 'Stop'
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\InvoiceDesk-${Edition}_is1"
if (Test-Path $key) { throw "Existing installation found, skipping destructive test: $key" }
$folder = Join-Path ([IO.Path]::GetTempPath()) "发票安装测试 $([guid]::NewGuid())"
function Invoke-SetupProcess($File, $Arguments) {
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode) { throw "$File exited with $($process.ExitCode)" }
}
$flags = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
$uninstall = Join-Path $folder 'unins000.exe'
try {
    Invoke-SetupProcess $Installer "$flags /DIR=`"$folder`""
    if (!(Test-Path $key) -or !(Test-Path $uninstall)) { throw 'Missing uninstall registration' }
    $marker = Join-Path $folder 'user-file.txt'
    Set-Content $marker 'keep'
    Invoke-SetupProcess $Installer $flags
    & (Join-Path $PSScriptRoot 'Test-Edition.ps1') -Edition $Edition -PublishedDirectory $folder
} finally {
    if (Test-Path $uninstall) { Invoke-SetupProcess $uninstall $flags }
}
if ((Test-Path $key) -or (Test-Path (Join-Path $folder 'InvoiceDesk.exe'))) { throw 'Uninstall failed' }
if ((Get-Content $marker) -ne 'keep') { throw 'User file removed' }
Remove-Item -LiteralPath $marker
if (!(Get-ChildItem -LiteralPath $folder -Force)) { Remove-Item -LiteralPath $folder }
