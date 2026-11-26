#Requires -Version 5.1
# Tests for ..\Test-CollectorAfterRepair.ps1 on real temp folders with a faked service. No elevation: the current user stands in for a trusted identity.
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\Test-CollectorAfterRepair.ps1
$ErrorActionPreference = 'Stop'
$tools = Split-Path -Parent $PSScriptRoot
$pass = 0; $fail = 0
function Check([string]$n, $c) { if ($c) { $script:pass++; Write-Host "  ok   $n" } else { $script:fail++; Write-Host "  FAIL $n" -ForegroundColor Red } }

. (Join-Path $tools 'Test-CollectorAfterRepair.ps1') -LibraryOnly
$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$script:LcTrusted = @('S-1-5-18', 'S-1-5-32-544', $me)
$root = Join-Path ([IO.Path]::GetTempPath()) ('lc-check-' + [guid]::NewGuid().ToString('N'))
$secret = 'S3CRET-CONTENT-MUST-NOT-APPEAR'

function Get-SvcStatus { $script:F.svc }
function Get-InstalledVersionOrNull { [version]'1.8.0' }
function Get-SvcConnections { $script:F.ports | ForEach-Object { [pscustomobject]@{ RemoteAddress = '192.168.20.61'; RemotePort = $_ } } }
function Start-Sleep { }

function Add-Users([string]$p) { & icacls.exe $p /grant '*S-1-5-32-545:(OI)(CI)RX' /Q | Out-Null }
function New-World([hashtable]$o = @{}) {
    if (Test-Path $root) { Protect-LcFolder $root | Out-Null; Remove-Item $root -Recurse -Force }
    $script:F = @{ svc = 'Running'; ports = @(443); url = 'https://192.168.20.61'; allow = 'false'; id = 14; open = $false; log = @('[INF] Inventory sync sent (delta, 2/9 modules, 1 request(s)).', '[INF] DLP: 3 event(s) sent, 0 queued.') }
    foreach ($k in $o.Keys) { $script:F[$k] = $o[$k] }
    $script:Data = Join-Path $root 'LiderCollector'; $script:BackupRoot = Join-Path $root 'LiderCollector-pilot-backup'; $script:ReportDir = Join-Path $root 'report'
    New-Item -ItemType Directory -Force (Join-Path $script:Data 'logs'), (Join-Path $script:BackupRoot 'b1'), $script:ReportDir | Out-Null
    [IO.File]::WriteAllText((Join-Path $script:Data 'collector.json'), ('{"server_url":"' + $F.url + '","allow_http":' + $F.allow + ',"collector_id":' + $F.id + '}'))
    [IO.File]::WriteAllText((Join-Path $script:Data 'secure.dat'), $secret)
    $stamp = (Get-Date).AddMinutes(-2).ToString('yyyy-MM-dd HH:mm:ss.fff zzz'); $old = (Get-Date).AddHours(-5).ToString('yyyy-MM-dd HH:mm:ss.fff zzz')
    @("$old [ERR] an old error outside the window") + @($F.log | ForEach-Object { "$stamp $_" }) | Set-Content (Join-Path $script:Data 'logs\collector-1.log')
    Protect-LcFolder $script:Data | Out-Null; Protect-LcFolder $script:BackupRoot | Out-Null
    if ($F.open) { Add-Users (Join-Path $script:BackupRoot 'b1') }
    $script:checkId = 14; $script:checkMinutes = 30; $script:checkWait = 0
}
function Run { $r = @(Invoke-AfterRepairCheck 6>$null); [int]$r[-1] }
function Report { Get-Content (Get-ChildItem $script:ReportDir -Filter 'verify-report-*.txt' | Select-Object -Last 1).FullName -Raw }

Write-Host '== parse'
$e = $null; [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $tools 'Test-CollectorAfterRepair.ps1'), [ref]$null, [ref]$e); Check 'no syntax errors' ($e.Count -eq 0)

Write-Host '== healthy computer'
New-World; $before = (Get-Acl $Data).Sddl; $cfgWas = Get-Content "$Data\collector.json" -Raw
$rc = Run; $r = Report
Check 'exit 0, all checks passed' ($rc -eq 0 -and $r -match 'RESULT: all checks passed')
Check 'permissions, config, id, connection and inventory are listed as PASS' ($r -match '\[PASS\] permissions' -and $r -match '\[PASS\] allow_http is False' -and $r -match '\[PASS\] collector id 14' -and $r -match '\[PASS\] service connects over HTTPS only : 192\.168\.20\.61:443' -and $r -match '\[PASS\] inventory accepted')
Check 'a missing backup folder is only information' ($r -match '\[INFO\] folder .*LiderCollectorUpgrade : not present')
Check 'the content of secure.dat is never in the report' ($r -notmatch $secret)
Check 'nothing was changed' ((Get-Acl $Data).Sddl -eq $before -and (Get-Content "$Data\collector.json" -Raw) -eq $cfgWas)

Write-Host '== each problem fails the run'
$cases = @(
    @{ n = 'an item in a backup folder open to Users';  o = @{ open = $true };                      m = '\[FAIL\] permissions .*pilot-backup' },
    @{ n = 'allow_http still true';                     o = @{ allow = 'true' };                    m = '\[FAIL\] allow_http is False' },
    @{ n = 'plain http server address';                 o = @{ url = 'http://192.168.20.61' };      m = '\[FAIL\] server address is https' },
    @{ n = 'another collector id';                      o = @{ id = 15 };                           m = '\[FAIL\] collector id 14 : collector_id=15' },
    @{ n = 'a connection to port 80';                   o = @{ ports = @(443, 80) };                m = '\[FAIL\] service connects over HTTPS only' },
    @{ n = 'no connection at all';                      o = @{ ports = @() };                       m = 'no connection seen' },
    @{ n = 'service stopped';                           o = @{ svc = 'Stopped' };                   m = '\[FAIL\] service running' },
    @{ n = 'no accepted inventory';                     o = @{ log = @('[INF] started') };          m = '\[FAIL\] inventory accepted' },
    @{ n = 'an error in the recent log';                o = @{ log = @('[INF] Inventory sync sent', '[ERR] boom') }; m = '\[FAIL\] no error in the log' }
)
foreach ($c in $cases) { New-World $c.o; $rc = Run; Check "$($c.n) -> exit 1" ($rc -eq 1 -and (Report) -match $c.m) }

try { Protect-LcFolder $root | Out-Null; Remove-Item $root -Recurse -Force } catch { }
Write-Host ''; Write-Host ("{0} passed, {1} failed" -f $pass, $fail); exit $(if ($fail) { 1 } else { 0 })
