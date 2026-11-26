#Requires -Version 5.1
# Tests for Protect-CollectorData.ps1 and Repair-CollectorSecurity.ps1 on real temp folders with a faked service/MSI. No elevation: the current user stands in for a trusted identity.
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\Test-CollectorSecurityRepair.ps1
$ErrorActionPreference = 'Stop'
$tools = Split-Path -Parent $PSScriptRoot
$pass = 0; $fail = 0
function Check([string]$n, $c) { if ($c) { $script:pass++; Write-Host "  ok   $n" } else { $script:fail++; Write-Host "  FAIL $n" -ForegroundColor Red } }

. (Join-Path $tools 'Repair-CollectorSecurity.ps1') -LibraryOnly
$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$script:LcTrusted = @('S-1-5-18', 'S-1-5-32-544', $me); $script:LcOwner = ''
$root = Join-Path ([IO.Path]::GetTempPath()) ('lc-repair-' + [guid]::NewGuid().ToString('N'))

function Add-Users([string]$p) {
    $d = New-Object IO.DirectoryInfo($p); $s = $d.GetAccessControl()
    $s.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')), 'ReadAndExecute, CreateFiles, CreateDirectories', 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
    $d.SetAccessControl($s)
}
function New-World([string]$url = 'https://192.168.20.61', [hashtable]$o = @{}) {
    if (Test-Path $root) { $script:LcTrusted = @('S-1-5-18', 'S-1-5-32-544', $me); Protect-LcFolder $root | Out-Null; Remove-Item $root -Recurse -Force }
    $script:Data = Join-Path $root 'LiderCollector'; $script:BackupRoot = Join-Path $root 'LiderCollector-pilot-backup'
    New-Item -ItemType Directory -Force (Join-Path $script:Data 'logs'), (Join-Path $script:BackupRoot 'b1') | Out-Null
    $script:cfgText = '{"server_url":"' + $url + '","allow_http":true,"collector_id":14,"enrolled_bios_uuid":"B-1","heartbeat_interval_seconds":300}'
    [IO.File]::WriteAllText((Join-Path $script:Data 'collector.json'), $script:cfgText)
    [IO.File]::WriteAllBytes((Join-Path $script:Data 'secure.dat'), [byte[]](1..40)); [IO.File]::WriteAllBytes((Join-Path $script:Data 'queue.db'), [byte[]](1..200))
    [IO.File]::WriteAllText((Join-Path $script:Data 'logs\collector-1.log'), 'x'); [IO.File]::WriteAllText((Join-Path $script:BackupRoot 'b1\secure.dat'), 'copy')
    Add-Users $script:Data; Add-Users $script:BackupRoot
    $script:F = @{ svc = 'Running'; ver = '1.8.0'; inventory = $true; stopWorks = $true; calls = @() }
    foreach ($k in $o.Keys) { $script:F[$k] = $o[$k] }
    $script:repairApply = $true; $script:repairWait = 0; $script:ReportDir = $root
}
function Get-SvcStatus { $script:F.svc }
function Stop-CollectorService([int]$t) { $script:F.calls += 'stop'; if (-not $script:F.stopWorks) { return $false }; $script:F.svc = 'Stopped'; return $true }
function Start-CollectorService([int]$t) { $script:F.calls += 'start'; $script:F.svc = 'Running'; return $true }
function Get-InstalledVersionOrNull { [version]$script:F.ver }
function Get-AcceptedInventorySince($d, $s) { [pscustomobject]@{ InventorySent = $script:F.inventory; Problems = 0 } }
function Start-Sleep { }
function Show-DiskCounters { }
function Run { $r = @(Invoke-Repair 3>$null); [int]$r[-1] }
function Cfg { Get-Content (Join-Path $script:Data 'collector.json') -Raw | ConvertFrom-Json }

Write-Host '== parse'
foreach ($f in 'Protect-CollectorData.ps1', 'Repair-CollectorSecurity.ps1') { $e = $null; [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $tools $f), [ref]$null, [ref]$e); Check "$f has no syntax errors" ($e.Count -eq 0) }

Write-Host '== audit changes nothing'
New-World; $script:repairApply = $false
$aclBefore = (New-Object IO.DirectoryInfo($Data)).GetAccessControl().GetSecurityDescriptorSddlForm('Access')
Check 'exposed folder is reported' (@(Get-LcFindings $Data).Count -gt 0)
Check 'audit exits 0 and touches nothing' ((Run) -eq 0 -and $F.calls.Count -eq 0 -and ((Get-Content (Join-Path $Data 'collector.json') -Raw) -eq $cfgText) -and ((New-Object IO.DirectoryInfo($Data)).GetAccessControl().GetSecurityDescriptorSddlForm('Access') -eq $aclBefore))

Write-Host '== repair'
New-World
$sec = (Get-FileHash (Join-Path $Data 'secure.dat')).Hash; $q = (Get-FileHash (Join-Path $Data 'queue.db')).Hash
$rc = Run; $c = Cfg
Check 'exit 0' ($rc -eq 0)
Check 'no foreign access left on the data folder and the backup folder' (@(Get-LcFindings $Data).Count -eq 0 -and @(Get-LcFindings $BackupRoot).Count -eq 0)
Check 'inheritance is off on both folders' ((New-Object IO.DirectoryInfo($Data)).GetAccessControl().AreAccessRulesProtected -and (New-Object IO.DirectoryInfo($BackupRoot)).GetAccessControl().AreAccessRulesProtected)
Check 'allow_http is false, every other key kept' ($c.allow_http -eq $false -and $c.collector_id -eq 14 -and $c.server_url -eq 'https://192.168.20.61' -and $c.heartbeat_interval_seconds -eq 300)
Check 'secure.dat and queue.db unchanged and still readable' ((Get-FileHash (Join-Path $Data 'secure.dat')).Hash -eq $sec -and (Get-FileHash (Join-Path $Data 'queue.db')).Hash -eq $q)
Check 'stopped before changing, started after' (($F.calls -join ',') -eq 'stop,start' -and $F.svc -eq 'Running')
Check 'a report, an ACL save file and a config backup exist' (@(Get-ChildItem $root -Filter 'repair-report-*.txt').Count -ge 1 -and @(Get-ChildItem $root -Filter 'acl-before-*.txt').Count -ge 1 -and @(Get-ChildItem $Data -Filter 'collector.json.before-repair-*').Count -eq 1)

Write-Host '== failure restores the previous state'
New-World -o @{ inventory = $false }
function Sddls { @($Data, "$Data\logs", "$Data\logs\collector-1.log", "$Data\secure.dat", "$Data\collector.json") | ForEach-Object { (Get-Acl -LiteralPath $_).GetSecurityDescriptorSddlForm('Access') } }
$aclWas = (Sddls) -join '|'
$rc = Run
Check 'no accepted inventory -> exit 1' ($rc -eq 1)
Check 'the previous permissions are back, item by item' (((Sddls) -join '|') -eq $aclWas)
Check 'collector.json is byte-identical to the original' ((Get-Content (Join-Path $Data 'collector.json') -Raw) -eq $cfgText)
Check 'the service is running again' ($F.svc -eq 'Running')

Write-Host '== refusals'
New-World -o @{ stopWorks = $false }; Check 'a service that will not stop: nothing changed' ((Run) -eq 2 -and (Get-Content (Join-Path $Data 'collector.json') -Raw) -eq $cfgText)
New-World 'http://192.168.20.61'; Run | Out-Null; Check 'on an http address allow_http is left on (the service needs it)' ((Cfg).allow_http -eq $true)

Write-Host '== planted content in an open folder'
New-World
New-Item -ItemType Directory -Force (Join-Path $Data 'updates\run') | Out-Null; Set-Content (Join-Path $Data 'updates\run\planted.dll') 'evil'
$outside = "$root-outside"; New-Item -ItemType Directory -Force $outside | Out-Null; Set-Content (Join-Path $outside 'victim.txt') 'v'
cmd.exe /c "mklink /J `"$(Join-Path $Data 'link')`" `"$outside`"" | Out-Null
$r = Protect-LcFolder $Data
Check 'the updates folder is removed' ($r.UpdatesRemoved -and -not (Test-Path (Join-Path $Data 'updates')))
Check 'the junction is removed, its target untouched' ($r.LinksRemoved -eq 1 -and -not (Test-Path (Join-Path $Data 'link')) -and (Get-Content (Join-Path $outside 'victim.txt')) -eq 'v')
Remove-Item $outside -Recurse -Force
Set-Content (Join-Path $Data 'enrollment.json') '{}'; Add-Users $Data; $s = (New-Object IO.DirectoryInfo($Data)).GetAccessControl(); $s.SetAccessRuleProtection($false, $true); (New-Object IO.DirectoryInfo($Data)).SetAccessControl($s)
$script:LcTrusted = @('S-1-5-18', 'S-1-5-32-544', 'S-1-5-32-545')     # the owner (current user) is NOT trusted now
$r = Protect-LcFolder $Data
Check 'a bootstrap file owned by an untrusted account is set aside' (-not (Test-Path (Join-Path $Data 'enrollment.json')) -and $r.Quarantined.Count -eq 1)
$script:LcTrusted = @('S-1-5-18', 'S-1-5-32-544', $me)

Write-Host '== backups of the GPO upgrade script, and owner reset'
New-World
$up = Join-Path $root 'LiderCollectorUpgrade'; New-Item -ItemType Directory -Force $up | Out-Null; Set-Content (Join-Path $up 'secure.dat') 'copy'; Add-Users $up
Check 'the GPO upgrade backup folder is locked too' ((Run) -eq 0 -and @(Get-LcFindings $up).Count -eq 0)
New-World
$script:LcOwner = $me                     # the owner path of a real (elevated) run, with an owner a normal user may set
$r = Protect-LcFolder $Data
Check 'owners are set without errors and the audit is clean' (@($r.Errors).Count -eq 0 -and @(Get-LcFindings $Data).Count -eq 0)
$script:LcOwner = ''

try { Protect-LcFolder $root | Out-Null; Remove-Item $root -Recurse -Force } catch { }
Write-Host ''; Write-Host ("{0} passed, {1} failed" -f $pass, $fail); exit $(if ($fail) { 1 } else { 0 })
