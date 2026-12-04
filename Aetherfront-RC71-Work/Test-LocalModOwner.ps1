#requires -Version 7.5
param([Parameter(Mandatory)][string]$Engine,[Parameter(Mandatory)][string]$Core,[Parameter(Mandatory)][string]$Fixture)
$ErrorActionPreference='Stop'
$Fixture=[IO.Path]::GetFullPath($Fixture)
if(Test-Path -LiteralPath $Fixture){throw 'Use a fresh fixture'}
$null=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Core).Path)
$engineAssembly=[Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Engine).Path)
$policy=$engineAssembly.GetType('KesasInstall.LocalModOwner',$true)
$flags=[Reflection.BindingFlags]'Static,NonPublic'
$match=$policy.GetMethod('MatchesKey',$flags)
$overlay=$policy.GetMethod('Overlay',$flags)
$removed=$policy.GetMethod('RemovedFiles',$flags)
function Assert($value,[string]$message){if(!$value){throw $message}}
function Put([string]$path,[string]$content){
    $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    [IO.File]::WriteAllText($path,$content)
}
function Sha([string]$text){
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))).ToLowerInvariant()
}
function Inventory($map){
    $rows=[Collections.Generic.List[ApfCore.ApfFileState]]::new()
    foreach($relative in $map.Keys){
        $rows.Add([ApfCore.ApfFileState]@{Path="GameData/$relative";Sha256=(Sha $map[$relative])})
    }
    return ,$rows
}
$identity="$Fixture/APF/Identity/private-key.xml"
$null=[IO.Directory]::CreateDirectory($Fixture)
$rsa=[Security.Cryptography.RSA]::Create(2048)
try {
    $pub=$rsa.ExportParameters($false)
    $fingerprint=Sha ('key-'+(Sha ([Convert]::ToBase64String($pub.Modulus)+'.'+[Convert]::ToBase64String($pub.Exponent))))
    Assert (!$match.Invoke($null,@($Fixture,$fingerprint))) 'Missing identity opted in'
    Put $identity ($rsa.ToXmlString($false))
    Assert (!$match.Invoke($null,@($Fixture,$fingerprint))) 'Public key alone opted in'
    Put $identity ($rsa.ToXmlString($true))
    Assert $match.Invoke($null,@($Fixture,$fingerprint)) 'Exact private-key owner did not opt in'
    Assert (!$match.Invoke($null,@($Fixture,(Sha 'another owner')))) 'Wrong owner opted in'
    Put $identity 'invalid'
    Assert (!$match.Invoke($null,@($Fixture,$fingerprint))) 'Invalid key opted in'
} finally {
    $rsa.Dispose()
    if(Test-Path -LiteralPath $identity){Remove-Item -LiteralPath $identity}
}

$data="$Fixture/GameData"
$stage="$Fixture/Stage"
$upstreamBefore=@{
    'MechJeb2/Keep.dll'='keep-stock';'MechJeb2/Replace.dll'='old';'MechJeb2/Delete.dll'='old';
    'MechJeb2/Unmodified.dll'='same'
}
$upstreamAfter=@{
    'MechJeb2/Keep.dll'='keep-stock';'MechJeb2/Replace.dll'='new';'MechJeb2/New.dll'='new';
    'MechJeb2/Unmodified.dll'='same';'MechJeb2/FileCollision'='new';'MechJeb2/DirectoryCollision/A.dll'='new'
}
foreach($key in $upstreamAfter.Keys){Put "$stage/$key" $upstreamAfter[$key]}
foreach($key in $upstreamBefore.Keys){Put "$data/$key" 'local-edit'}
Put "$data/MechJeb2/Unmodified.dll" 'same'
Put "$data/MechJeb2/New.dll" 'local-name-collision'
Put "$data/MechJeb2/NewLocal.dll" 'local-extra'
Put "$data/MechJeb2/FileCollision/Local.dll" 'local-extra'
Put "$data/MechJeb2/DirectoryCollision" 'local-extra'
$selected=@($overlay.Invoke($null,@($Fixture,$data,"$data/MechJeb2",$stage,(Inventory $upstreamBefore),(Inventory $upstreamAfter)))) | ForEach-Object Key
Assert ((($selected | Sort-Object) -join ',') -eq 'MechJeb2/Keep.dll,MechJeb2/NewLocal.dll') 'Changed, removed, new, stock or colliding files were selected for overlay'

Put "$data/Retired/Pack.dll" 'old'
Put "$data/Retired/User.dll" 'local'
Put "$data/Standalone/User.dll" 'local'
Put "$data/Squad/Stock.dll" 'stock'
$state=[ApfCore.ApfPackState]::new()
$state.Packages.Add([ApfCore.ApfPackageState]@{Root='Retired';Files=(Inventory @{'Retired/Pack.dll'='old'})})
$state.Packages.Add([ApfCore.ApfPackageState]@{Root='Squad';Files=(Inventory @{'Squad/Stock.dll'='stock'})})
$deletions=@($removed.Invoke($null,@($Fixture,[ApfCore.ApfPackManifest]::new(),$state.Packages)))
Assert ($deletions.Count -eq 1 -and $deletions[0].RelativePath -eq 'GameData/retired/pack.dll') 'Retirement did not target precisely the retired stock file'
$null=New-Item -ItemType Junction -Path "$data/MechJeb2/Linked" -Target "$data/Standalone"
$refused=$false
try {$null=@($overlay.Invoke($null,@($Fixture,$data,"$data/MechJeb2",$stage,(Inventory $upstreamBefore),(Inventory $upstreamAfter))))}
catch {$refused=$_.Exception.GetBaseException() -is [IO.InvalidDataException]}
Assert $refused 'Overlay accepted a junction'
'PASS: exact private-key gate, updated/removed/new/unchanged file precedence, local extras, collisions, retired stock, protected roots, junctions'
