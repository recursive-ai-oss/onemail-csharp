# Removes what the oracle runs made: an Outlook they left behind, their dialog watchers, their profile and their work folder (the copies of
# the checked files, the stores and the results, so copy the results away first).
#
#   Cleanup.ps1 -Dir <our folder> [-Profile OneMailOracle]
param([Parameter(Mandatory)][string]$Dir, [string]$Profile = "OneMailOracle")
Import-Module "$PSScriptRoot\Oracle.psm1" -Force
Stop-OurOutlook
Get-ChildItem "$Dir\work\watcher-*.pid" -ErrorAction SilentlyContinue | ForEach-Object { $id = [int](Get-Content $_.FullName); if (Get-Process -Id $id -ErrorAction SilentlyContinue) { Stop-Process -Id $id -Force } }
$root = "HKCU:\Software\Microsoft\Office\16.0\Outlook"
Remove-Item "$root\Profiles\$Profile" -Recurse -ErrorAction SilentlyContinue
if ((Get-ItemProperty $root -ErrorAction SilentlyContinue).DefaultProfile -eq $Profile) { Remove-ItemProperty $root -Name DefaultProfile }
if ($Profile -like "OneMail*") { Remove-Item "$env:APPDATA\Microsoft\Outlook\$Profile*" -Force -ErrorAction SilentlyContinue }
# The folder given and the one the check scripts use when none is given; only a folder with their marker is removed.
foreach ($d in $Dir, "$env:USERPROFILE\onemail") {
    if (-not (Test-Path -LiteralPath $d)) { continue }
    if (Test-Path -LiteralPath "$d\.onemail-oracle") { Remove-Item -LiteralPath $d -Recurse -Force; "removed $d" } else { "left alone (not made by these scripts): $d" }
}
"cleaned: profile $Profile"
