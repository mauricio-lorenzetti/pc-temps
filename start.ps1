# Usage:  .\start.ps1        normal run
#         .\start.ps1 -Dev   rebuilds/restarts on C# changes (dotnet watch); open pages reload themselves
param([switch]$Dev)

$ErrorActionPreference = 'Stop'
$id = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $id.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $devArg = if ($Dev) { ' -Dev' } else { '' }
    Start-Process pwsh -Verb RunAs -ArgumentList '-NoExit','-ExecutionPolicy','Bypass','-Command',"Set-Location -LiteralPath '$PSScriptRoot'; & '$PSCommandPath'$devArg"
    return
}
Set-Location -LiteralPath $PSScriptRoot

$rule = 'RemoteMonitor 8085'
if (-not (Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName $rule -Direction Inbound -Action Allow -Protocol TCP -LocalPort 8085 `
        -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null
    Write-Host "Created firewall rule '$rule'"
}

Write-Host "Open from your phone:"
Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.IPAddress -ne '127.0.0.1' -and $_.IPAddress -notlike '169.254.*' } |
    ForEach-Object { Write-Host "  http://$($_.IPAddress):8085" }

if ($Dev) {
    # uses the "http" launch profile (0.0.0.0:8085, Development)
    dotnet watch --project server --non-interactive
} else {
    dotnet run -c Release --project server --no-launch-profile
}
