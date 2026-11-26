#Requires -Version 5.1
<#
.SYNOPSIS
    READ-ONLY check of one installed Collector after the security repair: folder permissions, allow_http, HTTPS, identity and recent log evidence.

.DESCRIPTION
    Run elevated, from the folder holding this script, Protect-CollectorData.ps1, Pilot-Upgrade.ps1 and Set-CollectorHttps.ps1. Changes nothing on the computer except writing its report
    (verify-report-<time>.txt next to the script, or -ReportDir). No secret is read or printed: for secure.dat only the SHA-256 of the encrypted file is shown.
    Heartbeat acceptance and the DLP data actually stored can only be confirmed on the server.
    Exit codes: 0 every check passed, 1 at least one check failed, 2 the check could not run.
#>
[CmdletBinding()]
param(
    [int]$ExpectedCollectorId = 14,
    [int]$LogMinutes = 30,
    [int]$ConnectionWaitSec = 90,
    [string]$ReportDir = '',
    [switch]$LibraryOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$checkLibraryOnly = $LibraryOnly; $checkId = $ExpectedCollectorId; $checkMinutes = $LogMinutes; $checkWait = $ConnectionWaitSec
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $ReportDir) { $ReportDir = $here }
. (Join-Path $here 'Set-CollectorHttps.ps1') -LibraryOnly      # also brings in the Pilot-Upgrade.ps1 helpers (service, identity, log reading)
. (Join-Path $here 'Protect-CollectorData.ps1') -LibraryOnly

function New-Result([string]$State, [string]$Name, [string]$Detail = '') { [pscustomobject]@{ State = $State; Name = $Name; Detail = $Detail } }

function Get-SvcConnections {
    $procId = Get-SvcPid
    if (-not $procId) { return @() }
    @(Get-NetTCPConnection -OwningProcess $procId -State Established -ErrorAction SilentlyContinue | Select-Object RemoteAddress, RemotePort)
}

function Get-LogLines([string]$LogDir, [datetime]$Since) {
    foreach ($f in (Get-ChildItem $LogDir -Filter 'collector-*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 2)) {
        $fs = New-Object IO.FileStream($f.FullName, 'Open', 'Read', ([IO.FileShare]'ReadWrite,Delete')); $sr = New-Object IO.StreamReader($fs)
        try { while ($null -ne ($l = $sr.ReadLine())) { if ($l -match '^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)' -and ([datetime]$Matches[1]) -ge $Since) { $l } } }
        finally { $sr.Dispose(); $fs.Dispose() }
    }
}

function Test-Folders {
    $folders = @($Data, $BackupRoot, (Join-Path (Split-Path $BackupRoot -Parent) 'LiderCollectorUpgrade'))
    foreach ($p in $folders) {
        if (-not (Test-Path -LiteralPath $p)) { New-Result 'INFO' "folder $p" 'not present'; continue }
        $f = @(Get-LcFindings $p); $n = 1 + @(Get-LcEntries $p).Count
        if ($f.Count -eq 0) { New-Result 'PASS' "permissions $p" "$n item(s): SYSTEM and Administrators only, inheritance off" }
        else {
            $first = ($f | Select-Object -First 8 | ForEach-Object { "$($_.Path) -> $($_.Issue)" }) -join ' | '
            New-Result 'FAIL' "permissions $p" "$($f.Count) finding(s) in $n item(s): $first"
        }
    }
}

function Test-Config([int]$ExpectedId) {
    $cj = Join-Path $Data 'collector.json'
    if (-not (Test-Path $cj)) { New-Result 'FAIL' 'collector.json' 'missing'; return }
    $j = Get-Content $cj -Raw | ConvertFrom-Json
    $url = "$(if ($j.PSObject.Properties['server_url']) { $j.server_url })"
    $allow = if ($j.PSObject.Properties['allow_http']) { [bool]$j.allow_http } else { $false }
    $id = if ($j.PSObject.Properties['collector_id']) { [int]$j.collector_id } else { 0 }
    New-Result $(if ($url.StartsWith('https://')) { 'PASS' } else { 'FAIL' }) 'server address is https' $url
    New-Result $(if (-not $allow) { 'PASS' } else { 'FAIL' }) 'allow_http is False' "allow_http=$allow"
    New-Result $(if ($id -eq $ExpectedId) { 'PASS' } else { 'FAIL' }) "collector id $ExpectedId" "collector_id=$id"
    $sd = Join-Path $Data 'secure.dat'
    if (Test-Path $sd) { New-Result 'PASS' 'secure.dat present' ("sha256 of the encrypted file: " + (Get-Sha256Shared $sd)) } else { New-Result 'FAIL' 'secure.dat present' 'missing' }
}

function Test-Service([int]$WaitSec) {
    $v = Get-InstalledVersionOrNull; $s = Get-SvcStatus
    New-Result $(if ($s -eq 'Running') { 'PASS' } else { 'FAIL' }) 'service running' "version $v, service $s"
    if ($s -ne 'Running') { return }
    # connections are short lived: wait until one shows up
    $deadline = (Get-Date).AddSeconds($WaitSec); $seen = @()
    do {
        $seen += @(Get-SvcConnections)
        if (@($seen | Where-Object { $_.RemotePort -in 80, 443 }).Count) { break }
        Start-Sleep -Seconds 3
    } while ((Get-Date) -lt $deadline)
    $web = @($seen | Where-Object { $_.RemotePort -in 80, 443 } | ForEach-Object { "$($_.RemoteAddress):$($_.RemotePort)" } | Sort-Object -Unique)
    if (@($seen | Where-Object { $_.RemotePort -eq 80 }).Count) { New-Result 'FAIL' 'service connects over HTTPS only' "a connection to port 80: $($web -join ', ')" }
    elseif ($web.Count) { New-Result 'PASS' 'service connects over HTTPS only' ($web -join ', ') }
    else { New-Result 'FAIL' 'service connects over HTTPS only' "no connection seen in $WaitSec s (run again)" }
}

function Test-Logs([int]$Minutes) {
    $lines = @(Get-LogLines (Join-Path $Data 'logs') (Get-Date).AddMinutes(-$Minutes))
    $inv = @($lines | Where-Object { $_ -match 'Inventory sync sent' })
    New-Result $(if ($inv.Count) { 'PASS' } else { 'FAIL' }) "inventory accepted in the last $Minutes min" $(if ($inv.Count) { "$($inv.Count) time(s), last: $($inv[-1])" } else { 'no accepted inventory in the log' })
    $http = @($lines | Where-Object { $_ -match 'plain HTTP|(Server|ServerUrl|Url)=http://' })
    New-Result $(if ($http.Count) { 'FAIL' } else { 'PASS' }) 'no plain-HTTP use in the log' $(if ($http.Count) { $http[-1] } else { '' })
    $dlp = @($lines | Where-Object { $_ -match 'DLP: \d+ event\(s\) sent' })
    New-Result 'INFO' 'DLP send lines' "$($dlp.Count) (confirm the stored data on the server)"
    $bad = @($lines | Where-Object { $_ -match '\[(ERR|FTL)\]' })
    New-Result $(if ($bad.Count) { 'FAIL' } else { 'PASS' }) 'no error in the log' $(if ($bad.Count) { "$($bad.Count): " + (($bad | Select-Object -Last 5) -join ' | ') } else { '' })
    $warn = @($lines | Where-Object { $_ -match '\[WRN\]' })
    New-Result 'INFO' 'warnings in the log' $(if ($warn.Count) { "$($warn.Count): " + (($warn | Select-Object -Last 5) -join ' | ') } else { '0' })
}

function Invoke-AfterRepairCheck {
    if (-not (Get-InstalledVersionOrNull)) { Warn 'no Collector installed from an MSI here'; return 2 }
    $report = Join-Path $ReportDir ("verify-report-{0}.txt" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
    $results = @(Test-Folders) + @(Test-Config $checkId) + @(Test-Service $checkWait) + @(Test-Logs $checkMinutes)
    $out = @("Lider Collector check, $env:COMPUTERNAME, $(Get-Date -Format 's') (read only)")
    $out += $results | ForEach-Object { "[{0}] {1}{2}" -f $_.State, $_.Name, $(if ($_.Detail) { " : $($_.Detail)" } else { '' }) }
    foreach ($p in @($Data, $BackupRoot)) { if (Test-Path -LiteralPath $p) { $out += ''; $out += "icacls $p"; $out += @(& icacls.exe $p) } }
    $failed = @($results | Where-Object { $_.State -eq 'FAIL' }).Count
    $out += ''; $out += "RESULT: $(if ($failed) { "$failed check(s) FAILED" } else { 'all checks passed' })"
    $out | Set-Content -Path $report -Encoding utf8
    $out | ForEach-Object { Write-Host $_ }
    Write-Host "Report: $report"
    return $(if ($failed) { 1 } else { 0 })
}

if ($checkLibraryOnly) { return }
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Write-Warning 'Run this from an elevated (administrator) PowerShell. Nothing was checked.'; exit 2 }
try { $r = @(Invoke-AfterRepairCheck); exit [int]$r[-1] } catch { Write-Warning "error: $($_.Exception.Message)"; exit 2 }
