# Puts back the Outlook settings Laptop.ps1 recorded: removes the oracle's profile and whatever registry keys, values and files under the Outlook
# folders the runs added, and writes back values they removed. Prints what it did and what still differs.
#
#   Restore.ps1 -Dir <our folder> [-Profile OneMailOracle]
param([Parameter(Mandatory)][string]$Dir, [string]$Profile = "OneMailOracle")
Import-Module "$PSScriptRoot\Oracle.psm1" -Force
if (Get-Process OUTLOOK, olk, SCANPST -ErrorAction SilentlyContinue) { "Outlook or the repair tool is open: nothing was done"; exit 3 }
$before = Get-Content "$Dir\state\before.json" -Raw | ConvertFrom-Json
$root = "HKCU:\Software\Microsoft\Office\16.0\Outlook"
Remove-Item "$root\Profiles\$Profile" -Recurse -ErrorAction SilentlyContinue
if ($null -eq $before.defaultProfile) { Remove-ItemProperty $root -Name DefaultProfile -ErrorAction SilentlyContinue }
else { Set-ItemProperty $root -Name DefaultProfile -Value $before.defaultProfile }
$now = Get-OutlookState
# Keys that were not there before, deepest last so a removed parent takes its children with it.
foreach ($k in ($now.keys | Where-Object { $before.keys -notcontains $_ } | Sort-Object Length)) {
    if (Test-Path -LiteralPath "Registry::$k") { Remove-Item -LiteralPath "Registry::$k" -Recurse; "removed key $k" }
}
foreach ($v in ($now.values | Where-Object { $before.values -notcontains $_ })) {
    $key, $name = $v -split '\|', 2
    if (Test-Path -LiteralPath "Registry::$key") { Remove-ItemProperty -LiteralPath "Registry::$key" -Name $name -ErrorAction SilentlyContinue; "removed value $key $name" }
}
# Values Outlook removed are written back with the data recorded.
foreach ($v in ($before.saved | Where-Object { $now.values -notcontains $_.id })) {
    $key, $name = $v.id -split '\|', 2
    if (-not (Test-Path -LiteralPath "Registry::$key")) { New-Item -Path "Registry::$key" -Force | Out-Null }
    $data = switch ($v.kind) { "Binary" { ,[byte[]]@($v.data) } "MultiString" { ,[string[]]@($v.data) } default { $v.data } }
    New-ItemProperty -LiteralPath "Registry::$key" -Name $name -PropertyType $v.kind -Value $data -Force | Out-Null
    "restored value $key $name"
}
foreach ($f in ($now.files | Where-Object { $before.files -notcontains $_ })) {
    if ((Split-Path $f -Leaf) -like "$Profile*" -or $f -like "*\RoamCache\*") { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue; "removed file $f" }
    else { "new file left in place: $f" }
}
$after = Get-OutlookState
"default profile before: '$($before.defaultProfile)' after: '$($after.defaultProfile)'"
"profiles before: $($before.profiles -join ',') after: $($after.profiles -join ',')"
foreach ($x in 'keys', 'values', 'files') {
    $added = @($after.$x | Where-Object { $before.$x -notcontains $_ }); $gone = @($before.$x | Where-Object { $after.$x -notcontains $_ })
    "$x added $($added.Count), missing $($gone.Count)"
    $added | ForEach-Object { "  + $_" }; $gone | ForEach-Object { "  - $_" }
}
