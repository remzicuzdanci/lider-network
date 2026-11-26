#Requires -Version 5.1
# Tests for ..\Rotate-CollectorKey.ps1 and the restore guard of Pilot-Upgrade.ps1: REAL DPAPI key stores and REAL log files on temp folders. The service is simulated: when "started"
# it writes the log records a Collector writes for the key that is in secure.dat at that moment. (That the real Collector writes these records is tested in
# LiderCollector.Tests\KeyRotationScriptTests.cs.)   No elevation needed.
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
$utf8 = New-Object Text.UTF8Encoding($false)
$arrow = [string][char]0x2192
$script:known = New-Object System.Collections.Generic.List[string]     # every clear-text key the test learns; none may appear anywhere
$script:console = New-Object System.Text.StringBuilder

function Write-Store([string]$Path, [string]$Key) {
    $json = if ($Key) { '{"api_key":"' + $Key + '","vmware_password":"vm-pass-123"}' } else { '{"vmware_password":"vm-pass-123"}' }
    [IO.File]::WriteAllBytes($Path, [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($json), $entropy, 'LocalMachine'))
}
function Read-Store([string]$Path) { [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($Path), $entropy, 'LocalMachine')) | ConvertFrom-Json }
function Learn([string]$Path) { $s = Read-Store $Path; if ($s.PSObject.Properties['api_key'] -and -not $script:known.Contains($s.api_key)) { $script:known.Add($s.api_key) } }

# ── the simulated Collector service ─────────────────────────────────────────────
function Add-Log([string[]]$Lines, [datetime]$At = (Get-Date), [string]$File = '') {
    if (-not $File) { $File = 'collector-{0}.log' -f $At.ToString('yyyyMMdd') }
    $text = ($Lines | ForEach-Object { '{0} {1}' -f $At.ToString('yyyy-MM-dd HH:mm:ss.fff zzz'), $_ }) -join "`r`n"
    [IO.File]::AppendAllText((Join-Path $Data "logs\$File"), "$text`r`n", $utf8)
}
function Write-ServiceRecords {
    $key = $null; try { $key = [LiderKeyTool]::KeyHash((Join-Path $Data 'secure.dat')) } catch { }
    $script:F.startedWith += "$key"
    Add-Log '[INF] Lider IT ONE Collector v1.8.0 starting...'
    switch ($script:F.net) {
        'silent' { return }
        'down' { Add-Log '[WRN] POST checkin failed', 'System.Net.Http.HttpRequestException: connection refused', '[WRN] Heartbeat missed. Consecutive misses: 1/3'; return }
        'revoke' {
            Add-Log "[WRN] POST checkin $arrow HTTP 401: {""error"":""API key revoked"",""re_enroll_required"":true}", "[WRN] Server has explicitly revoked this agent's API key. CollectorId=14."
            Write-Store (Join-Path $Data 'secure.dat') ''
            [IO.File]::WriteAllText((Join-Path $Data 'collector.json'), '{"collector_id":0}'); return
        }
    }
    if ($key -eq $script:F.serverHash) { if ($script:F.inventory) { Add-Log '[INF] Inventory sync sent (delta, 2/9 modules, 1 request(s)).' } }
    else { Add-Log "[WRN] POST checkin $arrow HTTP 401: {""error"":""Unauthorized""}", '[WRN] Heartbeat missed. Consecutive misses: 1/3', '[INF] Offline - inventory queued (1 in queue).' }
}
function Get-SvcStatus { $script:F.svc }
function Stop-CollectorService([int]$t) { $script:F.calls += 'stop'; if (-not $script:F.stopWorks) { return $false }; $script:F.svc = 'Stopped'; return $true }
function Start-CollectorService([int]$t) {
    $script:F.calls += 'start'; if (-not $script:F.startWorks) { return $false }
    if ($script:F.svc -ne 'Running') { $script:F.svc = 'Running'; $script:F.sleeps = 0; if (-not $script:F.delay) { Write-ServiceRecords } }
    return $true
}
function Start-Sleep { $script:F.sleeps++; if ($script:F.delay -and $script:F.sleeps -eq $script:F.delay) { Write-ServiceRecords } }
function Get-InstalledVersionOrNull { [version]'1.8.0' }
function Get-HostName { $script:F.host }

function New-World {
    if (Test-Path $root) { Protect-LcFolder $root | Out-Null; Remove-Item $root -Recurse -Force }
    $script:Data = Join-Path $root 'LiderCollector'; $script:BackupRoot = Join-Path $root 'LiderCollector-pilot-backup'; $script:ReportDir = Join-Path $root 'report'
    New-Item -ItemType Directory -Force (Join-Path $Data 'logs'), (Join-Path $BackupRoot '20261101\LiderCollector'), $ReportDir | Out-Null
    $script:oldKey = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N'); $script:known.Add($script:oldKey)
    Write-Store (Join-Path $Data 'secure.dat') $script:oldKey
    Copy-Item (Join-Path $Data 'secure.dat') (Join-Path $BackupRoot '20261101\LiderCollector\secure.dat')
    Copy-Item $realRoot (Join-Path $Data 'lider-root-ca.pem')
    [IO.File]::WriteAllText((Join-Path $Data 'collector.json'), (@{ server_url = 'https://192.168.20.61'; collector_id = 14; custom_ca_cert_path = (Join-Path $Data 'lider-root-ca.pem') } | ConvertTo-Json))
    [IO.File]::WriteAllBytes((Join-Path $Data 'queue.db'), [byte[]](1..99)); [IO.File]::WriteAllBytes((Join-Path $Data 'queue.db-wal'), [byte[]](1..50))
    Protect-LcFolder $Data | Out-Null; Protect-LcFolder $BackupRoot | Out-Null
    $script:oldHash = [LiderKeyTool]::KeyHash((Join-Path $Data 'secure.dat'))
    $script:F = @{ svc = 'Running'; host = 'ITMANAGAMENT'; serverHash = $script:oldHash; net = 'ok'; inventory = $true; stopWorks = $true; startWorks = $true; delay = 0; sleeps = 0; calls = @(); startedWith = @() }
    $script:rotId = 14; $script:rotHost = 'ITMANAGAMENT'; $script:rotRecover = $false; $script:rotServerHash = ''; $script:rotConfirm = $false; $script:rotWait = 0; $script:rotRefusalWait = 0; $script:rotExtra = @()
    # history that must never count: an accepted inventory and a refused key written BEFORE anything the tool does
    Add-Log '[INF] Inventory sync sent (full, 9/9 modules, 1 request(s)).', "[WRN] POST checkin $arrow HTTP 401: {""error"":""Unauthorized""}"
}
function Live { Join-Path $Data 'secure.dat' }
function New-Store { Join-Path $Data 'secure.dat.new' }
function LiveHash { [LiderKeyTool]::KeyHash((Live)) }
function Stage { Get-Stage (Get-State) }
function Run([string]$Phase) {
    $script:F.startedWith = @()
    $out = @(Invoke-Rotation $Phase *>&1)
    $script:last = ($out | Out-String -Width 4096)
    $script:console.AppendLine($script:last) | Out-Null
    foreach ($f in @(Get-ChildItem $ReportDir -File -ErrorAction SilentlyContinue)) { $script:console.AppendLine((Get-Content -LiteralPath $f.FullName -Raw)) | Out-Null }
    foreach ($s in @(Get-ChildItem $Data -Filter 'secure.dat*' -ErrorAction SilentlyContinue)) { try { Learn $s.FullName } catch { } }
    return [int](@($out | Where-Object { $_ -is [int] })[-1])
}
function Request { Get-Content (Join-Path $ReportDir 'rotation-request.json') -Raw | ConvertFrom-Json }
function Server-Apply { $q = Request; if ($q.expected_current_hash -ne $F.serverHash) { throw 'server holds another key' }; $F.serverHash = $q.new_hash }
function Untouched { (LiveHash) -eq $oldHash -and -not (Test-Path (New-Store)) -and @(Get-ChildItem $Data -Filter '*.before-rotate-*').Count -eq 0 -and @(Get-ChildItem $BackupRoot -Filter 'rotation-queue-*').Count -eq 0 -and (Stage) -eq 'none' }
function QueueHash { (Get-FileHash (Join-Path $Data 'queue.db')).Hash + (Get-FileHash (Join-Path $Data 'queue.db-wal')).Hash }
function NoGuard { @(Get-ChildItem $Data -Filter '*.guard').Count -eq 0 }

Write-Host '== parse, and no network code'
foreach ($f in 'Rotate-CollectorKey.ps1', 'CollectorKeyStore.ps1', 'Pilot-Upgrade.ps1') { $e = $null; [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $tools $f), [ref]$null, [ref]$e); Check "$f has no syntax errors" ($e.Count -eq 0) }
Check 'the rotation tool and the key class contain no network call at all' (@(Select-String -Path (Join-Path $tools 'Rotate-CollectorKey.ps1'), (Join-Path $tools 'CollectorKeyStore.ps1') -Pattern 'WebRequest|WebClient|HttpClient|SslStream|TcpClient|Invoke-RestMethod|System\.Net|Test-HttpsPort|Test-NetConnection').Count -eq 0)

Write-Host '== only records written after the mark count'
New-World
$m = Get-LogMark; Check 'nothing new right after the mark' (@(Get-NewLogLines $m).Count -eq 0)
Add-Log 'one'; Add-Log 'two' -File 'collector-29990101.log'
Check 'appended lines and a new (rolled) file are read' ((@(Get-NewLogLines $m) -join ';') -match 'one.*two' -and @(Get-NewLogLines $m).Count -eq 2)
$j = $m | ConvertTo-Json -Depth 6 | ConvertFrom-Json
Check 'a mark survives being saved and loaded' (@(Get-NewLogLines $j).Count -eq 2)
$today = Join-Path $Data ('logs\collector-{0}.log' -f (Get-Date).ToString('yyyyMMdd')); Set-Content $today '' -NoNewline
Add-Log '[INF] Inventory sync sent OLD COPY' -At (Get-Date).AddHours(-2); Add-Log 'fresh' -At (Get-Date).AddSeconds(2)
$n = @(Get-NewLogLines $m)
Check 'a file that became shorter: only records stamped after the mark' (@($n -match 'fresh').Count -eq 1 -and @($n -match 'OLD COPY').Count -eq 0)
Check 'an empty mark list reads without error' (@(Get-NewLogLines ([pscustomobject]@{ time = ''; files = @() })).Count -ge 1)
Check 'quoted records mask long hex strings' ((Format-Evidence @("x HTTP 401: $oldKey") 'HTTP 401') -eq 'x HTTP 401: <hex>')

Write-Host '== refusals change nothing'
$cases = @(
    @{ n = 'another computer';             set = { $F.host = 'OTHERPC' } },
    @{ n = 'another collector id';         set = { $script:rotId = 15 } },
    @{ n = 'a folder still open to Users'; set = { & icacls.exe $BackupRoot /grant '*S-1-5-32-545:(OI)(CI)R' /Q | Out-Null } },
    @{ n = 'an update in progress';        set = { Set-Content (Join-Path $Data 'update-plan.json') '{}' } },
    @{ n = 'an http server address';       set = { $json = Get-Content (Join-Path $Data 'collector.json') -Raw; Set-Content (Join-Path $Data 'collector.json') ($json -replace 'https://', 'http://') } }
)
foreach ($c in $cases) { New-World; . $c.set; $rc = Run 'Prepare'; Check "Prepare refused: $($c.n) (service never touched)" ($rc -eq 2 -and (Untouched) -and $F.calls.Count -eq 0) }
New-World; $F.serverHash = ('0' * 64); Check 'Prepare refused: the server refuses the current key; the service is left running' ((Run 'Prepare') -eq 2 -and (Untouched) -and $F.svc -eq 'Running' -and $last -match 'RecoverLostKey')
New-World; $F.net = 'down'; Check 'Prepare refused: no connection' ((Run 'Prepare') -eq 2 -and (Untouched) -and $F.svc -eq 'Running' -and $last -match 'inconclusive')
New-World; $F.net = 'silent'; Check 'Prepare refused when only OLD records show an accepted inventory' ((Run 'Prepare') -eq 2 -and (Untouched) -and $F.svc -eq 'Running')
New-World; $F.stopWorks = $false; Check 'Prepare refused: the service does not stop' ((Run 'Prepare') -eq 2 -and (Untouched))
New-World; Check 'Commit, Verify, Purge and Abort refuse when nothing was prepared' ((Run 'Commit') -eq 2 -and (Run 'Verify') -eq 2 -and (Run 'Purge') -eq 2 -and (Run 'Abort') -eq 2 -and (Untouched) -and $F.calls.Count -eq 0)
Check 'Status is read only and names the next step' ((Run 'Status') -eq 0 -and (Untouched) -and $F.calls.Count -eq 0 -and $last -match 'next: -Phase Prepare')
New-World; New-Item -ItemType Directory (New-Store) | Out-Null
Check 'a failure during Prepare removes the copies and restarts the service' ((Run 'Prepare') -eq 1 -and $F.svc -eq 'Running' -and (Stage) -eq 'none' -and (LiveHash) -eq $oldHash -and @(Get-ChildItem $Data -Filter '*.before-rotate-*').Count -eq 0 -and @(Get-ChildItem $BackupRoot -Filter 'rotation-queue-*').Count -eq 0)
New-World; $F.delay = 3; $script:rotWait = 1
Check 'the proof is waited for while the service works' ((Run 'Prepare') -eq 0 -and $F.sleeps -ge 3)

Write-Host '== the normal rotation'
New-World; $liveBytes = (Get-FileHash (Live)).Hash; $q = QueueHash; $cfg = Get-Content (Join-Path $Data 'collector.json') -Raw
$rc = Run 'Prepare'; $s = Get-State; $req = Request
Check 'Prepare: exit 0, stage prepared, service stopped, started once for the proof' ($rc -eq 0 -and $s.stage -eq 'prepared' -and $F.svc -eq 'Stopped' -and ($F.startedWith -join ',') -eq $oldHash)
Check 'live store, queue and configuration unchanged' ((Get-FileHash (Live)).Hash -eq $liveBytes -and (QueueHash) -eq $q -and (Get-Content (Join-Path $Data 'collector.json') -Raw) -eq $cfg)
$qb = @(Get-ChildItem $BackupRoot -Directory -Filter 'rotation-queue-*')
Check 'secure.dat, collector.json and the queue were backed up' (@(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*').Count -eq 1 -and @(Get-ChildItem $Data -Filter 'collector.json.before-rotate-*').Count -eq 1 -and $qb.Count -eq 1 -and (Get-FileHash (Join-Path $qb[0].FullName 'queue.db')).Hash + (Get-FileHash (Join-Path $qb[0].FullName 'queue.db-wal')).Hash -eq $q)
Check 'the new store holds another 64-hex key and every other entry' ((Read-Store (New-Store)).api_key -match '^[0-9a-f]{64}$' -and (Read-Store (New-Store)).api_key -ne $oldKey -and (Read-Store (New-Store)).vmware_password -eq 'vm-pass-123')
Check 'the request carries exactly the two hashes, id and computer name' ($req.collector_id -eq 14 -and $req.hostname -eq 'ITMANAGAMENT' -and $req.expected_current_hash -eq $oldHash -and $req.new_hash -eq [LiderKeyTool]::KeyHash((New-Store)) -and @($req.PSObject.Properties).Count -eq 5)
Check 'the operator is told about the VMware password in the same store' ($console.ToString() -match 'VMware password')
Check 'no guard copy is left' (NoGuard)
Check 'a second Prepare is refused' ((Run 'Prepare') -eq 2)
Check 'Commit before the server step: the old key is still accepted -> refused, unchanged, stopped' ((Run 'Commit') -eq 2 -and $last -match 'still ACCEPTS' -and (Get-FileHash (Live)).Hash -eq $liveBytes -and (Stage) -eq 'prepared' -and $F.svc -eq 'Stopped')
$F.net = 'down'; Check 'Commit without a connection: inconclusive, unchanged' ((Run 'Commit') -eq 2 -and $last -match 'inconclusive' -and (Get-FileHash (Live)).Hash -eq $liveBytes -and (Stage) -eq 'prepared')
$F.net = 'silent'; Check 'Commit: an OLD 401 record is no proof' ((Run 'Commit') -eq 2 -and (Get-FileHash (Live)).Hash -eq $liveBytes -and (Stage) -eq 'prepared'); $F.net = 'ok'
Server-Apply
$rc = Run 'Commit'; $s = Get-State
Check 'Commit: exit 0, the live store holds the new key' ($rc -eq 0 -and (LiveHash) -eq $req.new_hash -and -not (Test-Path (New-Store)) -and $s.stage -eq 'committed')
Check 'first started with the OLD key (401 proof), then with the NEW key' (($F.startedWith -join ',') -eq "$oldHash,$($req.new_hash)")
Check 'both proofs are recorded' ($s.old_rejected_line -match 'POST checkin .* HTTP 401' -and $s.accepted_line -match 'Inventory sync sent')
Check 'service running; queue and configuration unchanged; no guard copy' ($F.svc -eq 'Running' -and (QueueHash) -eq $q -and (Get-Content (Join-Path $Data 'collector.json') -Raw) -eq $cfg -and (NoGuard))
Check 'the old key is on both retired lists' ((Get-LcRetiredHashes @((Join-Path $Data 'retired-api-keys.txt'))) -contains $oldHash -and (Get-LcRetiredHashes @((Join-Path $BackupRoot 'retired-api-keys.txt'))) -contains $oldHash)

$today = 'collector-{0}.log' -f (Get-Date).ToString('yyyyMMdd'); $keep = Get-Content (Join-Path $Data "logs\$today") -Raw
function Restore-Log { [IO.File]::WriteAllText((Join-Path $Data "logs\$today"), $keep, $utf8) }
Add-Log "[WRN] POST events $arrow HTTP 401: x"; Check 'Verify fails on a 401 after the new key started' ((Run 'Verify') -eq 1 -and (Stage) -eq 'committed'); Restore-Log
Add-Log '[WRN] Offline queue limit reached (age): 3 oldest item(s) dropped.'; Check 'Verify fails when queued data was dropped' ((Run 'Verify') -eq 1); Restore-Log
Add-Log '[INF] Agent is not enrolled - running enrollment.'; Check 'Verify fails on a re-enrolment' ((Run 'Verify') -eq 1); Restore-Log
$calls = $F.calls.Count; $rc = Run 'Verify'; $txt = Get-Content -LiteralPath $script:Report -Raw
Check 'Verify: exit 0, stage verified, the service is not restarted' ($rc -eq 0 -and (Stage) -eq 'verified' -and $F.calls.Count -eq $calls)
Check 'the report shows the old key refused with 401 AND the new key accepted' ($txt -match '\[PASS\] the Collector got HTTP 401 with the OLD key' -and $txt -match '\[PASS\] an inventory was accepted with the NEW key' -and $txt -match 'RESULT: VERIFIED')
Check 'a new rotation is refused until old copies are purged' ((Run 'Prepare') -eq 2)

Write-Host '== copies of the old key'
$up = Join-Path $root 'LiderCollectorUpgrade\pre-1.8.1'; $idb = Join-Path $Data 'updates\run\identity-backup'; $outside = Join-Path $root 'outside'
New-Item -ItemType Directory -Force $up, $idb, $outside | Out-Null
$bk1 = Join-Path $BackupRoot '20261101\LiderCollector\secure.dat'; $bk2 = Join-Path $up 'secure.dat'; $bk3 = Join-Path $idb 'secure.dat'
Copy-Item $bk1 $bk2; Copy-Item $bk1 $bk3; Copy-Item $bk1 (Join-Path $outside 'secure.dat'); Set-Content (Join-Path $up 'secure.dat.broken') 'not a store'
Check 'the restore guard refuses a backup with the retired key' ((Test-RestorableStore $bk1) -match 'RETIRED')
Check 'the restore guard allows a store with the current key' ($null -eq (Test-RestorableStore (Live)))
Check 'the restore guard fails closed on an unreadable backup' ((Test-RestorableStore (Join-Path $up 'secure.dat.broken')) -match 'could not be checked')
$keepDir = $PilotDir; $script:PilotDir = $root; Check 'the restore guard fails closed without CollectorKeyStore.ps1' ((Test-RestorableStore $bk1) -match 'missing'); $script:PilotDir = $keepDir
foreach ($p in (Join-Path $root 'LiderCollectorUpgrade'), $Data, $BackupRoot) { Protect-LcFolder $p | Out-Null }
cmd.exe /c "mklink /J `"$(Join-Path $Data 'logs\link')`" `"$outside`"" | Out-Null
Check 'Purge refuses while a folder is not clean' ((Run 'Purge') -eq 2); cmd.exe /c "rmdir `"$(Join-Path $Data 'logs\link')`"" | Out-Null
$keep = Get-Content (Join-Path $Data "logs\$today") -Raw; Add-Log "[WRN] POST checkin $arrow HTTP 401: x"; $script:rotConfirm = $true
Check 'Purge refuses when the new key no longer looks accepted' ((Run 'Purge') -eq 2 -and (Test-Path $bk1)); Restore-Log; $script:rotConfirm = $false
$rc = Run 'Purge'
Check 'Purge without confirmation only lists' ($rc -eq 0 -and (Test-Path $bk1) -and (Test-Path $bk2) -and (Test-Path $bk3) -and @(Get-ChildItem $BackupRoot -Filter 'rotation-queue-*').Count -eq 1 -and (Stage) -eq 'verified')
$script:rotConfirm = $true; $rc = Run 'Purge'
Check 'Purge with confirmation deletes every copy of the old key and the queue backup' ($rc -eq 0 -and -not (Test-Path $bk1) -and -not (Test-Path $bk2) -and -not (Test-Path $bk3) -and @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*').Count -eq 0 -and @(Get-ChildItem $BackupRoot -Filter 'rotation-queue-*').Count -eq 0)
Check 'live store, live queue, an unreadable file and a store outside are left' ((LiveHash) -eq $req.new_hash -and (QueueHash) -eq $q -and (Test-Path (Join-Path $up 'secure.dat.broken')) -and (Test-Path (Join-Path $outside 'secure.dat')))
Check 'stage purged; Verify still passes' ((Stage) -eq 'purged' -and (Run 'Verify') -eq 0)
Check 'Abort after Purge is refused' ((Run 'Abort') -eq 2 -and (LiveHash) -eq $req.new_hash)

Write-Host '== interruptions and restarts of the computer'
New-World; Run 'Prepare' | Out-Null; Start-CollectorService 1 | Out-Null
Check 'restart before the server step (service comes up with the old key), then Commit' ($(Server-Apply; (Run 'Commit') -eq 0) -and (Run 'Verify') -eq 0)
New-World; Run 'Prepare' | Out-Null; Server-Apply; Start-CollectorService 1 | Out-Null
Check 'restart after the server step (401, identity kept), then Commit' ((Run 'Commit') -eq 0 -and (Read-Store (Live)).vmware_password -eq 'vm-pass-123' -and (Run 'Verify') -eq 0)
New-World; Run 'Prepare' | Out-Null; Server-Apply
$s = Get-State; $s.stage = 'old-rejected'; $s.old_rejected_at = (Now); $s.old_rejected_line = "x POST checkin $arrow HTTP 401: y"; Save-State $s
Check 'interrupted after the proof: Commit does not start the old key again' ((Run 'Commit') -eq 0 -and ($F.startedWith -join ',') -eq (Request).new_hash)
New-World; Run 'Prepare' | Out-Null; Server-Apply
$s = Get-State; $s.stage = 'old-rejected'; $s.old_rejected_at = (Now); $s.old_rejected_line = "x POST checkin $arrow HTTP 401: y"; Save-State $s; [IO.File]::Replace((New-Store), (Live), [NullString]::Value)
Check 'interrupted right after the swap: Commit finishes and records the retired key' ((Run 'Commit') -eq 0 -and (Stage) -eq 'committed' -and (Get-LcRetiredHashes (Get-RetiredFiles)) -contains $oldHash)
New-World; Run 'Prepare' | Out-Null; Server-Apply; Remove-Item (New-Store) -ErrorAction SilentlyContinue; New-World
Write-Store (New-Store) ('a' * 64); Copy-Item (Live) (Join-Path $Data 'secure.dat.before-rotate-19990101-000000'); $known.Add('a' * 64)
Check 'an interrupted Prepare (stale files, no state) can simply be run again' ((Run 'Prepare') -eq 0 -and (Request).new_hash -eq [LiderKeyTool]::KeyHash((New-Store)))
New-World; Run 'Prepare' | Out-Null; Server-Apply; $F.startWorks = $false
Check 'the service does not start at step 1: nothing swapped' ((Run 'Commit') -eq 2 -and (LiveHash) -eq $oldHash)
$F.startWorks = $true; $F.inventory = $false
Check 'new key not yet proven: it stays, the service keeps running' ((Run 'Commit') -eq 1 -and (LiveHash) -eq $F.serverHash -and (Stage) -eq 'committed' -and $F.svc -eq 'Running')
Check 'Verify fails until the new key is proven' ((Run 'Verify') -eq 1)
$F.inventory = $true; Check 'running Commit again proves it' ((Run 'Commit') -eq 0 -and (Run 'Verify') -eq 0)
New-World; Run 'Prepare' | Out-Null; Server-Apply; Run 'Commit' | Out-Null; $newHash = $F.serverHash; $F.serverHash = $oldHash
Check 'the server refuses the new key: failed, service stopped, key kept' ((Run 'Commit') -eq 1 -and $F.svc -eq 'Stopped' -and (LiveHash) -eq $newHash)
$F.serverHash = $newHash; Check '... and Commit succeeds once the server has it again' ((Run 'Commit') -eq 0 -and (Run 'Verify') -eq 0)
New-World; Run 'Prepare' | Out-Null; Server-Apply; Run 'Commit' | Out-Null
Copy-Item (Live) (New-Store); Copy-Item @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*')[0].FullName (Live) -Force      # an Abort interrupted after putting the old key back
Check 'an interrupted Abort is resolved by Commit' ((Run 'Commit') -eq 0 -and (LiveHash) -eq $F.serverHash -and (Run 'Verify') -eq 0)

Write-Host '== abort'
New-World; $q = QueueHash; Run 'Prepare' | Out-Null
Check 'Abort before the server step: old key accepted, service running, new key removed' ((Run 'Abort') -eq 0 -and (LiveHash) -eq $oldHash -and -not (Test-Path (New-Store)) -and @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*').Count -eq 0 -and $F.svc -eq 'Running' -and (Stage) -eq 'aborted' -and (QueueHash) -eq $q)
Check 'after an abort a new rotation can be prepared' ((Run 'Prepare') -eq 0)
Server-Apply
Check 'Abort after the server step is refused: proof recorded, go forward' ((Run 'Abort') -eq 2 -and (Stage) -eq 'old-rejected' -and (Test-Path (New-Store)) -and $F.svc -eq 'Stopped' -and $last -match 'Go forward')
Check '... and Commit works from there' ((Run 'Commit') -eq 0)
Check 'Abort after Commit while the server holds the new key: refused, new key back, running' ((Run 'Abort') -eq 2 -and (LiveHash) -eq $F.serverHash -and (Stage) -eq 'committed' -and $F.svc -eq 'Running' -and -not (Test-Path (New-Store)))
$F.net = 'down'; Check 'Abort without a connection after Commit: new key back, nothing changed' ((Run 'Abort') -eq 1 -and (LiveHash) -eq $F.serverHash -and (Stage) -eq 'committed' -and $F.svc -eq 'Running'); $F.net = 'ok'
$F.serverHash = $oldHash      # the server step "rollback"
Check 'after a server rollback Abort puts the old key back and un-retires it' ((Run 'Abort') -eq 0 -and (LiveHash) -eq $oldHash -and (Get-LcRetiredHashes (Get-RetiredFiles)) -notcontains $oldHash -and $F.svc -eq 'Running')
New-World; Run 'Prepare' | Out-Null; $F.net = 'down'
Check 'Abort without a connection before Commit: old key, service running, still prepared' ((Run 'Abort') -eq 1 -and $F.svc -eq 'Running' -and (Stage) -eq 'prepared' -and (LiveHash) -eq $oldHash -and (Test-Path (New-Store)))

Write-Host '== a revocation answer never destroys the identity'
foreach ($when in 'Prepare', 'Commit step 1', 'Commit step 3') {
    New-World; $cfg = Get-Content (Join-Path $Data 'collector.json') -Raw
    if ($when -eq 'Prepare') { $F.net = 'revoke'; $rc = Run 'Prepare'; $expect = $oldHash }
    elseif ($when -eq 'Commit step 1') { Run 'Prepare' | Out-Null; $F.net = 'revoke'; $rc = Run 'Commit'; $expect = $oldHash }
    else { Run 'Prepare' | Out-Null; Server-Apply; $s = Get-State; $s.stage = 'old-rejected'; $s.old_rejected_at = (Now); $s.old_rejected_line = 'HTTP 401'; Save-State $s; $F.net = 'revoke'; $rc = Run 'Commit'; $expect = $F.serverHash }
    Check "$when : stopped, key store and configuration put back" ($rc -eq 1 -and $F.svc -eq 'Stopped' -and (LiveHash) -eq $expect -and (Get-Content (Join-Path $Data 'collector.json') -Raw) -eq $cfg -and (NoGuard) -and $last -match 'EMERGENCY')
}

Write-Host '== lost new key'
New-World; Run 'Prepare' | Out-Null; Server-Apply; $lost = $F.serverHash; Learn (New-Store); Remove-Item (New-Store)
Check 'lost secure.dat.new after the server step: Commit refuses' ((Run 'Commit') -eq 2 -and $last -match 'RecoverLostKey')
$script:rotRecover = $true; $rc = Run 'Prepare'; $req2 = Request
Check '-RecoverLostKey: a third key; the request expects the LOST hash on the server' ($rc -eq 0 -and $req2.expected_current_hash -eq $lost -and $req2.new_hash -ne $lost -and $req2.new_hash -ne $oldHash)
Server-Apply; $script:rotRecover = $false
Check 'recovery completes; both dead keys are retired' ((Run 'Commit') -eq 0 -and (Run 'Verify') -eq 0 -and (Get-LcRetiredHashes (Get-RetiredFiles)) -contains $oldHash -and (Get-LcRetiredHashes (Get-RetiredFiles)) -contains $lost)
New-World; $script:rotRecover = $true; Check '-RecoverLostKey is refused while the current key still works' ((Run 'Prepare') -eq 2 -and (Untouched) -and $F.svc -eq 'Running')
New-World; $script:rotRecover = $true; $F.serverHash = ('7' * 64); $script:rotServerHash = ('7' * 64)
Check '-ServerCurrentHash is what the request expects' ((Run 'Prepare') -eq 0 -and (Request).expected_current_hash -eq ('7' * 64))
New-World; $script:rotServerHash = 'abc'; Check 'a malformed -ServerCurrentHash is refused' ((Run 'Prepare') -eq 2 -and (Untouched))

Write-Host '== owners (the elevated path, with an owner a normal user may set)'
New-World; $script:LcOwner = $me
$script:owned = @(); $realOwner = ${function:Set-LcOwner}
function Set-LcOwner([string]$p, [bool]$IsDir) { $script:owned += (Split-Path $p -Leaf); & $realOwner $p $IsDir }
$ok = (Run 'Prepare') -eq 0; Server-Apply; $ok = $ok -and (Run 'Commit') -eq 0 -and (Run 'Verify') -eq 0
Check 'a whole rotation with owner setting works' $ok
Check 'every file the tool creates in the folders gets the owner set' (@('rotation-state.json', 'secure.dat.new', 'secure.dat', 'retired-api-keys.txt', 'secure.dat.guard', 'queue.db' | Where-Object { $owned -notcontains $_ }).Count -eq 0 -and @($owned | Where-Object { $_ -like 'secure.dat.before-rotate-*' }).Count -gt 0)
${function:Set-LcOwner} = $realOwner; $script:LcOwner = ''

Write-Host '== no key anywhere'
$text = $console.ToString() + "`n" + (($Error | ForEach-Object { $_ | Out-String }) -join "`n")
$leaks = @($known | Where-Object { $text.Contains($_) })
Check "$($known.Count) keys seen by the test: none in the console output, any report, the request file or an error record" ($known.Count -ge 15 -and $leaks.Count -eq 0)
$inFiles = @(Get-ChildItem $root -Recurse -File -Force | Where-Object { $c = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($_.FullName)); @($known | Where-Object { $c.Contains($_) }).Count })
Check 'no file below the test folders holds a key in clear text' ($inFiles.Count -eq 0)
$mine = 'known', 'oldKey', 'k', '_', 'PSItem', 'text', 'leaks', 'c', 'inFiles', 'vars'
$vars = @(Get-Variable -Scope Script | Where-Object { $mine -notcontains $_.Name } | Where-Object { $v = "$($_.Value)"; @($known | Where-Object { $v.Contains($_) }).Count })
Check 'no PowerShell variable of the scripts holds a key' ($vars.Count -eq 0)

try { Protect-LcFolder $root | Out-Null; Remove-Item $root -Recurse -Force } catch { }
Write-Host ''; Write-Host ("{0} passed, {1} failed" -f $pass, $fail); exit $(if ($fail) { 1 } else { 0 })
