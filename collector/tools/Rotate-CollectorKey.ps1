#Requires -Version 5.1
<#
.SYNOPSIS
    Replaces the API key of ONE installed Collector, keeping its collector id, its device record and all history. The new key is made on this computer and never leaves it; the server only receives its SHA-256.

.DESCRIPTION
    Run elevated on that computer after the security repair, from the folder holding this script, CollectorKeyStore.ps1, Pilot-Upgrade.ps1, Set-CollectorHttps.ps1 and Protect-CollectorData.ps1.
    Phases (-Phase):
      Status   read only: stage, key hash, whether the server accepts the current key.
      Diagnose read only, no key is used and nothing is sent: which certificate the server presents to this process and why it is or is not trusted.
      Prepare  checks (folders locked, collector id, computer name, https, the server accepts the current key), STOPS the service, keeps a copy of secure.dat, writes secure.dat.new
               with a new key and writes rotation-request.json (hashes only) for the server script. The service stays stopped until Commit or Abort.
      Commit   (after the server script applied the request) proves "new key accepted" AND "old key rejected", only then swaps secure.dat, records the old key as retired and starts the service.
      Verify   repeatable proof: new key accepted, old key rejected, identity unchanged, inventory accepted, no 401 in the log.
      Abort    goes back to the old key - only when the server accepts it (not yet applied, or rolled back there). Otherwise it refuses and says how to go forward.
      Purge    lists (and with -ConfirmPurge permanently deletes) every copy of a secure.dat that holds a retired key.
    -Phase Prepare -RecoverLostKey: for the case the server no longer accepts the key on this computer (for example secure.dat.new was lost after the server applied it).
    No key is ever printed or written to a report: all key handling is inside CollectorKeyStore.ps1.
    Exit codes: 0 ok, 1 failed (read the report; the message says what to do), 2 refused, nothing changed.
#>
[CmdletBinding()]
param(
    [ValidateSet('Status', 'Diagnose', 'Prepare', 'Commit', 'Verify', 'Abort', 'Purge')][string]$Phase = 'Status',
    [int]$ExpectedCollectorId = 14,
    [string]$ExpectedHostName = 'ITMANAGAMENT',
    [switch]$RecoverLostKey,
    [switch]$ConfirmPurge,
    [string[]]$ExtraPurgePath = @(),
    [string]$ReportDir = '',
    [int]$WaitMinutes = 8,
    [switch]$LibraryOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# the dot-sourced scripts have parameters of the same names: keep ours first
$rotPhase = $Phase; $rotId = $ExpectedCollectorId; $rotHost = $ExpectedHostName; $rotRecover = [bool]$RecoverLostKey; $rotConfirm = [bool]$ConfirmPurge
$rotExtra = $ExtraPurgePath; $rotWait = $WaitMinutes; $rotLibraryOnly = [bool]$LibraryOnly
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $ReportDir) { $ReportDir = $here }
. (Join-Path $here 'Set-CollectorHttps.ps1') -LibraryOnly      # service helpers, root pin, log reading (and Pilot-Upgrade.ps1)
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

# files this tool creates in the locked folders belong to Administrators like everything else there (an elevated administrator may otherwise own them personally,
# which the folder checks report as a finding)
function Set-Owned([string[]]$Paths) { foreach ($p in $Paths) { if (Test-Path -LiteralPath $p) { Set-LcOwner $p $false } } }

function Get-Config {
    $j = Get-Content (P 'collector.json') -Raw | ConvertFrom-Json
    $v = { param($n) if ($j.PSObject.Properties[$n]) { "$($j.$n)" } else { '' } }
    [pscustomobject]@{ Id = [int]('0' + (& $v 'collector_id')); Url = (& $v 'server_url'); Root = (& $v 'custom_ca_cert_path') }
}

# one read-only authenticated request with the key stored in $Store; the server's rate limit is waited out
function Get-KeyProbe([string]$Store) {
    $c = Get-Config
    for ($i = 0; $i -lt 3; $i++) {
        $r = [LiderKeyTool]::Probe($Store, $c.Url, $c.Root)
        if ($r -ne 'error: HTTP 429') { return $r }
        Start-Sleep -Seconds 25
    }
    return $r
}

function Get-State { $f = P 'rotation-state.json'; if (Test-Path -LiteralPath $f) { Get-Content -LiteralPath $f -Raw | ConvertFrom-Json } else { $null } }
function Save-State($s) { $f = P 'rotation-state.json'; $s | ConvertTo-Json | Set-Content -LiteralPath "$f.tmp" -Encoding utf8; Move-Item -LiteralPath "$f.tmp" -Destination $f -Force; Set-Owned $f }
function Get-Stage($s) { if ($s) { return "$($s.stage)" } else { return 'none' } }

# every secure.dat-like file below the data and backup folders (links are never followed); the live one is not listed
function Get-StoreCopies([string[]]$Extra = @()) {
    $live = P 'secure.dat'; $new = P 'secure.dat.new'
    foreach ($root in (@($Data) + @(Get-BackupRoots) + @($Extra))) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        Get-LcEntries $root | Where-Object { -not $_.IsDir -and -not $_.IsLink -and (Split-Path $_.Path -Leaf) -like 'secure.dat*' -and $_.Path -ne $live -and $_.Path -ne $new } | ForEach-Object { $_.Path }
    }
}
function Get-HashOrNull([string]$Store) { try { return [LiderKeyTool]::KeyHash($Store) } catch { return $null } }
function Find-CopyWithHash([string]$Hash) { foreach ($f in @(Get-StoreCopies)) { if ((Get-HashOrNull $f) -eq $Hash) { return $f } }; return $null }

function Add-Retired([string[]]$Hashes) {
    if (-not (Test-Path -LiteralPath $BackupRoot)) { New-Item -ItemType Directory -Force -Path $BackupRoot | Out-Null; Protect-LcFolder $BackupRoot | Out-Null }
    $all = @(@(Get-LcRetiredHashes (Get-RetiredFiles)) + @($Hashes) | Where-Object { $_ } | Sort-Object -Unique)
    foreach ($f in (Get-RetiredFiles)) { Set-Content -LiteralPath $f -Value $all -Encoding ascii; Set-Owned $f }
}
function Remove-Retired([string]$Hash) {
    $all = @(Get-LcRetiredHashes (Get-RetiredFiles) | Where-Object { $_ -ne $Hash })
    foreach ($f in (Get-RetiredFiles)) { if (Test-Path -LiteralPath $f) { if ($all.Count) { Set-Content -LiteralPath $f -Value $all -Encoding ascii } else { Remove-Item -LiteralPath $f -Force } } }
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

function Invoke-Status {
    $c = Get-Config; $s = Get-State; $live = P 'secure.dat'
    Say "collector_id $($c.Id), server $($c.Url), service $(Get-SvcStatus), rotation stage $(Get-Stage $s)"
    Say "current key hash: $(Get-HashOrNull $live)"
    Say "store entries (names only): $(([LiderKeyTool]::EntryNames($live)) -join ', ')"
    $answer = Get-KeyProbe $live
    Say "server answer to the current key: $answer"
    Say "copies of the key store on this computer: $(@(Get-StoreCopies).Count)"
    if ($answer -like 'error:*') { Say 'the key could not be checked: run -Phase Diagnose and send the report; do not continue with Prepare' }
    return 0
}

# a TLS handshake only: nothing is sent to the server, no key store is opened, nothing is changed
function Invoke-Diagnose {
    $c = Get-Config
    Say "Windows $([Environment]::OSVersion.Version), server $($c.Url), root file $($c.Root)"
    $why = Test-RootFile $c.Root $rotRootPin
    Say $(if ($why) { "root file: $why" } else { 'root file: the pinned LIDER root' })
    foreach ($line in [LiderKeyTool]::Diagnose($c.Url, $c.Root)) { Say $line }
    foreach ($store in 'LocalMachine\Root', 'CurrentUser\Root', 'LocalMachine\Disallowed') {
        $found = @(Get-ChildItem "Cert:\$store" -ErrorAction SilentlyContinue | Where-Object { $_.Subject -match 'LIDER IT ONE|ESET' })
        Say "store $store (LIDER / ESET entries): $(if ($found.Count) { ($found | ForEach-Object { "$($_.Subject) [$($_.Thumbprint)]" }) -join ' | ' } else { 'none' })"
    }
    $eset = @(Get-Service -Name 'ekrn', 'efwd' -ErrorAction SilentlyContinue)
    Say "ESET services: $(if ($eset.Count) { ($eset | ForEach-Object { "$($_.Name)=$($_.Status)" }) -join ', ' } else { 'none' })"
    return 0
}

function Invoke-Prepare {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'; $new = P 'secure.dat.new'
    if (-not $rotRecover) {
        if ($stage -in 'prepared', 'committed') { return (Refuse "a rotation is already at stage '$stage': use -Phase Commit, Verify or Abort") }
        if ($stage -eq 'verified') { return (Refuse "the previous rotation still has old copies: run -Phase Purge first") }
    }
    $cur = Get-HashOrNull $live
    if (-not $cur) { return (Refuse 'secure.dat holds no readable API key') }
    $names = [LiderKeyTool]::EntryNames($live)
    Say "store entries (names only): $($names -join ', ')"
    if ($names -contains 'vmware_password') { Say 'NOTE: the same store holds a VMware password; change that password too.' }
    $probe = Get-KeyProbe $live
    $want = if ($rotRecover) { 'rejected' } else { 'accepted' }
    if ($probe -ne $want) { return (Refuse "the server answer to the current key is '$probe' (needed: $want)$(if ($rotRecover) { '; -RecoverLostKey is only for a key the server no longer accepts' })") }
    # what the server must hold right now: normally the current key; after a lost new key, the one that was sent to it
    $expected = $cur
    if ($rotRecover -and $s -and $stage -in 'prepared', 'committed') { $expected = "$($s.new_hash)" }

    if (-not (Stop-CollectorService $StopTimeoutSec)) { Start-CollectorService $StartTimeoutSec | Out-Null; return (Refuse 'the service did not stop') }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'; $bk = P "secure.dat.before-rotate-$stamp"; $done = $false
    try {
        Copy-FileShared $live $bk
        if ((Get-Sha256Shared $bk) -ne (Get-Sha256Shared $live)) { throw 'the copy of secure.dat differs from the original' }
        $newHash = [LiderKeyTool]::CreateRotated($live, $new)
        Set-Owned $bk, $new
        if ($newHash -eq $cur -or $newHash -eq $expected) { throw 'the new key equals an old one' }
        Save-State ([pscustomobject][ordered]@{ stage = 'prepared'; collector_id = $rotId; old_hash = $cur; expected_current_hash = $expected; new_hash = $newHash
                secure_sha256 = (Get-Sha256Shared $live); prepared_at = (Get-Date -Format 's'); committed_at = ''; verified_at = '' })
        $req = Join-Path $ReportDir 'rotation-request.json'
        [pscustomobject][ordered]@{ collector_id = $rotId; hostname = (Get-HostName); expected_current_hash = $expected; new_hash = $newHash; created_at = (Get-Date -Format 's') } |
            ConvertTo-Json | Set-Content -LiteralPath $req -Encoding ascii
        $done = $true
        Say 'PREPARED. The service is STOPPED on purpose (nothing is sent, nothing queued is lost).'
        Say "expected_current_hash: $expected"
        Say "new_hash:              $newHash"
        Say "Next: give $req to the server step, then run -Phase Commit. To cancel before the server step: -Phase Abort."
        return 0
    } catch {
        Say "FAILED during preparation: $($_.Exception.Message)"
        return 1
    } finally {
        if (-not $done) {
            if (Test-Path -LiteralPath $new) { Remove-Item -LiteralPath $new -Force }
            if (Test-Path -LiteralPath $bk) { Remove-Item -LiteralPath $bk -Force }
            Start-CollectorService $StartTimeoutSec | Out-Null
        }
    }
}

function Wait-Inventory([datetime]$Since) {
    $deadline = $Since.AddMinutes($rotWait)
    do { Start-Sleep -Seconds 10; $ev = Get-AcceptedInventorySince (P 'logs') $Since } while (-not $ev.InventorySent -and (Get-Date) -lt $deadline)
    return [bool]$ev.InventorySent
}

function Invoke-Commit {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'; $new = P 'secure.dat.new'
    if ($stage -notin 'prepared', 'committed') { return (Refuse "nothing to commit (stage '$stage')") }
    if ($stage -eq 'prepared') {
        # a run that was interrupted right after the swap is recognised by the key that is already in place
        if ((Get-HashOrNull $live) -ne $s.new_hash) {
            if (-not (Test-Path -LiteralPath $new) -or (Get-HashOrNull $new) -ne $s.new_hash) { return (Refuse 'secure.dat.new is missing or damaged. If the server already applied the new hash: -Phase Prepare -RecoverLostKey; otherwise -Phase Abort') }
            if ((Get-Sha256Shared $live) -ne $s.secure_sha256) { return (Refuse 'secure.dat changed since Prepare: -Phase Abort, then Prepare again') }
            $pNew = Get-KeyProbe $new
            if ($pNew -eq 'rejected') { return (Refuse 'the server does not accept the new key yet: run the server step with rotation-request.json, then Commit again (or Abort)') }
            if ($pNew -ne 'accepted') { return (Refuse "the new key could not be checked ('$pNew'): fix the connection and run Commit again") }
            $pOld = Get-KeyProbe $live
            if ($pOld -eq 'accepted') { Say 'FAILED: the server accepts BOTH keys. Nothing was changed; check the server before going on.'; return 1 }
            if ($pOld -ne 'rejected') { return (Refuse "the old key could not be checked ('$pOld'): run Commit again") }
            Say 'server check: new key accepted, old key rejected'
        }
    }
    $t0 = Get-Date; $swapped = ($stage -eq 'committed')
    try {
        if ($stage -eq 'prepared') {
            if (-not (Stop-CollectorService $StopTimeoutSec)) { return (Refuse 'the service did not stop') }
            if ((Get-HashOrNull $live) -ne $s.new_hash) { [IO.File]::Replace($new, $live, [NullString]::Value) }
            if ((Get-HashOrNull $live) -ne $s.new_hash) { throw 'secure.dat does not hold the new key after the swap' }
            $swapped = $true
            Set-Owned $live
            Add-Retired @($s.old_hash, $s.expected_current_hash)
            $s.stage = 'committed'; $s.committed_at = (Get-Date -Format 's'); Save-State $s
        }
        $t0 = Get-Date
        if ((Get-SvcStatus) -eq 'Running') { Stop-CollectorService $StopTimeoutSec | Out-Null }
        if (-not (Start-CollectorService $StartTimeoutSec)) { Say 'FAILED: the service did not start. Keep the new key (the server holds it): start the service, then -Phase Verify.'; return 1 }
        Say "service started with the new key; waiting up to $rotWait min for an accepted inventory"
        if (-not (Wait-Inventory $t0)) { Say "FAILED: no accepted inventory within $rotWait min. Keep the new key; check the service log and run -Phase Commit again or -Phase Verify."; return 1 }
        Say 'COMMITTED. Now run -Phase Verify.'
        return 0
    } catch {
        Say "FAILED during commit: $($_.Exception.Message). Run -Phase Commit again; if it keeps failing see the recovery table."
        return 1
    } finally {
        if ($swapped -and (Get-SvcStatus) -ne 'Running') { Start-CollectorService $StartTimeoutSec | Out-Null }
    }
}

function Invoke-Verify {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'
    if ($stage -notin 'committed', 'verified', 'purged') { return (Refuse "nothing to verify (stage '$stage')") }
    $script:vFail = 0
    function Row([bool]$Ok, [string]$Name, [string]$Detail = '') { if (-not $Ok) { $script:vFail++ }; Say ("[{0}] {1}{2}" -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name, $(if ($Detail) { " : $Detail" })) }
    Row ((Get-HashOrNull $live) -eq $s.new_hash) 'secure.dat holds the new key' "hash $($s.new_hash)"
    $p = Get-KeyProbe $live; Row ($p -eq 'accepted') 'the server accepts the NEW key' $p
    $old = Find-CopyWithHash "$($s.old_hash)"
    if ($old) { $p = Get-KeyProbe $old; Row ($p -eq 'rejected') 'the server rejects the OLD key' $p }
    else { Say '[INFO] no copy of the old key is left on this computer; the server step "verify" proves it is on no collector' }
    Row (@(Get-LcRetiredHashes (Get-RetiredFiles)) -contains "$($s.old_hash)") 'the old key is recorded as retired (a backup holding it will not be restored)'
    Row ((Get-Config).Id -eq $rotId) "collector id is still $rotId"
    Row ((Get-SvcStatus) -eq 'Running') 'service running'
    $since = [datetime]$s.committed_at
    $ev = Get-AcceptedInventorySince (P 'logs') $since; Row ([bool]$ev.InventorySent) "inventory accepted since the swap ($($s.committed_at))"
    $bad = 0
    foreach ($f in (Get-ChildItem (P 'logs') -Filter 'collector-*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 2)) {
        $fs = New-Object IO.FileStream($f.FullName, 'Open', 'Read', ([IO.FileShare]'ReadWrite,Delete')); $sr = New-Object IO.StreamReader($fs)
        try { while ($null -ne ($l = $sr.ReadLine())) { if ($l -match '^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)' -and ([datetime]$Matches[1]) -ge $since -and $l -match 'HTTP 401|revoked|No enrollment token') { $bad++ } } }
        finally { $sr.Dispose(); $fs.Dispose() }
    }
    Row ($bad -eq 0) 'no 401 / revocation / re-enrolment message in the log since the swap' "$bad line(s)"
    $open = 0; foreach ($f in (@($Data) + @(Get-BackupRoots))) { $open += @(Get-LcFindings $f).Count }
    Row ($open -eq 0) 'data and backup folders still locked' "$open finding(s)"
    $retired = @(Get-LcRetiredHashes (Get-RetiredFiles))
    Say "[INFO] old-key copies still on disk: $(@(Get-StoreCopies | Where-Object { $retired -contains (Get-HashOrNull $_) }).Count) (remove with -Phase Purge)"
    if ($script:vFail) { Say "RESULT: $($script:vFail) check(s) FAILED"; return 1 }
    if ($stage -eq 'committed') { $s.stage = 'verified'; $s.verified_at = (Get-Date -Format 's'); Save-State $s }
    Say 'RESULT: VERIFIED (new key works, old key is rejected). Also run the server step "verify".'
    return 0
}

function Invoke-Abort {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'; $new = P 'secure.dat.new'
    if ($stage -notin 'prepared', 'committed', 'verified') { return (Refuse "nothing to abort (stage '$stage')") }
    $oldStore = if ((Get-HashOrNull $live) -eq $s.old_hash) { $live } else { Find-CopyWithHash "$($s.old_hash)" }
    if (-not $oldStore) { return (Refuse 'no copy of the old key is left: rotate again instead (-Phase Prepare -RecoverLostKey if the current key is not accepted)') }
    $p = Get-KeyProbe $oldStore
    if ($p -eq 'rejected') { return (Refuse 'the server does NOT accept the old key (it holds the new hash). Go forward: -Phase Commit. To go back, run the server step "rollback" first, then Abort') }
    if ($p -ne 'accepted') {
        if ($stage -eq 'prepared') { Start-CollectorService $StartTimeoutSec | Out-Null; Say "the old key could not be checked ('$p'); the service was started again with the unchanged secure.dat. The rotation stays 'prepared': run Commit or Abort later."; return 1 }
        return (Refuse "the old key could not be checked ('$p')")
    }
    if (-not (Stop-CollectorService $StopTimeoutSec)) { return (Refuse 'the service did not stop') }
    try {
        if ($oldStore -ne $live) { Copy-FileShared $oldStore "$live.restore"; [IO.File]::Replace("$live.restore", $live, [NullString]::Value) }
        if ((Get-HashOrNull $live) -ne $s.old_hash) { throw 'secure.dat does not hold the old key' }
        Set-Owned $live
        Remove-Retired "$($s.old_hash)"
        if (Test-Path -LiteralPath $new) { Remove-Item -LiteralPath $new -Force }
        foreach ($f in @(Get-ChildItem $Data -Filter 'secure.dat.before-rotate-*' -ErrorAction SilentlyContinue)) { if ((Get-Sha256Shared $f.FullName) -eq (Get-Sha256Shared $live)) { Remove-Item -LiteralPath $f.FullName -Force } }
        $s.stage = 'aborted'; Save-State $s
        if (-not (Start-CollectorService $StartTimeoutSec)) { Say 'the old key is back but the service did not start: start LiderITONECollector'; return 1 }
        Say 'ABORTED: the old key is in use again and the service runs. The key may be exposed: rotate again once the cause is understood.'
        return 0
    } finally { if ((Get-SvcStatus) -ne 'Running') { Start-CollectorService $StartTimeoutSec | Out-Null } }
}

function Invoke-Purge {
    if ($why = Test-Preconditions) { return (Refuse $why) }
    $s = Get-State; $stage = Get-Stage $s; $live = P 'secure.dat'
    if ($stage -notin 'verified', 'purged') { return (Refuse "Purge needs a VERIFIED rotation (stage '$stage')") }
    $p = Get-KeyProbe $live
    if ($p -ne 'accepted') { return (Refuse "the server answer to the current key is '$p'; nothing is deleted") }
    $retired = @(Get-LcRetiredHashes (Get-RetiredFiles)); $liveHash = Get-HashOrNull $live
    $dead = @(); $unreadable = @()
    foreach ($f in @(Get-StoreCopies $rotExtra)) {
        $h = Get-HashOrNull $f
        if (-not $h) { $unreadable += $f } elseif ($h -ne $liveHash -and $retired -contains $h) { $dead += $f }
    }
    Say "$($dead.Count) file(s) hold a retired key:"; $dead | ForEach-Object { Say "   $_" }
    if ($unreadable.Count) { Say "$($unreadable.Count) file(s) hold no readable key (left alone):"; $unreadable | ForEach-Object { Say "   $_" } }
    if (-not $rotConfirm) { Say 'DRY RUN: nothing was deleted. Add -ConfirmPurge to delete the listed files permanently (the old key can then not be brought back).'; return 0 }
    foreach ($f in $dead) { try { Remove-Item -LiteralPath $f -Force } catch { Say "could not delete $f : $($_.Exception.Message)" } }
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
        'Status' { Invoke-Status } 'Diagnose' { Invoke-Diagnose } 'Prepare' { Invoke-Prepare } 'Commit' { Invoke-Commit }
        'Verify' { Invoke-Verify } 'Abort' { Invoke-Abort } 'Purge' { Invoke-Purge }
    }
}

if ($rotLibraryOnly) { return }
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Write-Warning 'Run this from an elevated (administrator) PowerShell. Nothing was changed.'; exit 2 }
try { $r = @(Invoke-Rotation $rotPhase); exit [int]$r[-1] } catch { Write-Warning "error: $($_.Exception.Message)"; exit 1 }
