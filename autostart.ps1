# Starts the PC Temps server silently (no window) as admin when you log in, via a scheduled task.
# Re-run after changing C# code: it rebuilds the app and restarts it.
#
#   .\autostart.ps1           build, install/update the task, (re)start the server
#   .\autostart.ps1 -Remove   stop the server and remove the task
#
# The task runs C:\Program Files\PC Temps\RemoteMonitor.exe directly. Settings (server\appsettings.json) and the page
# (server\wwwroot) are still read from server\, so editing them works live as before.
param([switch]$Remove)

$ErrorActionPreference = 'Stop'
$log = Join-Path $PSScriptRoot 'autostart.log'
$id = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $id.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $arg = if ($Remove) { ' -Remove' } else { '' }
    try {
        Start-Process pwsh -Verb RunAs -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-Command',"Set-Location -LiteralPath '$PSScriptRoot'; & '$PSCommandPath'$arg; Start-Sleep 4"
    } catch { Write-Host "Not installed: the admin prompt was declined or couldn't open. $($_.Exception.Message)" }
    return
}

$name   = 'PC Temps Monitor'
$server = Join-Path $PSScriptRoot 'server'
# Program Files, because the task runs this exe as admin: normal programs must not be able to replace it.
$app    = Join-Path $env:ProgramFiles 'PC Temps'
$exe    = Join-Path $app 'RemoteMonitor.exe'
$lnk    = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\PC Temps.lnk'
trap { "ERROR: $_" | Tee-Object $log; Start-Sleep 15; break }

function Stop-Server {
    if (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue) { Stop-ScheduledTask -TaskName $name }
    Get-Process RemoteMonitor -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep 2
}

if ($Remove) {
    Stop-Server
    Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue
    Remove-Item $lnk -ErrorAction SilentlyContinue
    "Stopped the server, removed task '$name' and the Start menu shortcut" | Tee-Object $log
    return
}

Stop-Server

# Install to Program Files (separate from server\bin, so dev builds never fight with the running copy).
dotnet publish $server -c Release -o $app --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# Firewall rule for the local network (same as start.ps1).
$rule = 'RemoteMonitor 8085'
if (-not (Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName $rule -Direction Inbound -Action Allow -Protocol TCP -LocalPort 8085 `
        -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null
}

$user = "$env:USERDOMAIN\$env:USERNAME"
$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $server -Argument "--contentRoot `"$server`""

# 30 s after logon, so FanControl and drivers are up before we start reading sensors.
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$trigger.Delay = 'PT30S'

# Interactive logon (not a service), so Windows notifications can still appear on your desktop.
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest

# No 3-day time limit; retry if it fails; never run two copies.
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) `
    -MultipleInstances IgnoreNew

Register-ScheduledTask -TaskName $name -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
    -Description 'Starts the PC Temps temperature server (http://<pc-ip>:8085) silently at logon.' -Force | Out-Null

# Start menu shortcut "PC Temps": runs the task, so it starts as admin without a UAC prompt
# (handy after choosing Exit in the tray menu).
$sh = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
$sh.TargetPath = "$env:SystemRoot\System32\schtasks.exe"
$sh.Arguments = "/run /tn `"$name`""
$sh.IconLocation = (Join-Path $server 'app.ico')
$sh.WindowStyle = 7   # minimized, so the brief schtasks console doesn't pop up
$sh.Description = 'Start the PC Temps temperature server'
$sh.Save()

Start-ScheduledTask -TaskName $name
"Built and installed task '$name' and Start menu shortcut for $user at $(Get-Date -Format s); server started (tray icon)." | Tee-Object $log
