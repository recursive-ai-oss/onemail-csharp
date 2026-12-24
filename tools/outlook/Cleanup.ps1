# Use the shared Outlook machine only through its job scheduler, one job at a time; never reach it directly over ssh or scp.
# Ends what earlier oracle runs left behind: their scheduled tasks, Outlook, and the dialog-watcher processes they started.
# It needs no desktop session: powershell -NoProfile -ExecutionPolicy Bypass -File Cleanup.ps1
Get-ScheduledTask -TaskName 'OneMailOracle-*' -ErrorAction SilentlyContinue | ForEach-Object { Stop-ScheduledTask $_ -ErrorAction SilentlyContinue; Unregister-ScheduledTask $_ -Confirm:$false; "removed task $($_.TaskName)" }
Import-Module "$PSScriptRoot\Oracle.psm1" -Force
Stop-OurOutlook
Get-ChildItem "$env:USERPROFILE\onemail\work\watcher-*.pid" -ErrorAction SilentlyContinue | ForEach-Object { $id = [int](Get-Content $_); if (Get-Process -Id $id -ErrorAction SilentlyContinue) { "ending watcher $id"; Stop-Process -Id $id -Force }; Remove-Item $_ }
