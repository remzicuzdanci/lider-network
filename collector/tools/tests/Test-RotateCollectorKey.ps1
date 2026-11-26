#Requires -Version 5.1
# Tests for ..\Rotate-CollectorKey.ps1 and the restore guard of Pilot-Upgrade.ps1: REAL DPAPI key stores on real temp folders; the service and the server are simulated.
# (The HTTPS probe itself and the Collector reading the new store are tested in LiderCollector.Tests\KeyRotationScriptTests.cs.)   No elevation needed.
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\Test-RotateCollectorKey.ps1
$ErrorActionPreference = 'Stop'
$tools = Split-Path -Parent $PSScriptRoot
$pass = 0; $fail = 0
function Check([string]$n, $c) { if ($c) { $script:pass++; Write-Host "  ok   $n" } else { $script:fail++; Write-Host "  FAIL $n" -ForegroundColor Red } }

. (Join-Path $tools 'Rotate-CollectorKey.ps1') -LibraryOnly
Add-Type -AssemblyName System.Security
$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$script:LcTrusted = @('S-1-5-18', 'S-1-5-32-544', $me); $script:LcOwner = ''
$root = Join-Path ([IO.Path]::GetTempPath()) ('lc-rotate-' + [guid]::NewGuid().ToString('N'))
$realRoot = (Resolve-Path (Join-Path $tools '..\..\..\envanter\deploy\pki\lider-root-ca.pem')).Path
$entropy = [Text.Encoding]::UTF8.GetBytes('LiderITONE.Collector.v1')
$script:known = New-Object System.Collections.Generic.List[string]     # every clear-text key the test learns; none may appear anywhere
$script:console = New-Object System.Text.StringBuilder
$script:reportFiles = New-Object System.Collections.Generic.List[string]

function Write-Store([string]$Path, [string]$Key) {
    $plain = [Text.Encoding]::UTF8.GetBytes('{"api_key":"' + $Key + '","vmware_password":"vm-pass-123"}')
    [IO.File]::WriteAllBytes($Path, [Security.Cryptography.ProtectedData]::Protect($plain, $entropy, 'LocalMachine'))
}
function Read-Store([string]$Path) { [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($Path), $entropy, 'LocalMachine')) | ConvertFrom-Json }
function Learn([string]$Path) { $k = (Read-Store $Path).api_key; if (-not $script:known.Contains($k)) { $script:known.Add($k) }; return $k }

# ── simulated computer and server ───────────────────────────────────────────────
function Get-SvcStatus { $script:F.svc }
function Stop-CollectorService([int]$t) { $script:F.calls += 'stop'; if (-not $script:F.stopWorks) { return $false }; $script:F.svc = 'Stopped'; return $true }
function Start-CollectorService([int]$t) { $script:F.calls += 'start'; if (-not $script:F.startWorks) { return $false }; $script:F.svc = 'Running'; return $true }
function Get-InstalledVersionOrNull { [version]'1.8.0' }
function Get-HostName { $script:F.host }
function Get-KeyProbe([string]$Store) {
    if ($script:F.probeError) { return 'error: ConnectFailure' }
    if ($script:F.acceptAll -or [LiderKeyTool]::KeyHash($Store) -eq $script:F.serverHash) { return 'accepted' } else { return 'rejected' }
}
function Get-AcceptedInventorySince($d, $s) { [pscustomobject]@{ InventorySent = $script:F.inventory; Problems = 0 } }
function Start-Sleep { }

function New-World {
    if (Test-Path $root) { Protect-LcFolder $root | Out-Null; Remove-Item $root -Recurse -Force }
    $script:Data = Join-Path $root 'LiderCollector'; $script:BackupRoot = Join-Path $root 'LiderCollector-pilot-backup'; $script:ReportDir = Join-Path $root 'report'
    New-Item -ItemType Directory -Force (Join-Path $Data 'logs'), (Join-Path $BackupRoot '20261101\LiderCollector'), $ReportDir | Out-Null
    $script:oldKey = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N'); $script:known.Add($script:oldKey)
    Write-Store (Join-Path $Data 'secure.dat') $script:oldKey
    Copy-Item (Join-Path $Data 'secure.dat') (Join-Path $BackupRoot '20261101\LiderCollector\secure.dat')
    Copy-Item $realRoot (Join-Path $Data 'lider-root-ca.pem')
    [IO.File]::WriteAllText((Join-Path $Data 'collector.json'), (@{ server_url = 'https://192.168.20.61'; collector_id = 14; custom_ca_cert_path = (Join-Path $Data 'lider-root-ca.pem') } | ConvertTo-Json))
    [IO.File]::WriteAllBytes((Join-Path $Data 'queue.db'), [byte[]](1..99))
    Protect-LcFolder $Data | Out-Null; Protect-LcFolder $BackupRoot | Out-Null
    $script:oldHash = [LiderKeyTool]::KeyHash((Join-Path $Data 'secure.dat'))
    $script:F = @{ svc = 'Running'; host = 'ITMANAGAMENT'; serverHash = $script:oldHash; inventory = $true; stopWorks = $true; startWorks = $true; probeError = $false; acceptAll = $false; calls = @() }
    $script:rotId = 14; $script:rotHost = 'ITMANAGAMENT'; $script:rotRecover = $false; $script:rotConfirm = $false; $script:rotWait = 0; $script:rotExtra = @()
}
function Live { Join-Path $Data 'secure.dat' }
function New-Store { Join-Path $Data 'secure.dat.new' }
function Stage { $s = Get-State; Get-Stage $s }
function Run([string]$Phase) {
    $out = @(Invoke-Rotation $Phase *>&1)
    $script:console.AppendLine(($out | Out-String)) | Out-Null
    if ($script:Report -and (Test-Path -LiteralPath $script:Report)) { $script:console.AppendLine((Get-Content -LiteralPath $script:Report -Raw)) | Out-Null }
    foreach ($f in @(Get-ChildItem $ReportDir -File -ErrorAction SilentlyContinue)) { $script:console.AppendLine((Get-Content -LiteralPath $f.FullName -Raw)) | Out-Null }
    foreach ($s in @(Get-ChildItem $Data -Filter 'secure.dat*' -ErrorAction SilentlyContinue)) { try { Learn $s.FullName | Out-Null } catch { } }
    return [int](@($out | Where-Object { $_ -is [int] })[-1])
}
function Server-Apply { $q = Get-Content (Join-Path $ReportDir 'rotation-request.json') -Raw | ConvertFrom-Json; if ($q.expected_current_hash -ne $F.serverHash) { throw 'server holds another key' }; $F.serverHash = $q.new_hash }
function Untouched { (Test-Path (Live)) -and [LiderKeyTool]::KeyHash((Live)) -eq $oldHash -and -not (Test-Path (New-Store)) -and @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*').Count -eq 0 -and (Stage) -eq 'none' }

Write-Host '== parse'
foreach ($f in 'Rotate-CollectorKey.ps1', 'CollectorKeyStore.ps1', 'Pilot-Upgrade.ps1') { $e = $null; [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $tools $f), [ref]$null, [ref]$e); Check "$f has no syntax errors" ($e.Count -eq 0) }

Write-Host '== refusals change nothing'
$cases = @(
    @{ n = 'another computer';                 set = { $F.host = 'OTHERPC' } },
    @{ n = 'another collector id';             set = { $script:rotId = 15 } },
    @{ n = 'a folder still open to Users';     set = { & icacls.exe $BackupRoot /grant '*S-1-5-32-545:(OI)(CI)R' /Q | Out-Null } },
    @{ n = 'an update in progress';            set = { Set-Content (Join-Path $Data 'update-plan.json') '{}' } },
    @{ n = 'the server rejects the current key'; set = { $F.serverHash = ('0' * 64) } },
    @{ n = 'the server cannot be reached';     set = { $F.probeError = $true } },
    @{ n = 'an http server address';           set = { $json = Get-Content (Join-Path $Data 'collector.json') -Raw; Set-Content (Join-Path $Data 'collector.json') ($json -replace 'https://', 'http://') } }
)
foreach ($c in $cases) { New-World; . $c.set; $rc = Run 'Prepare'; Check "Prepare refused: $($c.n)" ($rc -eq 2 -and (Untouched) -and $F.svc -eq 'Running' -and $F.calls -notcontains 'stop') }
New-World; $F.stopWorks = $false; Check 'Prepare refused: the service does not stop' ((Run 'Prepare') -eq 2 -and (Untouched) -and $F.svc -eq 'Running')
New-World; Check 'Commit, Verify, Purge and Abort refuse when nothing was prepared' ((Run 'Commit') -eq 2 -and (Run 'Verify') -eq 2 -and (Run 'Purge') -eq 2 -and (Run 'Abort') -eq 2 -and (Untouched))
Check 'Status is read only' ((Run 'Status') -eq 0 -and (Untouched) -and $F.calls.Count -eq 0)
New-World; New-Item -ItemType Directory (New-Store) | Out-Null
Check 'a failure during Prepare cleans up and restarts the service' ((Run 'Prepare') -eq 1 -and $F.svc -eq 'Running' -and (Stage) -eq 'none' -and [LiderKeyTool]::KeyHash((Live)) -eq $oldHash -and @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*').Count -eq 0)

Write-Host '== the normal rotation'
New-World; $liveBytes = (Get-FileHash (Live)).Hash; $q = (Get-FileHash (Join-Path $Data 'queue.db')).Hash; $cfg = Get-Content (Join-Path $Data 'collector.json') -Raw
$rc = Run 'Prepare'; $s = Get-State; $req = Get-Content (Join-Path $ReportDir 'rotation-request.json') -Raw | ConvertFrom-Json
Check 'Prepare: exit 0, stage prepared, service stopped' ($rc -eq 0 -and $s.stage -eq 'prepared' -and $F.svc -eq 'Stopped')
Check 'the live store is untouched and a copy of it was kept' ((Get-FileHash (Live)).Hash -eq $liveBytes -and @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*').Count -eq 1)
Check 'the new store holds another 64-hex key and every other entry' ((Read-Store (New-Store)).api_key -match '^[0-9a-f]{64}$' -and (Read-Store (New-Store)).api_key -ne $oldKey -and (Read-Store (New-Store)).vmware_password -eq 'vm-pass-123')
Check 'the request carries exactly the two hashes, id and computer name' ($req.collector_id -eq 14 -and $req.hostname -eq 'ITMANAGAMENT' -and $req.expected_current_hash -eq $oldHash -and $req.new_hash -eq [LiderKeyTool]::KeyHash((New-Store)) -and @($req.PSObject.Properties).Count -eq 5)
Check 'the operator is told about the VMware password in the same store' ($console.ToString() -match 'VMware password')
Check 'a second Prepare is refused' ((Run 'Prepare') -eq 2)
Check 'Commit before the server step: refused, nothing changed, still stopped' ((Run 'Commit') -eq 2 -and (Get-FileHash (Live)).Hash -eq $liveBytes -and $F.svc -eq 'Stopped')
$F.probeError = $true; Check 'Commit without a connection: refused' ((Run 'Commit') -eq 2 -and (Get-FileHash (Live)).Hash -eq $liveBytes); $F.probeError = $false
$F.acceptAll = $true; Check 'Commit while the server accepts BOTH keys: failed, nothing changed' ((Run 'Commit') -eq 1 -and (Get-FileHash (Live)).Hash -eq $liveBytes); $F.acceptAll = $false
Server-Apply
$rc = Run 'Commit'
Check 'Commit: exit 0, the live store holds the new key' ($rc -eq 0 -and [LiderKeyTool]::KeyHash((Live)) -eq $req.new_hash -and -not (Test-Path (New-Store)) -and (Stage) -eq 'committed')
Check 'the service runs again; queue and configuration unchanged' ($F.svc -eq 'Running' -and (Get-FileHash (Join-Path $Data 'queue.db')).Hash -eq $q -and (Get-Content (Join-Path $Data 'collector.json') -Raw) -eq $cfg)
Check 'the old key is on both retired lists' ((Get-LcRetiredHashes @((Join-Path $Data 'retired-api-keys.txt'))) -contains $oldHash -and (Get-LcRetiredHashes @((Join-Path $BackupRoot 'retired-api-keys.txt'))) -contains $oldHash)
$F.acceptAll = $true; Check 'Verify fails while the old key is still accepted' ((Run 'Verify') -eq 1 -and (Stage) -eq 'committed'); $F.acceptAll = $false
$F.inventory = $false; Check 'Verify fails without an accepted inventory' ((Run 'Verify') -eq 1); $F.inventory = $true
$log = Join-Path $Data 'logs\collector-1.log'; Set-Content $log ((Get-Date).AddSeconds(1).ToString('yyyy-MM-dd HH:mm:ss.fff zzz') + ' [WRN] POST checkin -> HTTP 401')
Check 'Verify fails on a 401 in the log after the swap' ((Run 'Verify') -eq 1); Remove-Item $log
$rc = Run 'Verify'; $txt = Get-Content -LiteralPath $script:Report -Raw
Check 'Verify: exit 0, stage verified' ($rc -eq 0 -and (Stage) -eq 'verified')
Check 'the report proves new accepted AND old rejected' ($txt -match '\[PASS\] the server accepts the NEW key : accepted' -and $txt -match '\[PASS\] the server rejects the OLD key : rejected' -and $txt -match 'RESULT: VERIFIED')
Check 'a new rotation is refused until old copies are purged' ((Run 'Prepare') -eq 2)

Write-Host '== copies of the old key'
$up = Join-Path $root 'LiderCollectorUpgrade\pre-1.8.1'; $idb = Join-Path $Data 'updates\run\identity-backup'; $outside = Join-Path $root 'outside'
New-Item -ItemType Directory -Force $up, $idb, $outside | Out-Null
$bk1 = Join-Path $BackupRoot '20261101\LiderCollector\secure.dat'; $bk2 = Join-Path $up 'secure.dat'; $bk3 = Join-Path $idb 'secure.dat'
Copy-Item $bk1 $bk2; Copy-Item $bk1 $bk3; Copy-Item $bk1 (Join-Path $outside 'secure.dat'); Set-Content (Join-Path $up 'secure.dat.broken') 'not a store'
cmd.exe /c "mklink /J `"$(Join-Path $BackupRoot 'link')`" `"$outside`"" | Out-Null
Check 'the restore guard refuses a backup with the retired key' ((Test-RestorableStore $bk1) -match 'RETIRED')
Check 'the restore guard allows a store with the current key' ($null -eq (Test-RestorableStore (Live)))
Check 'the restore guard fails closed on an unreadable backup' ((Test-RestorableStore (Join-Path $up 'secure.dat.broken')) -match 'could not be checked')
$keep = $PilotDir; $script:PilotDir = $root; Check 'the restore guard fails closed without CollectorKeyStore.ps1' ((Test-RestorableStore $bk1) -match 'missing'); $script:PilotDir = $keep
cmd.exe /c "rmdir `"$(Join-Path $BackupRoot 'link')`"" | Out-Null
Protect-LcFolder (Join-Path $root 'LiderCollectorUpgrade') | Out-Null; Protect-LcFolder $Data | Out-Null; Protect-LcFolder $BackupRoot | Out-Null
cmd.exe /c "mklink /J `"$(Join-Path $Data 'logs\link')`" `"$outside`"" | Out-Null
# a link in the folders makes the folders "not locked": Purge refuses; without it the copies are found
Check 'Purge refuses while a folder is not clean' ((Run 'Purge') -eq 2); cmd.exe /c "rmdir `"$(Join-Path $Data 'logs\link')`"" | Out-Null
$rc = Run 'Purge'
Check 'Purge without confirmation only lists' ($rc -eq 0 -and (Test-Path $bk1) -and (Test-Path $bk2) -and (Test-Path $bk3) -and (Stage) -eq 'verified')
$script:rotConfirm = $true; $rc = Run 'Purge'
Check 'Purge with confirmation deletes every copy of the old key (4 places)' ($rc -eq 0 -and -not (Test-Path $bk1) -and -not (Test-Path $bk2) -and -not (Test-Path $bk3) -and @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*').Count -eq 0)
Check 'the live store, an unreadable file and a store outside the Collector folders are left' ([LiderKeyTool]::KeyHash((Live)) -eq $req.new_hash -and (Test-Path (Join-Path $up 'secure.dat.broken')) -and (Test-Path (Join-Path $outside 'secure.dat')))
Check 'stage purged; Verify still passes and says the old key is gone' ((Stage) -eq 'purged' -and (Run 'Verify') -eq 0 -and (Get-Content -LiteralPath $script:Report -Raw) -match 'no copy of the old key is left')
Check 'Abort after Purge is refused' ((Run 'Abort') -eq 2 -and [LiderKeyTool]::KeyHash((Live)) -eq $req.new_hash)

Write-Host '== abort and recovery'
New-World; Run 'Prepare' | Out-Null
Check 'Abort before the server step: old key stays, new one removed, service runs' ((Run 'Abort') -eq 0 -and [LiderKeyTool]::KeyHash((Live)) -eq $oldHash -and -not (Test-Path (New-Store)) -and @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*').Count -eq 0 -and $F.svc -eq 'Running' -and (Stage) -eq 'aborted')
Check 'after an abort a new rotation can be prepared' ((Run 'Prepare') -eq 0)
Server-Apply
Check 'Abort after the server step is refused and says to go forward' ((Run 'Abort') -eq 2 -and (Stage) -eq 'prepared' -and (Test-Path (New-Store)) -and $console.ToString() -match 'Go forward')
New-World; Run 'Prepare' | Out-Null; $F.probeError = $true
Check 'Abort without a connection: service started with the unchanged key, still prepared' ((Run 'Abort') -eq 1 -and $F.svc -eq 'Running' -and (Stage) -eq 'prepared' -and [LiderKeyTool]::KeyHash((Live)) -eq $oldHash)

New-World; Run 'Prepare' | Out-Null; Server-Apply; Run 'Commit' | Out-Null
Check 'Abort after Commit is refused while the server holds the new key' ((Run 'Abort') -eq 2 -and (Stage) -eq 'committed')
$F.serverHash = $oldHash      # the server step "rollback"
Check 'after a server rollback Abort puts the old key back and un-retires it' ((Run 'Abort') -eq 0 -and [LiderKeyTool]::KeyHash((Live)) -eq $oldHash -and (Get-LcRetiredHashes (Get-RetiredFiles)) -notcontains $oldHash -and $F.svc -eq 'Running')

New-World; Run 'Prepare' | Out-Null; Server-Apply; $F.startWorks = $false
Check 'the service does not start after the swap: failed, the NEW key is kept' ((Run 'Commit') -eq 1 -and [LiderKeyTool]::KeyHash((Live)) -eq $F.serverHash -and (Stage) -eq 'committed')
$F.startWorks = $true; Check 'running Commit again finishes it' ((Run 'Commit') -eq 0 -and $F.svc -eq 'Running')
New-World; Run 'Prepare' | Out-Null; Server-Apply; $F.inventory = $false
Check 'no inventory after the swap: failed, the NEW key is kept and the service runs' ((Run 'Commit') -eq 1 -and [LiderKeyTool]::KeyHash((Live)) -eq $F.serverHash -and $F.svc -eq 'Running')

New-World; Run 'Prepare' | Out-Null; Server-Apply; [IO.File]::Replace((New-Store), (Live), [NullString]::Value)      # interrupted right after the swap
Check 'an interrupted Commit is finished by running it again' ((Run 'Commit') -eq 0 -and (Stage) -eq 'committed' -and (Get-LcRetiredHashes (Get-RetiredFiles)) -contains $oldHash)

New-World; Run 'Prepare' | Out-Null; Server-Apply; $lost = $F.serverHash; Learn (New-Store) | Out-Null; Remove-Item (New-Store)
Check 'lost secure.dat.new after the server step: Commit refuses' ((Run 'Commit') -eq 2)
$script:rotRecover = $true; $rc = Run 'Prepare'; $req2 = Get-Content (Join-Path $ReportDir 'rotation-request.json') -Raw | ConvertFrom-Json
Check '-RecoverLostKey: a third key, the request expects the LOST hash on the server' ($rc -eq 0 -and $req2.expected_current_hash -eq $lost -and $req2.new_hash -ne $lost -and $req2.new_hash -ne $oldHash)
Server-Apply; $script:rotRecover = $false
Check 'recovery completes; both dead keys are retired' ((Run 'Commit') -eq 0 -and (Run 'Verify') -eq 0 -and (Get-LcRetiredHashes (Get-RetiredFiles)) -contains $oldHash -and (Get-LcRetiredHashes (Get-RetiredFiles)) -contains $lost)
New-World; $script:rotRecover = $true; Check '-RecoverLostKey is refused while the current key still works' ((Run 'Prepare') -eq 2 -and (Untouched))

Write-Host '== owners (the elevated path, with an owner a normal user may set)'
New-World; $script:LcOwner = $me
$script:owned = @(); $realOwner = ${function:Set-LcOwner}
function Set-LcOwner([string]$p, [bool]$IsDir) { $script:owned += (Split-Path $p -Leaf); & $realOwner $p $IsDir }
$ok = (Run 'Prepare') -eq 0; Server-Apply; $ok = $ok -and (Run 'Commit') -eq 0 -and (Run 'Verify') -eq 0
Check 'a whole rotation with owner setting works' $ok
Check 'every file the tool creates in the folders gets the owner set' (@('rotation-state.json', 'secure.dat.new', 'secure.dat', 'retired-api-keys.txt' | Where-Object { $owned -notcontains $_ }).Count -eq 0 -and @($owned | Where-Object { $_ -like 'secure.dat.before-rotate-*' }).Count -gt 0)
${function:Set-LcOwner} = $realOwner; $script:LcOwner = ''

Write-Host '== no key anywhere'
$text = $console.ToString() + "`n" + (($Error | ForEach-Object { $_ | Out-String }) -join "`n")
$leaks = @($known | Where-Object { $text.Contains($_) })
Check "$($known.Count) keys seen by the test: none in the console output, any report, the request file or an error record" ($known.Count -ge 10 -and $leaks.Count -eq 0)
$inFiles = @(Get-ChildItem $root -Recurse -File -Force | Where-Object { $c = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($_.FullName)); @($known | Where-Object { $c.Contains($_) }).Count })
Check 'no file below the test folders holds a key in clear text' ($inFiles.Count -eq 0)
$mine = 'known', 'oldKey', 'k', '_', 'PSItem', 'text', 'leaks', 'c', 'inFiles', 'vars'
$vars = @(Get-Variable -Scope Script | Where-Object { $mine -notcontains $_.Name } | Where-Object { $v = "$($_.Value)"; @($known | Where-Object { $v.Contains($_) }).Count })
Check 'no PowerShell variable of the scripts holds a key' ($vars.Count -eq 0)

try { Protect-LcFolder $root | Out-Null; Remove-Item $root -Recurse -Force } catch { }
Write-Host ''; Write-Host ("{0} passed, {1} failed" -f $pass, $fail); exit $(if ($fail) { 1 } else { 0 })
