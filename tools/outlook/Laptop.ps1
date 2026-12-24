# Runs one of the oracle scripts on the Outlook machine: it refuses when an Outlook is already open or the machine was used in the last ten
# minutes, and holds the lock shared with other users of Office there while the script runs.
#
#   Laptop.ps1 -Dir <our folder> -Lock <lock file> -Script <Batch.ps1|...> [-ArgsFile <json of its parameters; {root} is this folder>]
#
# Cleanup.ps1 -Dir <our folder> removes what the runs made.
param([Parameter(Mandatory)][string]$Dir, [Parameter(Mandatory)][string]$Lock, [Parameter(Mandatory)][string]$Script, [string]$ArgsFile = "")
$ErrorActionPreference = "Stop"
Import-Module "$PSScriptRoot\Oracle.psm1" -Force
if (Get-Process OUTLOOK, olk, SCANPST -ErrorAction SilentlyContinue) { "Outlook or the repair tool is already open: nothing was done"; exit 3 }
$idle = Get-IdleSeconds
if ($idle -lt 600) { "the machine was used $([int]$idle) s ago: nothing was done"; exit 3 }
& "$PSScriptRoot\Lock.ps1" -Action acquire -Path $Lock -Instance onemail -MaxWaitMinutes 0
if ($LASTEXITCODE -ne 0) { exit 75 }
try {
    New-OracleWork $Dir
    $splat = @{}
    if ($ArgsFile) { (Get-Content $ArgsFile -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $splat[$_.Name] = if ($_.Value -is [string]) { $_.Value.Replace("{root}", $PSScriptRoot) } else { $_.Value } } }
    & "$PSScriptRoot\$Script" @splat
} finally {
    & "$PSScriptRoot\Lock.ps1" -Action release -Path $Lock
}
