#Requires -Version 5.1
<#
.SYNOPSIS
    One-time security repair of ONE installed Collector, without reinstalling it: locks the data folders to SYSTEM and Administrators and switches allow_http off on an https setup.

.DESCRIPTION
    Run elevated on that computer, from the folder holding this script, Protect-CollectorData.ps1, Pilot-Upgrade.ps1 and Set-CollectorHttps.ps1.
    WITHOUT -Apply it only reports (nothing is changed). With -Apply:
      1. records the identity (collector_id, server address, secure.dat hash) and the permissions as they are (report + icacls save file)
      2. stops the service (verified), keeps a copy of collector.json
      3. sets allow_http=false (only when server_url is https), locks C:\ProgramData\LiderCollector and the upgrade backup folders
      4. starts the service and waits for an accepted inventory in its log
      5. checks that the identity is unchanged and that no other account has access
    If the service does not start or no inventory is accepted, collector.json and the previous permissions are restored and the service is started again; the service is never left stopped.
    It never touches the MSI, the queue content, secure.dat or the server address. Exit codes: 0 ok, 1 failed (restored), 2 refused before changing anything.
#>
[CmdletBinding()]
param(
    [switch]$Apply,
    [int]$WaitMinutes = 8,
    [string]$ReportDir = '',
    [switch]$LibraryOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repairLibraryOnly = $LibraryOnly; $repairApply = $Apply; $repairWait = $WaitMinutes
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $ReportDir) { $ReportDir = $here }
. (Join-Path $here 'Set-CollectorHttps.ps1') -LibraryOnly      # also brings in the Pilot-Upgrade.ps1 helpers (service, identity, log reading)
. (Join-Path $here 'Protect-CollectorData.ps1') -LibraryOnly

function Say($m) { Write-Host "[repair] $m"; if ($script:Report) { Add-Content -Path $script:Report -Value $m -Encoding utf8 } }
function Get-AllowHttp { $cj = Join-Path $Data 'collector.json'; if (-not (Test-Path $cj)) { return $null }; $j = Get-Content $cj -Raw | ConvertFrom-Json; if ($j.PSObject.Properties['allow_http']) { return [bool]$j.allow_http } else { return $false } }
function Show-Findings([string]$Label) {
    $n = 0
    foreach ($p in $script:Folders) {
        if (-not (Test-Path -LiteralPath $p)) { continue }
        $f = @(Get-LcFindings $p); $n += $f.Count
        Say "$Label $p : $($f.Count) finding(s)"
        $f | Group-Object Issue | Sort-Object Count -Descending | Select-Object -First 12 | ForEach-Object { Say ("   {0} x  {1}" -f $_.Count, $_.Name) }
    }
    return $n
}
function Show-DiskCounters {
    # read only: does this drive give reliability counters at all? (the server shows nothing when it does not)
    try {
        foreach ($d in (Get-CimInstance -Namespace root\Microsoft\Windows\Storage -ClassName MSFT_PhysicalDisk)) {
            $rc = Get-CimAssociatedInstance -InputObject $d -ResultClassName MSFT_StorageReliabilityCounter -ErrorAction SilentlyContinue
            Say ("disk {0} {1}: temperature={2} wear={3} powerOnHours={4} readErrors={5} writeErrors={6}" -f $d.DeviceId, $d.FriendlyName, $rc.Temperature, $rc.Wear, $rc.PowerOnHours, $rc.ReadErrorsTotal, $rc.WriteErrorsTotal)
        }
    } catch { Say "disk reliability counters not readable: $($_.Exception.Message)" }
}

# the permissions as they are now (links are neither listed through nor changed), so a failed repair can put them back
function Get-AclSnapshot([string]$Root) {
    $items = @([pscustomobject]@{ Path = $Root; IsDir = $true; IsLink = $false }) + @(Get-LcEntries $Root)
    foreach ($i in $items) {
        if ($i.IsLink) { continue }
        try { [pscustomobject]@{ Path = $i.Path; IsDir = $i.IsDir; Sddl = (Get-LcAcl $i.Path $i.IsDir).GetSecurityDescriptorSddlForm('Access') } }
        catch { if (Test-Path -LiteralPath $i.Path) { throw } }      # a journal file of the running service may disappear meanwhile
    }
}
function Restore-AclSnapshot($Snapshot) {
    $failed = 0
    foreach ($i in $Snapshot) {                       # same order as taken: parents before their content
        if (-not (Test-Path -LiteralPath $i.Path)) { continue }
        try {
            if (Test-LcLink $i.Path) { continue }
            $s = if ($i.IsDir) { New-Object Security.AccessControl.DirectorySecurity } else { New-Object Security.AccessControl.FileSecurity }
            $s.SetSecurityDescriptorSddlForm($i.Sddl, [Security.AccessControl.AccessControlSections]::Access)
            if ($i.IsDir) { (New-Object IO.DirectoryInfo($i.Path)).SetAccessControl($s) } else { (New-Object IO.FileInfo($i.Path)).SetAccessControl($s) }
        } catch { $failed++ }
    }
    return $failed
}

function Invoke-Repair {
    $v = Get-InstalledVersionOrNull
    if (-not $v) { Warn 'no Collector installed from an MSI here'; return 2 }
    $script:Folders = @($Data, $BackupRoot, (Join-Path (Split-Path $BackupRoot -Parent) 'LiderCollectorUpgrade'))      # the last one: backups of the GPO upgrade script
    $cfg = Join-Path $Data 'collector.json'
    if (-not (Test-Path $cfg)) { Warn "no collector.json in $Data; nothing was changed."; return 2 }
    $script:Report = Join-Path $ReportDir ("repair-report-{0}.txt" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
    $idBefore = Get-Identity
    Say ("Collector {0}, service {1}, collector_id {2}, server_url {3}, allow_http {4}" -f $v, (Get-SvcStatus), $idBefore.collector_id, $idBefore.server_url, (Get-AllowHttp))
    $before = Show-Findings 'before:'
    Show-DiskCounters
    if (-not $repairApply) { Say "AUDIT ONLY: nothing was changed. Run again with -Apply to repair. Report: $script:Report"; return 0 }

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $aclSave = Join-Path $ReportDir "acl-before-$stamp.txt"
    $wasRunning = ((Get-SvcStatus) -eq 'Running'); $good = $false; $changedCfg = $false; $bk = Join-Path $Data "collector.json.before-repair-$stamp"
    try { $snapshot = @(Get-AclSnapshot $Data); $snapshot | ForEach-Object { "{0}`t{1}" -f $_.Path, $_.Sddl } | Set-Content -Path $aclSave -Encoding utf8 }
    catch { Warn "the current permissions could not be recorded ($($_.Exception.Message)); nothing was changed."; return 2 }
    Say "previous permissions saved to $aclSave ($($snapshot.Count) items)"
    try {
        if ($wasRunning -and -not (Stop-CollectorService $StopTimeoutSec)) { Warn 'the service did not stop; nothing was changed.'; return 2 }
        Copy-FileShared $cfg $bk
        if ((Get-Sha256Shared $bk) -ne (Get-Sha256Shared $cfg)) { Warn 'backup of collector.json differs from the original; nothing was changed.'; return 2 }
        if ("$($idBefore.server_url)".StartsWith('https://') -and (Get-AllowHttp)) { Set-CollectorConfigKeys $cfg @{ allow_http = $false }; $changedCfg = $true; Say 'allow_http set to false' }
        foreach ($p in $script:Folders) {
            $r = Protect-LcFolder $p
            if (Test-Path -LiteralPath $p) { Say ("locked {0}: was open={1} items reset={2} links removed={3} updates removed={4} set aside={5} errors={6}" -f $p, $r.WasExposed, $r.ItemsReset, $r.LinksRemoved, $r.UpdatesRemoved, ($r.Quarantined -join ','), @($r.Errors).Count) }
            $r.Errors | Select-Object -First 8 | ForEach-Object { Say "   error: $_" }
        }
        $t0 = Get-Date
        if (-not (Start-CollectorService $StartTimeoutSec)) { Warn 'the service did not start' }
        else {
            Say "service started; waiting up to $repairWait min for an accepted inventory"
            $deadline = $t0.AddMinutes($repairWait)
            do { Start-Sleep -Seconds 10; $ev = Get-AcceptedInventorySince (Join-Path $Data 'logs') $t0 } while (-not $ev.InventorySent -and (Get-Date) -lt $deadline)
            $diff = @(Compare-Identity $idBefore (Get-Identity))
            if ($diff.Count) { Warn ('identity differs: ' + ($diff -join '; ')) }
            elseif ($ev.InventorySent) { $good = $true }
            else { Warn "no accepted inventory within $repairWait min" }
        }
        if ($good) {
            $after = Show-Findings 'after:'
            Say ("identity unchanged (collector_id {0}); allow_http {1}; findings {2} -> {3}" -f (Get-Identity).collector_id, (Get-AllowHttp), $before, $after)
            if ($after) { Say 'RESULT: service healthy, but some permission findings remain - send this report'; return 1 }
            Say "RESULT: REPAIRED. Report: $script:Report"; return 0
        }
        Say 'RESULT: FAILED - restoring the previous settings'
        Stop-CollectorService $StopTimeoutSec | Out-Null
        if ($changedCfg) { Copy-FileShared $bk $cfg; $changedCfg = $false }
        $notRestored = Restore-AclSnapshot $snapshot
        Say "previous permissions restored ($notRestored item(s) could not be restored)"
        if (-not (Start-CollectorService $StartTimeoutSec)) { Warn 'the service did not start after the restore - start LiderITONECollector manually' }
        return 1
    }
    finally {
        if ($changedCfg -and -not $good) { try { Copy-FileShared $bk $cfg } catch { } }
        if ($wasRunning -and (Get-SvcStatus) -ne 'Running') { Warn 'safety net: starting the service'; Start-CollectorService $StartTimeoutSec | Out-Null }
    }
}

if ($repairLibraryOnly) { return }
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Write-Warning 'Run this from an elevated (administrator) PowerShell. Nothing was changed.'; exit 2 }
$r = @(Invoke-Repair); exit [int]$r[-1]
