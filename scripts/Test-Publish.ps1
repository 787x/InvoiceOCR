param([string]$PublishedDirectory)

$ErrorActionPreference = 'Stop'
$folder = $PublishedDirectory
if (!$folder) {
    $folder = Join-Path $env:RUNNER_TEMP 'InvoiceDesk 测试包'
    dotnet publish src/Invoice.App -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -o $folder
    if ($LASTEXITCODE) { throw 'Publish failed' }
}
foreach ($file in 'InvoiceDesk.exe','pdfium.dll','e_sqlite3.dll','webp.dll','webpdemux.dll','Ocr/paddle_worker.py','licenses/pdfium/pdfium.txt','licenses/local-ocr.md') {
    if (!(Test-Path -LiteralPath (Join-Path $folder $file) -PathType Leaf)) { throw "Missing $file" }
}
$process = Start-Process -FilePath (Join-Path $folder 'InvoiceDesk.exe') -WorkingDirectory $folder -WindowStyle Hidden -PassThru
try {
    $deadline = [DateTime]::UtcNow.AddMinutes(1)
    do {
        Start-Sleep -Milliseconds 500
        $process.Refresh()
        if ($process.HasExited) { throw "Unexpected exit: $($process.ExitCode)" }
        if ($process.MainWindowTitle -eq '发票整理台' -and $process.Responding) {
            if (!$process.CloseMainWindow() -or !$process.WaitForExit(30000) -or $process.ExitCode -ne 0) {
                throw 'Application failed to shut down cleanly'
            }
            return
        }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Main window did not become ready: $($process.MainWindowTitle)"
} finally {
    if (!$process.HasExited) { $process.Kill() }
    $process.Dispose()
}
