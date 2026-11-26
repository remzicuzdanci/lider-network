#Requires -Version 5.1
<#
.SYNOPSIS
    Replaces the API key of ONE installed Collector, keeping its collector id, its device record, its history and its queued data. The new key is made on this computer and never
    leaves it; the server only receives its SHA-256.

.DESCRIPTION
    This script opens NO network connection. Whether the server accepts or refuses a key is taken from what the Collector SERVICE logs after the script (re)started it, so the
    only connection involved is the Collector's own (pinned LIDER root, revocation list, server name). Only log records written after that start are read.
    Run elevated on that computer, from the folder holding this script, CollectorKeyStore.ps1, Pilot-Upgrade.ps1, Set-CollectorHttps.ps1 and Protect-CollectorData.ps1.
    Phases (-Phase):
      Status   read only, nothing is restarted: stage, key hash, what to do next.
      Prepare  checks, restarts the service once (proof that the current key is accepted), stops it, backs up secure.dat / collector.json / the queue, writes secure.dat.new with a
               new key and rotation-request.json (hashes only) for the server step. The service stays stopped until Commit or Abort.
      Commit   (after the server step) 1) starts the service with the OLD key and waits for "checkin HTTP 401" (proof the old key is refused), stops it; 2) swaps secure.dat;
               3) starts the service and waits for an accepted inventory with no 401 (proof the new key works).
      Verify   checks both proofs, identity, queue, folders.
      Abort    goes back to the old key - only if the Collector then shows the server accepts it. Otherwise it restores the forward state and says what to do.
      Purge    lists (and with -ConfirmPurge permanently deletes) every copy of a secure.dat holding a retired key, and the queue backups.
    Every phase can be run again after an interruption or a restart of the computer: it looks at what is really in secure.dat before acting.
    -Phase Prepare -RecoverLostKey: for the case the server refuses the key on this computer (for example secure.dat.new was lost after the server step).
    No key is ever printed, logged or reported: key handling is inside CollectorKeyStore.ps1 and long hex strings are masked in quoted log lines.
    Exit codes: 0 ok, 1 failed (read the message), 2 refused / not yet possible.
#>
[CmdletBinding()]
param(
    [ValidateSet('Status', 'Prepare', 'Commit', 'Verify', 'Abort', 'Purge')][string]$Phase = 'Status',
    [int]$ExpectedCollectorId = 14,
    [string]$ExpectedHostName = 'ITMANAGAMENT',
    [switch]$RecoverLostKey,
    [string]$ServerCurrentHash = '',
    [switch]$ConfirmPurge,
    [string[]]$ExtraPurgePath = @(),
    [string]$ReportDir = '',
    [int]$WaitMinutes = 8,
    [int]$RefusalWaitSec = 180,
    [switch]$LibraryOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# the dot-sourced scripts have parameters of the same names: keep ours first
$rotPhase = $Phase; $rotId = $ExpectedCollectorId; $rotHost = $ExpectedHostName; $rotRecover = [bool]$RecoverLostKey; $rotServerHash = $ServerCurrentHash; $rotConfirm = [bool]$ConfirmPurge
$rotExtra = $ExtraPurgePath; $rotWait = $WaitMinutes; $rotRefusalWait = $RefusalWaitSec; $rotLibraryOnly = [bool]$LibraryOnly
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $ReportDir) { $ReportDir = $here }
. (Join-Path $here 'Set-CollectorHttps.ps1') -LibraryOnly      # service helpers, root pin (and Pilot-Upgrade.ps1)
. (Join-Path $here 'Protect-CollectorData.ps1') -LibraryOnly
. (Join-Path $here 'CollectorKeyStore.ps1')
$rotRootPin = $RootSha256
$script:Report = $null

function Say($m) { Write-Host "[rotate] $m"; if ($script:Report) { Add-Content -LiteralPath $script:Report -Value $m -Encoding utf8 } }
function Refuse($m) { Say "REFUSED: $m"; return 2 }
function Get-HostName { $env:COMPUTERNAME }
function P([string]$Name) { Join-Path $Data $Name }
function Get-BackupRoots { @($BackupRoot, (Join-Path (Split-Path $BackupRoot -Parent) 'LiderCollectorUpgrade')) }
function Get-RetiredFiles { @((P 'retired-api-keys.txt'), (Join-Path $BackupRoot 'retired-api-keys.txt')) }
function Now { (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss') }

# files this tool creates in the locked folders belong to Administrators like everything else there (an elevated administrator may otherwise own them personally,
# which the folder checks report as a finding)
function Set-Owned([string[]]$Paths) { foreach ($p in $Paths) { if (Test-Path -LiteralPath $p) { Set-LcOwner $p $false } } }

function Get-Config {
    $j = Get-Content (P 'collector.json') -Raw | ConvertFrom-Json
    $v = { param($n) if ($j.PSObject.Properties[$n]) { "$($j.$n)" } else { '' } }
    [pscustomobject]@{ Id = [int]('0' + (& $v 'collector_id')); Url = (& $v 'server_url'); Root = (& $v 'custom_ca_cert_path') }
}

function Get-State { $f = P 'rotation-state.json'; if (Test-Path -LiteralPath $f) { Get-Content -LiteralPath $f -Raw | ConvertFrom-Json } else { $null } }
function Save-State($s) { $f = P 'rotation-state.json'; ConvertTo-Json -InputObject $s -Depth 6 | Set-Content -LiteralPath "$f.tmp" -Encoding utf8; Move-Item -LiteralPath "$f.tmp" -Destination $f -Force; Set-Owned $f }
function Get-Stage($s) { if ($s) { return "$($s.stage)" } else { return 'none' } }

# every secure.dat-like file below the data and backup folders (links are never followed); the live one and secure.dat.new are not listed
function Get-StoreCopies([string[]]$Extra = @()) {
    $live = P 'secure.dat'; $new = P 'secure.dat.new'
    foreach ($root in (@($Data) + @(Get-BackupRoots) + @($Extra))) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        Get-LcEntries $root | Where-Object { -not $_.IsDir -and -not $_.IsLink -and (Split-Path $_.Path -Leaf) -like 'secure.dat*' -and $_.Path -ne $live -and $_.Path -ne $new } | ForEach-Object { $_.Path }
    }
}
function Get-HashOrNull([string]$Store) { try { return [LiderKeyTool]::KeyHash($Store) } catch { return $null } }
function Find-CopyWithHash([string]$Hash) { foreach ($f in @(Get-StoreCopies)) { if ((Get-HashOrNull $f) -eq $Hash) { return $f } }; return $null }

function New-LockedBackupRoot { if (-not (Test-Path -LiteralPath $BackupRoot)) { New-Item -ItemType Directory -Force -Path $BackupRoot | Out-Null; Protect-LcFolder $BackupRoot | Out-Null } }
function Add-Retired([string[]]$Hashes) {
    New-LockedBackupRoot
    $all = @(@(Get-LcRetiredHashes (Get-RetiredFiles)) + @($Hashes) | Where-Object { $_ } | Sort-Object -Unique)
    foreach ($f in (Get-RetiredFiles)) { Set-Content -LiteralPath $f -Value $all -Encoding ascii; Set-Owned $f }
}
function Remove-Retired([string]$Hash) {
    $all = @(Get-LcRetiredHashes (Get-RetiredFiles) | Where-Object { $_ -ne $Hash })
    foreach ($f in (Get-RetiredFiles)) { if (Test-Path -LiteralPath $f) { if ($all.Count) { Set-Content -LiteralPath $f -Value $all -Encoding ascii } else { Remove-Item -LiteralPath $f -Force } } }
}
# put the store $From in place of the live one in one step
function Set-LiveStore([string]$From) {
    $live = P 'secure.dat'; $tmp = "$live.restore"
    Copy-FileShared $From $tmp
    [IO.File]::Replace($tmp, $live, [NullString]::Value)
    Set-Owned $live
}

# ── the Collector's own log: only what was written AFTER a mark ──────────────────────────────────────────────────────
function Get-LogFiles { @(Get-ChildItem -LiteralPath (P 'logs') -Filter 'collector-*.log' -ErrorAction SilentlyContinue | Sort-Object Name) }
function Open-Shared([string]$Path) { New-Object IO.FileStream($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]'ReadWrite,Delete')) }
function Get-LogMark {
    $files = @()
    foreach ($f in (Get-LogFiles)) { $fs = Open-Shared $f.FullName; try { $files += [pscustomobject]@{ name = $f.Name; length = $fs.Length } } finally { $fs.Dispose() } }
    [pscustomobject]@{ time = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'); files = @($files) }
}
function Get-NewLogLines($Mark) {
    foreach ($f in (Get-LogFiles)) {
        $known = @($Mark.files | Where-Object { $_ -and $_.name -eq $f.Name })
        $fs = Open-Shared $f.FullName
        try {
            $from = [long]0; if ($known.Count) { $from = [long]$known[0].length }
            $replaced = $fs.Length -lt $from            # shorter than before: not the same file any more - then the time of the record decides
            if ($replaced) { $from = 0 }
            [void]$fs.Seek($from, [IO.SeekOrigin]::Begin)
            $reader = New-Object IO.StreamReader($fs, (New-Object Text.UTF8Encoding($false)))
            while ($null -ne ($line = $reader.ReadLine())) {
                if ($replaced -and -not ($line -match '^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)' -and $Matches[1] -ge "$($Mark.time)")) { continue }
                $line
            }
        } finally { $fs.Dispose() }
    }
}

$script:RevokedPattern = 'explicitly revoked|re_enroll_required\W+true'
# $Need 'key': does the server take the key in use? ("checkin HTTP 401" = no; an accepted inventory or queue delivery = yes)   $Need 'inventory': proof that it works (inventory accepted, no 401 at all)
function Get-VerdictPattern([string]$Need, [string]$Verdict) {
    switch ("$Need/$Verdict") {
        'key/rejected' { 'POST checkin \S+ HTTP 401' } 'key/accepted' { 'Inventory sync sent|Flushed \d+ queued' }
        'inventory/rejected' { 'HTTP 401' } 'inventory/accepted' { 'Inventory sync sent' }
        default { $script:RevokedPattern }
    }
}
function Get-Verdict($Lines, [string]$Need) {
    $all = @($Lines)
    foreach ($v in 'revoked', 'rejected', 'accepted') { if (@($all -match (Get-VerdictPattern $Need $v)).Count) { return $v } }
    return 'none'
}
function Format-Evidence($Lines, [string]$Pattern) {
    $m = @(@($Lines) -match $Pattern)
    if (-not $m.Count) { return '' }
    $t = "$($m[-1])" -replace '[0-9a-fA-F]{32,}', '<hex>'
    return $t.Substring(0, [Math]::Min(220, $t.Length))
}

# safety copy of the identity files around every start: if the Collector were told it is revoked it would wipe them
function Save-Guard { foreach ($n in 'secure.dat', 'collector.json') { $g = P "$n.guard"; Copy-FileShared (P $n) $g; Set-Owned $g } }
function Remove-Guard { foreach ($n in 'secure.dat', 'collector.json') { if (Test-Path -LiteralPath (P "$n.guard")) { Remove-Item -LiteralPath (P "$n.guard") -Force } } }
function Restore-Guard {
    Stop-CollectorService $StopTimeoutSec | Out-Null
    foreach ($n in 'secure.dat', 'collector.json') { if (Test-Path -LiteralPath (P "$n.guard")) { Copy-FileShared (P "$n.guard") (P $n) } }
}

# stop, remember where the log ends, start, wait for a conclusive record written after that point
function Invoke-ServiceRun([string]$Need, [int]$TimeoutSec, $State = $null, [string]$MarkProperty = '') {
    if (-not (Stop-CollectorService $StopTimeoutSec)) { return [pscustomobject]@{ Verdict = 'nostop'; Evidence = '' } }
    $mark = Get-LogMark
    if ($MarkProperty) { $State.$MarkProperty = $mark; Save-State $State }
    Save-Guard
    if (-not (Start-CollectorService $StartTimeoutSec)) { Remove-Guard; return [pscustomobject]@{ Verdict = 'nostart'; Evidence = '' } }
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $verdict = 'none'; $lines = @()
    do {
        Start-Sleep -Seconds 1
        $stopped = (Get-SvcStatus) -ne 'Running'
        $lines = @(Get-NewLogLines $mark); $verdict = Get-Verdict $lines $Need
        if ($verdict -ne 'none' -or $stopped) { break }
    } while ((Get-Date) -lt $deadline)
    if ($verdict -eq 'revoked') { Restore-Guard }
    Remove-Guard
    if ($verdict -eq 'none') { return [pscustomobject]@{ Verdict = 'inconclusive'; Evidence = (Format-Evidence $lines 'HTTP \d{3}|POST \S+ failed|Heartbeat missed|\[(ERR|FTL)\]') } }
    return [pscustomobject]@{ Verdict = $verdict; Evidence = (Format-Evidence $lines (Get-VerdictPattern $Need $verdict)) }
}
function Stop-ForRevocation($r) {
    Say "log: $($r.Evidence)"
    Say 'EMERGENCY: the server answered with a REVOCATION. secure.dat and collector.json were put back and the service is STOPPED. Do not start it: check this collector on the server.'
    return 1
}

function Test-Preconditions {
    if (-not (Get-InstalledVersionOrNull)) { return 'no Collector installed from an MSI here' }
    if ((Get-HostName) -ne $rotHost) { return "this computer is $(Get-HostName), not $rotHost" }
    if (-not (Test-Path -LiteralPath (P 'collector.json'))) { return 'collector.json is missing' }
    $c = Get-Config
    if ($c.Id -ne $rotId) { return "collector_id is $($c.Id), expected $rotId" }
    if (-not $c.Url.StartsWith('https://')) { return "the server address is not https ($($c.Url))" }
    if (-not $c.Root) { return 'custom_ca_cert_path is not set' }
    if ($why = Test-RootFile $c.Root $rotRootPin) { return $why }
    foreach ($f in (@($Data) + @(Get-BackupRoots))) { $n = @(Get-LcFindings $f).Count; if ($n) { return "$f is not locked down ($n finding(s)): run Repair-CollectorSecurity.ps1 -Apply first" } }
    foreach ($f in 'update-journal.json', 'update-plan.json') { if (Test-Path -LiteralPath (P $f)) { return "an update of the Collector is in progress ($f)" } }
    if (-not (Test-Path -LiteralPath (P 'secure.dat'))) { return 'secure.dat is missing' }
    return $null
}

function Get-NextStep($s) {
    switch (Get-Stage $s) {
        'prepared' { 'run the server step with rotation-request.json, then -Phase Commit (to cancel: -Phase Abort)' }
        'old-rejected' { 'the old key is refused: -Phase Commit' }
        'committed' { '-Phase Verify (if the new key was not yet proven: -Phase Commit again)' }
        'verified' { '-Phase Purge' }
        default { '-Phase Prepare' }
    }
}
function Invoke-Status {
    $c = Get-Config; $s = Get-State; $live = P 'secure.dat'; $hash = Get-HashOrNull $live
    Say "collector_id $($c.Id), server $($c.Url), service $(Get-SvcStatus), rotation stage $(Get-Stage $s)"
    Say "current key hash: $hash"
    Say "store entries (names only): $(([LiderKeyTool]::EntryNames($live)) -join ', ')"
    if ($s -and (Get-Stage $s) -ne 'aborted') { Say "secure.dat holds the $(if ($hash -eq $s.new_hash) { 'NEW' } elseif ($hash -eq $s.old_hash) { 'OLD' } else { 'UNKNOWN (neither old nor new)' }) key" }
    $mark = Get-LogMark; $latest = @($mark.files) | Select-Object -Last 1; if ($latest) { $latest.length = 0 }      # only the newest log file
    Say "latest log record about the key (history, not a proof): $(Format-Evidence @(Get-NewLogLines $mark) 'Inventory sync sent|HTTP 401')"
    Say "copies of the key store on this computer: $(@(Get-StoreCopies).Count)"
    Say "next: $(Get-NextStep $s)"
    return 0
}

function Invoke-Prepare {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'; $new = P 'secure.dat.new'
    if (-not $rotRecover) {
        if ($stage -in 'prepared', 'old-rejected', 'committed') { return (Refuse "a rotation is already at stage '$stage': $(Get-NextStep $s)") }
        if ($stage -eq 'verified') { return (Refuse "the previous rotation still has old copies: run -Phase Purge first") }
    }
    $cur = Get-HashOrNull $live
    if (-not $cur) { return (Refuse 'secure.dat holds no readable API key') }
    if ($rotServerHash -and $rotServerHash -notmatch '^[0-9a-f]{64}$') { return (Refuse '-ServerCurrentHash must be 64 hex characters') }
    $names = [LiderKeyTool]::EntryNames($live)
    Say "store entries (names only): $($names -join ', ')"
    if ($names -contains 'vmware_password') { Say 'NOTE: the same store holds a VMware password; change that password too.' }
    # what the server must hold right now: normally the current key; after a lost new key, the one that was sent to it
    $expected = $cur
    if ($rotRecover -and $s -and $stage -in 'prepared', 'old-rejected', 'committed' -and $cur -ne $s.new_hash) { $expected = "$($s.new_hash)" }
    if ($rotServerHash) { $expected = $rotServerHash }

    Say 'restarting the service once: the proof is what the Collector logs after this start'
    $r = if ($rotRecover) { Invoke-ServiceRun 'key' $rotRefusalWait } else { Invoke-ServiceRun 'inventory' ($rotWait * 60) }
    if ($r.Verdict -eq 'revoked') { return (Stop-ForRevocation $r) }
    $want = if ($rotRecover) { 'rejected' } else { 'accepted' }
    if ($r.Verdict -ne $want) {
        if ((Get-SvcStatus) -ne 'Running') { Start-CollectorService $StartTimeoutSec | Out-Null }
        if ($r.Evidence) { Say "log: $($r.Evidence)" }
        return (Refuse "the Collector did not show the current key as $want (result: $($r.Verdict))$(if ($rotRecover) { '; -RecoverLostKey is only for a key the server refuses' } elseif ($r.Verdict -eq 'rejected') { '; if the server refuses this key use -RecoverLostKey' })")
    }
    Say "current key $want, shown by the Collector: $($r.Evidence)"

    if (-not (Stop-CollectorService $StopTimeoutSec)) { Start-CollectorService $StartTimeoutSec | Out-Null; return (Refuse 'the service did not stop') }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'; $done = $false
    $bk = P "secure.dat.before-rotate-$stamp"; $cfgBk = P "collector.json.before-rotate-$stamp"; $queueBk = Join-Path $BackupRoot "rotation-queue-$stamp"
    try {
        Copy-FileShared $live $bk
        if ((Get-Sha256Shared $bk) -ne (Get-Sha256Shared $live)) { throw 'the copy of secure.dat differs from the original' }
        Copy-FileShared (P 'collector.json') $cfgBk
        New-LockedBackupRoot; New-Item -ItemType Directory -Force -Path $queueBk | Out-Null
        foreach ($q in $QueueFiles) {
            if (-not (Test-Path -LiteralPath (P $q))) { continue }
            Copy-FileShared (P $q) (Join-Path $queueBk $q)
            if ((Get-Sha256Shared (P $q)) -ne (Get-Sha256Shared (Join-Path $queueBk $q))) { throw "the copy of $q differs from the original" }
            Set-Owned (Join-Path $queueBk $q)
        }
        if ($script:LcOwner) { Set-LcOwner $queueBk $true }
        $newHash = [LiderKeyTool]::CreateRotated($live, $new)
        Set-Owned $bk, $cfgBk, $new
        if ($newHash -eq $cur -or $newHash -eq $expected) { throw 'the new key equals an old one' }
        Save-State ([pscustomobject][ordered]@{ stage = 'prepared'; collector_id = $rotId; old_hash = $cur; expected_current_hash = $expected; new_hash = $newHash
                secure_sha256 = (Get-Sha256Shared $live); secure_backup = $bk; config_backup = $cfgBk; queue_backup = $queueBk; prepared_at = (Now)
                old_rejected_at = ''; old_rejected_line = ''; committed_at = ''; new_mark = $null; accepted_line = ''; verified_at = '' })
        $req = Join-Path $ReportDir 'rotation-request.json'
        [pscustomobject][ordered]@{ collector_id = $rotId; hostname = (Get-HostName); expected_current_hash = $expected; new_hash = $newHash; created_at = (Now) } |
            ConvertTo-Json | Set-Content -LiteralPath $req -Encoding ascii
        $done = $true
        Say 'PREPARED. The service is STOPPED on purpose; secure.dat, the queue and the configuration are unchanged (copies were taken).'
        Say "expected_current_hash: $expected"
        Say "new_hash:              $newHash"
        Say "Next: give $req to the server step, then run -Phase Commit. To cancel before the server step: -Phase Abort."
        return 0
    } catch {
        Say "FAILED during preparation: $($_.Exception.Message)"
        return 1
    } finally {
        if (-not $done) {
            foreach ($f in $new, $bk, $cfgBk, $queueBk) { if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Recurse -Force } }
            Start-CollectorService $StartTimeoutSec | Out-Null
        }
    }
}

function Invoke-Commit {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'; $new = P 'secure.dat.new'
    if ($stage -notin 'prepared', 'old-rejected', 'committed') { return (Refuse "nothing to commit (stage '$stage'): $(Get-NextStep $s)") }
    $hash = Get-HashOrNull $live
    if ($hash -ne $s.new_hash) {
        if ($hash -ne $s.old_hash) { return (Refuse 'secure.dat holds neither the old nor the new key of this rotation: do not continue; see the recovery table') }
        if (-not (Test-Path -LiteralPath $new) -or (Get-HashOrNull $new) -ne $s.new_hash) { return (Refuse 'secure.dat.new is missing or damaged. If the server already applied the new hash: -Phase Prepare -RecoverLostKey; otherwise -Phase Abort') }
        if ($stage -eq 'prepared') {
            if ((Get-Sha256Shared $live) -ne $s.secure_sha256) { return (Refuse 'secure.dat changed since Prepare: -Phase Abort, then Prepare again') }
            Say 'step 1: starting the service with the OLD key; the server must refuse it'
            $r = Invoke-ServiceRun 'key' $rotRefusalWait
            if ($r.Verdict -eq 'revoked') { return (Stop-ForRevocation $r) }
            if (-not (Stop-CollectorService $StopTimeoutSec)) { return (Refuse 'the service did not stop; run Commit again') }
            if ($r.Evidence) { Say "log: $($r.Evidence)" }
            if ($r.Verdict -eq 'accepted') { return (Refuse 'the server still ACCEPTS the old key: run the server step with rotation-request.json, then Commit again (or Abort). The service is stopped.') }
            if ($r.Verdict -ne 'rejected') { return (Refuse "no proof yet that the old key is refused (result: $($r.Verdict)). Nothing was changed, the service is stopped: fix the connection and run Commit again, or Abort.") }
            $s.stage = 'old-rejected'; $s.old_rejected_at = (Now); $s.old_rejected_line = $r.Evidence; Save-State $s
            Say 'PROVEN: the old key is refused with HTTP 401'
        }
        if (-not (Stop-CollectorService $StopTimeoutSec)) { return (Refuse 'the service did not stop; run Commit again') }
        Say 'step 2: putting the new key in place'
        [IO.File]::Replace($new, $live, [NullString]::Value)
        if ((Get-HashOrNull $live) -ne $s.new_hash) { Say 'FAILED: secure.dat does not hold the new key after the swap'; return 1 }
        Set-Owned $live
    }
    if (-not "$($s.old_rejected_at)") { return (Refuse 'there is no recorded proof that the old key was refused: -Phase Abort') }
    Add-Retired @($s.old_hash, $s.expected_current_hash)
    $s.stage = 'committed'; $s.committed_at = (Now); Save-State $s

    Say "step 3: starting the service with the NEW key; waiting up to $rotWait min for an accepted inventory"
    $r = Invoke-ServiceRun 'inventory' ($rotWait * 60) $s 'new_mark'
    if ($r.Verdict -eq 'revoked') { return (Stop-ForRevocation $r) }
    if ($r.Evidence) { Say "log: $($r.Evidence)" }
    switch ($r.Verdict) {
        'accepted' { $s.accepted_line = $r.Evidence; Save-State $s; Say 'COMMITTED: the new key is accepted. Now run -Phase Verify.'; return 0 }
        'rejected' {
            Stop-CollectorService $StopTimeoutSec | Out-Null
            Say 'FAILED: the server REFUSES the new key. The service is stopped (nothing is lost). Check the server step ("verify" / "apply") and run -Phase Commit again; to go back run the server "rollback" and then -Phase Abort.'
            return 1
        }
        default {
            if ((Get-SvcStatus) -ne 'Running') { Start-CollectorService $StartTimeoutSec | Out-Null }
            Say "FAILED: not proven yet (result: $($r.Verdict)). The NEW key stays in place (the server holds it) and the service keeps trying: run -Phase Commit again or -Phase Verify."
            return 1
        }
    }
}

# the proof that the new key works: records written after the last start with it
function Get-NewKeyProof($s) {
    if (-not $s.new_mark) { return [pscustomobject]@{ Accepted = $false; Refused = 0; Lines = @() } }
    $lines = @(Get-NewLogLines $s.new_mark)
    [pscustomobject]@{ Accepted = [bool]@($lines -match 'Inventory sync sent').Count; Refused = @($lines -match 'HTTP 401').Count; Lines = $lines }
}

function Invoke-Verify {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'
    if ($stage -notin 'committed', 'verified', 'purged') { return (Refuse "nothing to verify (stage '$stage'): $(Get-NextStep $s)") }
    $script:vFail = 0
    function Row([bool]$Ok, [string]$Name, [string]$Detail = '') { if (-not $Ok) { $script:vFail++ }; Say ("[{0}] {1}{2}" -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name, $(if ($Detail) { " : $Detail" })) }
    Row ((Get-HashOrNull $live) -eq $s.new_hash) 'secure.dat holds the new key' "hash $($s.new_hash)"
    Row ([bool]"$($s.old_rejected_at)" -and "$($s.old_rejected_line)" -match 'HTTP 401') 'the Collector got HTTP 401 with the OLD key' "$($s.old_rejected_at) $($s.old_rejected_line)"
    $p = Get-NewKeyProof $s
    Row $p.Accepted 'an inventory was accepted with the NEW key (records after its start)' (Format-Evidence $p.Lines 'Inventory sync sent')
    Row ($p.Refused -eq 0) 'no HTTP 401 since the new key started' "$($p.Refused) line(s)"
    $bad = @($p.Lines -match "$($script:RevokedPattern)|not enrolled|No enrollment token|Enrollment attempt")
    Row ($bad.Count -eq 0) 'no revocation or re-enrolment' "$($bad.Count) line(s)"
    $lost = @($p.Lines -match 'Offline queue limit reached|offline queue file was unreadable')
    Row ($lost.Count -eq 0) 'no queued data was dropped' (Format-Evidence $lost '.')
    Row (@(Get-LcRetiredHashes (Get-RetiredFiles)) -contains "$($s.old_hash)") 'the old key is recorded as retired (a backup holding it will not be restored)'
    Row ((Get-Config).Id -eq $rotId) "collector id is still $rotId"
    Row ((Get-SvcStatus) -eq 'Running') 'service running'
    $open = 0; foreach ($f in (@($Data) + @(Get-BackupRoots))) { $open += @(Get-LcFindings $f).Count }
    Row ($open -eq 0) 'data and backup folders still locked' "$open finding(s)"
    $retired = @(Get-LcRetiredHashes (Get-RetiredFiles))
    Say "[INFO] old-key copies still on disk: $(@(Get-StoreCopies | Where-Object { $retired -contains (Get-HashOrNull $_) }).Count) (remove with -Phase Purge)"
    if ($script:vFail) { Say "RESULT: $($script:vFail) check(s) FAILED"; return 1 }
    if ($stage -eq 'committed') { $s.stage = 'verified'; $s.verified_at = (Now); Save-State $s }
    Say 'RESULT: VERIFIED (the old key is refused, the new key works). Also run the server step "verify".'
    return 0
}

function Invoke-Abort {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'; $new = P 'secure.dat.new'
    if ($stage -notin 'prepared', 'old-rejected', 'committed', 'verified') { return (Refuse "nothing to abort (stage '$stage')") }
    $hash = Get-HashOrNull $live
    $oldStore = if ($hash -eq $s.old_hash) { $live } else { Find-CopyWithHash "$($s.old_hash)" }
    if (-not $oldStore) { return (Refuse 'no copy of the old key is left: rotate again instead (-Phase Prepare -RecoverLostKey if the current key is refused)') }
    $newInPlace = ($hash -eq $s.new_hash)
    if (-not (Stop-CollectorService $StopTimeoutSec)) { return (Refuse 'the service did not stop') }
    if ($newInPlace) { Copy-FileShared $live $new; Set-Owned $new }        # the new key is kept: it may be the one the server holds
    if ($oldStore -ne $live) { Set-LiveStore $oldStore }
    if ((Get-HashOrNull $live) -ne $s.old_hash) { Say 'FAILED: secure.dat does not hold the old key'; return 1 }
    Say 'starting the service with the old key to see whether the server accepts it'
    $r = Invoke-ServiceRun 'key' $rotRefusalWait
    if ($r.Verdict -eq 'revoked') { return (Stop-ForRevocation $r) }
    if ($r.Evidence) { Say "log: $($r.Evidence)" }
    if ($r.Verdict -eq 'accepted') {
        Remove-Retired "$($s.old_hash)"
        if (Test-Path -LiteralPath $new) { Remove-Item -LiteralPath $new -Force }
        foreach ($f in @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*' -ErrorAction SilentlyContinue)) { if ((Get-Sha256Shared $f.FullName) -eq (Get-Sha256Shared $live)) { Remove-Item -LiteralPath $f.FullName -Force } }
        $s.stage = 'aborted'; Save-State $s
        Say 'ABORTED: the server accepts the old key and the service runs with it. The key may be exposed: rotate again once the cause is understood.'
        return 0
    }
    if ($r.Verdict -eq 'rejected') {
        Stop-CollectorService $StopTimeoutSec | Out-Null
        if ($newInPlace) {
            Set-LiveStore $new; Remove-Item -LiteralPath $new -Force
            Start-CollectorService $StartTimeoutSec | Out-Null
            return (Refuse 'the server REFUSES the old key: the new key was put back and the service runs. To go back, run the server step "rollback" first, then -Phase Abort.')
        }
        if (-not "$($s.old_rejected_at)") { $s.old_rejected_at = (Now); $s.old_rejected_line = $r.Evidence }
        $s.stage = 'old-rejected'; Save-State $s
        return (Refuse 'the server REFUSES the old key (it holds the new hash). Go forward: -Phase Commit. To go back, run the server step "rollback" first, then -Phase Abort. The service is stopped.')
    }
    if ($newInPlace) {
        Stop-CollectorService $StopTimeoutSec | Out-Null; Set-LiveStore $new; Remove-Item -LiteralPath $new -Force; Start-CollectorService $StartTimeoutSec | Out-Null
        Say "FAILED: the old key could not be checked (result: $($r.Verdict)); the new key was put back, nothing is changed. Run -Phase Abort again later."
        return 1
    }
    if ((Get-SvcStatus) -ne 'Running') { Start-CollectorService $StartTimeoutSec | Out-Null }
    Say "FAILED: the old key could not be checked (result: $($r.Verdict)). The service runs with the old key and the rotation stays '$(Get-Stage $s)': run -Phase Commit or -Phase Abort later."
    return 1
}

function Invoke-Purge {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'
    if ($stage -notin 'verified', 'purged') { return (Refuse "Purge needs a VERIFIED rotation (stage '$stage')") }
    $liveHash = Get-HashOrNull $live
    $p = Get-NewKeyProof $s
    if ($liveHash -ne $s.new_hash -or -not $p.Accepted -or $p.Refused) { return (Refuse 'the new key is not (or no longer) proven to work (secure.dat / log since its start); nothing is deleted. Run -Phase Status and -Phase Verify') }
    $retired = @(Get-LcRetiredHashes (Get-RetiredFiles))
    $dead = @(); $unreadable = @()
    foreach ($f in @(Get-StoreCopies $rotExtra)) {
        $h = Get-HashOrNull $f
        if (-not $h) { $unreadable += $f } elseif ($h -ne $liveHash -and $retired -contains $h) { $dead += $f }
    }
    $queues = @(Get-ChildItem -LiteralPath $BackupRoot -Directory -Filter 'rotation-queue-*' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
    Say "$($dead.Count) file(s) hold a retired key:"; $dead | ForEach-Object { Say "   $_" }
    if ($queues.Count) { Say "$($queues.Count) queue backup(s) taken at Prepare (no key; the live queue is not touched):"; $queues | ForEach-Object { Say "   $_" } }
    if ($unreadable.Count) { Say "$($unreadable.Count) file(s) hold no readable key (left alone):"; $unreadable | ForEach-Object { Say "   $_" } }
    if (-not $rotConfirm) { Say 'DRY RUN: nothing was deleted. Add -ConfirmPurge to delete the listed files permanently (the old key can then not be brought back).'; return 0 }
    foreach ($f in $dead) { try { Remove-Item -LiteralPath $f -Force } catch { Say "could not delete $f : $($_.Exception.Message)" } }
    foreach ($f in $queues) { try { Remove-Item -LiteralPath $f -Recurse -Force } catch { Say "could not delete $f : $($_.Exception.Message)" } }
    $left = @(Get-StoreCopies $rotExtra | Where-Object { $retired -contains (Get-HashOrNull $_) }).Count
    if ($left) { Say "FAILED: $left file(s) with a retired key remain"; return 1 }
    $s.stage = 'purged'; Save-State $s
    Say 'PURGED: no copy of a retired key is left in the Collector folders.'
    return 0
}

function Invoke-Rotation([string]$Name) {
    $script:Report = Join-Path $ReportDir ("rotation-report-{0}-{1}.txt" -f $Name.ToLower(), (Get-Date -Format 'yyyyMMdd-HHmmss'))
    Say "phase $Name on $(Get-HostName), $(Get-Date -Format 's')"
    switch ($Name) {
        'Status' { Invoke-Status } 'Prepare' { Invoke-Prepare } 'Commit' { Invoke-Commit }
        'Verify' { Invoke-Verify } 'Abort' { Invoke-Abort } 'Purge' { Invoke-Purge }
    }
}

if ($rotLibraryOnly) { return }
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Write-Warning 'Run this from an elevated (administrator) PowerShell. Nothing was changed.'; exit 2 }
try { $r = @(Invoke-Rotation $rotPhase); exit [int]$r[-1] } catch { Write-Warning "error: $($_.Exception.Message)"; exit 1 }
