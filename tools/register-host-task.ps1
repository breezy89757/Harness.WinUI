# Publishes Harness.Host and has Task Scheduler start it when you sign in, as you (the saved API key is DPAPI-encrypted
# for your account, so it can't run as a service account).  -Remove takes the scheduled task out again.
[CmdletBinding()]
param(
    [string] $InstallFolder = (Join-Path $env:LOCALAPPDATA 'Programs\Harness.Host'),
    [string] $DataRoot,
    [switch] $Remove
)

$ErrorActionPreference = 'Stop'
$name = 'Harness.Host'

if (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskName $name
    if ($Remove) {
        Unregister-ScheduledTask -TaskName $name -Confirm:$false
        Write-Host "Removed. The files in $InstallFolder are still there."
        return
    }
} elseif ($Remove) {
    Write-Host 'No scheduled task to remove.'
    return
}

dotnet publish (Join-Path $PSScriptRoot '..\src\Harness.Host') -c Release -o $InstallFolder
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

$action = @{ Execute = (Join-Path $InstallFolder 'Harness.Host.exe'); WorkingDirectory = $InstallFolder }
if ($DataRoot) { $action.Argument = "--data-root `"$DataRoot`"" }

Register-ScheduledTask -TaskName $name -Force `
    -Action (New-ScheduledTaskAction @action) `
    -Trigger (New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME") `
    -Principal (New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited) `
    -Settings (New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)) | Out-Null

Start-ScheduledTask -TaskName $name
Write-Host "Harness.Host is running and will start when you sign in."
