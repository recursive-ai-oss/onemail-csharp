# Runs one of the oracle scripts on a machine somebody else uses as their own: it refuses when an Outlook is already open or the machine was
# touched in the last ten minutes, takes the shared lock, and records the Outlook settings the first time, so that Restore.ps1 can put them back.
# Everything (work files, state, results) stays under -Dir.
#
#   Laptop.ps1 -Dir <our folder> -Lock <lock file> -Script <Check-Stores.ps1|...> [-ArgsFile <json of its parameters; {root} is this folder>]
# Starting Outlook writes to the settings and the OneDrive folder of the signed-in user, even with an empty profile of its own. Never start
# it, not even as a trial, on a machine that belongs to a person without that person's consent.
param([Parameter(Mandatory)][string]$Dir, [Parameter(Mandatory)][string]$Lock, [Parameter(Mandatory)][string]$Script, [string]$ArgsFile = "")
$ErrorActionPreference = "Stop"
Import-Module "$PSScriptRoot\Oracle.psm1" -Force
if (Get-Process OUTLOOK, olk, SCANPST -ErrorAction SilentlyContinue) { "Outlook or the repair tool is already open: nothing was done"; exit 3 }
$idle = Get-IdleSeconds
if ($idle -lt 600) { "the machine was used $([int]$idle) s ago: nothing was done"; exit 3 }
& "$PSScriptRoot\Lock.ps1" -Action acquire -Path $Lock -Instance onemail -MaxWaitMinutes 0
if ($LASTEXITCODE -ne 0) { exit 75 }
try {
    New-Item -ItemType Directory -Force "$Dir\state" | Out-Null
    if (-not (Test-Path "$Dir\state\before.json")) { Get-OutlookState | ConvertTo-Json -Depth 8 -Compress | Set-Content "$Dir\state\before.json" -Encoding UTF8; "settings recorded" }
    $splat = @{}
    if ($ArgsFile) { (Get-Content $ArgsFile -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $splat[$_.Name] = if ($_.Value -is [string]) { $_.Value.Replace("{root}", $PSScriptRoot) } else { $_.Value } } }
    & "$PSScriptRoot\$Script" @splat
} finally {
    & "$PSScriptRoot\Lock.ps1" -Action release -Path $Lock
}
