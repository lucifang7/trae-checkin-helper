# Trae Checkin Helper launcher
# Logic: if the local service is listening -> open the web panel;
# otherwise start the helper with --no-open, wait for the port, then open the panel.
$ErrorActionPreference = 'SilentlyContinue'

$exe = Join-Path $PSScriptRoot 'TraeCheckinHelper.exe'
$url = 'http://127.0.0.1:47823/'
$procName = 'TraeCheckinHelper'

function Test-Port {
    try {
        $client = New-Object Net.Sockets.TcpClient
        $iar = $client.BeginConnect('127.0.0.1', 47823, $null, $null)
        if (-not $iar.AsyncWaitHandle.WaitOne(400)) { $client.Close(); return $false }
        $client.EndConnect($iar)
        $client.Close()
        return $true
    } catch { return $false }
}

function Show-Tip($text) {
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.MessageBox]::Show($text, 'Trae Checkin Helper', 'OK', 'Information') | Out-Null
}

if (Test-Port) {
    Start-Process $url
    exit 0
}

Start-Process -FilePath $exe -ArgumentList '--no-open' -WorkingDirectory (Split-Path -Parent $exe)

$deadline = (Get-Date).AddSeconds(12)
while ((Get-Date) -lt $deadline) {
    if (Test-Port) { Start-Process $url; exit 0 }
    Start-Sleep -Milliseconds 300
}

Show-Tip "Helper service failed to start.`nRun directly: $exe"
exit 1
