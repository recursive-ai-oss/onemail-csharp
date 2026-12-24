# The whole check of a set of written files, in one run: Outlook opens every PST, MSG and OFT of the set, then the repair tool checks the PSTs
# under -ScanSet (never repairing). Run it through Laptop.ps1.
#
#   Batch.ps1 -Set <dir of files> -Out <result dir> -Dir <work dir> [-ScanSet <dir of PSTs>] [-Sample 100000]
#
# A whole run, from the repository root on a Linux machine with the corpora:
#   bash tools/outlook/make-write-set.sh <set>              # files written by this source tree
#   bash tools/outlook/ours-views.sh <set> <ours>           # what our reader sees in them
#   copy <set> and tools/outlook to the Outlook machine, then there:
#   Laptop.ps1 -Dir <work> -Lock <lock> -Script Batch.ps1 -ArgsFile args.json     # {"Set":..., "Out":..., "Dir":..., "ScanSet":...}
#   copy <out> back:
#   python3 tools/outlook/compare-views.py <out>/stores <ours> --details stores.txt
#   python3 tools/outlook/compare-views.py <out>/msgs <ours> --details msgs.txt
#   then Cleanup.ps1 -Dir <work> on the Outlook machine.
param(
    [Parameter(Mandatory)][string]$Set,
    [Parameter(Mandatory)][string]$Out,
    [Parameter(Mandatory)][string]$Dir,
    [string]$ScanSet = "",
    [int]$Sample = 100000
)
& "$PSScriptRoot\Check-Stores.ps1" -Set $Set -Out "$Out\stores" -Dir $Dir -Sample $Sample
& "$PSScriptRoot\Check-Msgs.ps1" -Set $Set -Out "$Out\msgs" -Dir $Dir
if ($ScanSet) { & "$PSScriptRoot\Run-ScanPst.ps1" -Set $ScanSet -Out "$Out\scanpst" }
"batch done"
