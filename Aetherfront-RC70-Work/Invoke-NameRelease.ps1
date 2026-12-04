#requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_-]{1,15}$')][string]$PlayerName,
    [Parameter(Mandatory)][string]$ServerRoot,
    [switch]$ConfirmRelease
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$identity=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if(!$identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Run this operator-only command from an elevated PowerShell 7 session'}
$root=(Resolve-Path -LiteralPath $ServerRoot).Path
$inbox=Join-Path $root 'Aetherfront/NameRelease'
$registry=Join-Path $root 'Universe/IdentityBindings.json'
function Read-Shared([string]$Path){
    $item=Get-Item -LiteralPath $Path
    if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Unexpected link in operator path'}
    $f=[IO.File]::Open($Path,'Open','Read',([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    $r=[IO.StreamReader]::new($f)
    try{if($f.Length -gt 16MB){throw 'Operator input exceeds size limit'};$r.ReadToEnd() | ConvertFrom-Json}
    finally{$r.Dispose()}
}
$folder=Get-Item -LiteralPath $inbox
if(!$folder.PSIsContainer -or ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Protected game plugin inbox unavailable'}
$acl=Get-Acl -LiteralPath $inbox
$trusted=@('S-1-5-18','S-1-5-32-544')
if(!$acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted -or
    @($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {$_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted}).Count){throw 'Unexpected inbox permissions'}
$status=Read-Shared (Join-Path $root 'APFDiscordBridge/status.json')
if([Math]::Abs(([DateTimeOffset]::UtcNow-([DateTimeOffset]$status.updatedAt)).TotalSeconds) -gt 15 -or [int]$status.serverPid -le 0){throw 'No fresh game heartbeat; no request written'}
$binding=Read-Shared $registry
$matches=@($binding.accounts|Where-Object {$_.playerNames -icontains $PlayerName})
if($matches.Count -ne 1 -or $matches[0].accountId -cnotmatch '^key-[a-f0-9]{64}$'){throw 'Expected one current keyed reservation; nothing changed'}
function Invoke-Request([bool]$CheckOnly){
    $id=[Guid]::NewGuid().ToString('N')
    $request=[ordered]@{Id=$id;PlayerName=$PlayerName;AccountId=$matches[0].accountId;ServerPid=[int]$status.serverPid;
      ExpiresUtc=[DateTimeOffset]::UtcNow.AddMinutes(2).ToString('o');CheckOnly=$CheckOnly}
    $temp=Join-Path $inbox ("upload-$id.tmp")
    $file=[IO.FileStream]::new($temp,'CreateNew','Write','None')
    try{$file.Write([Text.Encoding]::UTF8.GetBytes(($request|ConvertTo-Json -Compress)));$file.Flush($true)}finally{$file.Dispose()}
    [IO.File]::Move($temp,(Join-Path $inbox "request-$id.json"),$false)
    $receipt=Join-Path $inbox "result-$id.json"
    $deadline=[DateTime]::UtcNow.AddSeconds(40)
    while(![IO.File]::Exists($receipt)){
        if([DateTime]::UtcNow -ge $deadline){throw "No receipt for $id; inspect protected NameRelease inbox before retrying"}
        Start-Sleep -Milliseconds 500
    }
    $result=Read-Shared $receipt
    if($result.id -cne $id -or $result.serverPid -ne $status.serverPid){throw 'Unexpected operator receipt identity'}
    $result
}
$check=Invoke-Request $true
$check
if($ConfirmRelease){
    if($check.code -cne 'eligible'){throw 'Server did not approve the check; no release request submitted'}
    $done=Invoke-Request $false
    $done
    if($done.code -cne 'released'){throw 'Server did not confirm release'}
    $after=Read-Shared $registry
    if(@($after.accounts|Where-Object {$_.playerNames -icontains $PlayerName}).Count){throw 'The name is already reserved again; inspect the receipt'}
}
