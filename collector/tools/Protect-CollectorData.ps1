#Requires -Version 5.1
<#
.SYNOPSIS
    Audits / locks a Lider IT ONE Collector data folder (and the upgrade backup folder) down to SYSTEM and Administrators. Same rules as the Collector 1.8.1 service.

.DESCRIPTION
    Default is an AUDIT: nothing is changed, every finding is listed. -Apply (elevated) then:
      * inheritance off on the folder, only SYSTEM and Administrators (full control), owner = Administrators
      * every file and sub-folder back to inherited-only permissions, owner = Administrators
      * links (junctions / symbolic links) inside are removed - they are never followed, their targets are never touched
      * only when the folder had been open: the "updates" sub-folder is deleted (unless an update is in progress) and enrollment.json / transport-policy.json / rollout.json that a
        non-trusted account owns are renamed aside (never used)
    Identities are given as SIDs, so it works on a Turkish (or any localised) Windows.
    Exit codes: 0 clean, 1 findings remain (or found in audit mode), 2 error.
#>
[CmdletBinding()]
param(
    [string[]]$Path = @((Join-Path $env:ProgramData 'LiderCollector'), (Join-Path $env:ProgramData 'LiderCollector-pilot-backup'), (Join-Path $env:ProgramData 'LiderCollectorUpgrade')),
    [switch]$Apply,
    [switch]$LibraryOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:LcTrusted = @('S-1-5-18', 'S-1-5-32-544')      # SYSTEM, BUILTIN\Administrators
$script:LcOwner = 'S-1-5-32-544'                       # '' = leave owners alone (tests without elevation)

function New-LcSid([string]$s) { New-Object Security.Principal.SecurityIdentifier($s) }
function Test-LcLink([string]$p) { return (([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) -ne 0) }

# every entry below $Root; a link is returned but never entered
function Get-LcEntries([string]$Root) {
    $stack = New-Object System.Collections.Stack; $stack.Push($Root)
    while ($stack.Count) {
        $dir = [string]$stack.Pop()
        foreach ($e in [IO.Directory]::GetFileSystemEntries($dir)) {
            $attr = [IO.File]::GetAttributes($e)
            $isDir = ($attr -band [IO.FileAttributes]::Directory) -ne 0
            $isLink = ($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0
            [pscustomobject]@{ Path = $e; IsDir = $isDir; IsLink = $isLink }
            if ($isDir -and -not $isLink) { $stack.Push($e) }
        }
    }
}

function Get-LcAcl([string]$p, [bool]$IsDir) {
    $sections = [Security.AccessControl.AccessControlSections]'Access, Owner'
    if ($IsDir) { return (New-Object IO.DirectoryInfo($p)).GetAccessControl($sections) }
    return (New-Object IO.FileInfo($p)).GetAccessControl($sections)
}

function Get-LcForeignRules($acl) {
    @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | Where-Object {
            $_.AccessControlType -eq 'Allow' -and [int]$_.FileSystemRights -ne 0 -and ($script:LcTrusted -notcontains $_.IdentityReference.Value) })
}

# findings of one folder tree; an empty result = only trusted identities have access
function Get-LcFindings([string]$Root) {
    if (-not (Test-Path -LiteralPath $Root)) { return }
    if (Test-LcLink $Root) { [pscustomobject]@{ Path = $Root; Issue = 'the folder itself is a link' }; return }
    $rootAcl = Get-LcAcl $Root $true
    if (-not $rootAcl.AreAccessRulesProtected) { [pscustomobject]@{ Path = $Root; Issue = 'inherits permissions from the parent' } }
    $items = @([pscustomobject]@{ Path = $Root; IsDir = $true; IsLink = $false }) + @(Get-LcEntries $Root)
    foreach ($i in $items) {
        if ($i.IsLink) { [pscustomobject]@{ Path = $i.Path; Issue = 'link inside the folder' }; continue }
        $acl = if ($i.Path -eq $Root) { $rootAcl } else { Get-LcAcl $i.Path $i.IsDir }
        foreach ($r in (Get-LcForeignRules $acl)) { [pscustomobject]@{ Path = $i.Path; Issue = ('access for {0}: {1}' -f $r.IdentityReference.Value, $r.FileSystemRights) } }
        if ($script:LcOwner) {
            $o = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
            if ($script:LcTrusted -notcontains $o) { [pscustomobject]@{ Path = $i.Path; Issue = "owned by $o" } }
        }
    }
}

function Set-LcOwner([string]$p, [bool]$IsDir) {
    if (-not $script:LcOwner) { return }
    $s = if ($IsDir) { New-Object Security.AccessControl.DirectorySecurity } else { New-Object Security.AccessControl.FileSecurity }
    $s.SetOwner((New-LcSid $script:LcOwner))
    if ($IsDir) { (New-Object IO.DirectoryInfo($p)).SetAccessControl($s) } else { (New-Object IO.FileInfo($p)).SetAccessControl($s) }
}

function Protect-LcFolder([string]$Root) {
    $result = [pscustomobject]@{ Path = $Root; WasExposed = $false; ItemsReset = 0; LinksRemoved = 0; UpdatesRemoved = $false; Quarantined = @(); Errors = @() }
    if (-not (Test-Path -LiteralPath $Root)) { return $result }
    if (Test-LcLink $Root) { $result.Errors += 'the folder itself is a link: not touched'; return $result }
    $rootAcl = Get-LcAcl $Root $true
    $result.WasExposed = (-not $rootAcl.AreAccessRulesProtected) -or (@(Get-LcForeignRules $rootAcl).Count -gt 0)

    $foreign = @()
    if ($result.WasExposed) {
        foreach ($name in 'enrollment.json', 'transport-policy.json', 'rollout.json') {
            $f = Join-Path $Root $name
            if (Test-Path -LiteralPath $f) { try { if ($script:LcTrusted -notcontains (Get-LcAcl $f $false).GetOwner([Security.Principal.SecurityIdentifier]).Value) { $foreign += $f } } catch { $foreign += $f } }
        }
    }

    $sec = New-Object Security.AccessControl.DirectorySecurity
    $sec.SetAccessRuleProtection($true, $false)
    foreach ($sid in $script:LcTrusted) {
        $sec.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-LcSid $sid), 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
    }
    try { Set-LcOwner $Root $true } catch { $result.Errors += "owner $Root : $($_.Exception.Message)" }
    (New-Object IO.DirectoryInfo($Root)).SetAccessControl($sec)

    # parents first (the list is built top-down), links are removed and never entered
    $queue = New-Object System.Collections.Queue; $queue.Enqueue($Root)
    while ($queue.Count) {
        $dir = [string]$queue.Dequeue()
        try { $entries = [IO.Directory]::GetFileSystemEntries($dir) } catch { $result.Errors += "$dir : $($_.Exception.Message)"; continue }
        foreach ($e in $entries) {
            try {
                $attr = [IO.File]::GetAttributes($e); $isDir = ($attr -band [IO.FileAttributes]::Directory) -ne 0
                if (($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    if ($isDir) { [IO.Directory]::Delete($e, $false) } else { [IO.File]::Delete($e) }   # the link only
                    $result.LinksRemoved++; continue
                }
                Set-LcOwner $e $isDir
                if ($isDir) {
                    $s = New-Object Security.AccessControl.DirectorySecurity; $s.SetAccessRuleProtection($false, $false); (New-Object IO.DirectoryInfo($e)).SetAccessControl($s)
                    $queue.Enqueue($e)
                } else {
                    $s = New-Object Security.AccessControl.FileSecurity; $s.SetAccessRuleProtection($false, $false); (New-Object IO.FileInfo($e)).SetAccessControl($s)
                }
                $result.ItemsReset++
            } catch { $result.Errors += "$e : $($_.Exception.Message)" }
        }
    }

    if ($result.WasExposed) {
        $upd = Join-Path $Root 'updates'
        if ((Test-Path -LiteralPath $upd) -and -not (Test-Path (Join-Path $Root 'update-journal.json')) -and -not (Test-Path (Join-Path $Root 'update-plan.json'))) {
            try { Remove-Item -LiteralPath $upd -Recurse -Force; $result.UpdatesRemoved = $true } catch { $result.Errors += "updates : $($_.Exception.Message)" }
        }
        foreach ($f in $foreign) {
            try { $to = "$f.quarantined-$(Get-Date -Format 'yyyyMMddHHmmss')"; [IO.File]::Move($f, $to); $result.Quarantined += (Split-Path $to -Leaf) } catch { $result.Errors += "$f : $($_.Exception.Message)" }
        }
    }
    return $result
}

if ($LibraryOnly) { return }

try {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin) { Write-Warning 'Run this from an elevated (administrator) PowerShell.'; exit 2 }
    $left = 0
    foreach ($p in $Path) {
        if (-not (Test-Path -LiteralPath $p)) { Write-Host "[acl] $p : not present"; continue }
        if ($Apply) {
            $r = Protect-LcFolder $p
            Write-Host ("[acl] {0}: was open={1} items reset={2} links removed={3} updates removed={4} set aside={5}" -f $p, $r.WasExposed, $r.ItemsReset, $r.LinksRemoved, $r.UpdatesRemoved, ($r.Quarantined -join ','))
            $r.Errors | Select-Object -First 10 | ForEach-Object { Write-Warning $_ }
        }
        $f = @(Get-LcFindings $p)
        Write-Host "[acl] $p : $($f.Count) finding(s)"
        $f | Select-Object -First 25 | ForEach-Object { Write-Host ("      {0}  ->  {1}" -f $_.Path, $_.Issue) }
        $left += $f.Count
    }
    if ($left) { exit 1 } else { exit 0 }
}
catch { Write-Warning "error: $($_.Exception.Message)"; exit 2 }
