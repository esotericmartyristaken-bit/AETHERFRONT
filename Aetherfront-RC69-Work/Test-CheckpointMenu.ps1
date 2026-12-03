#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$CecilPath
)
$ErrorActionPreference = 'Stop'
Add-Type -Path (Resolve-Path -LiteralPath $CecilPath).Path
function Get-Types($types) {
    foreach ($type in $types) { $type; Get-Types $type.NestedTypes }
}
function Get-Methods($module) {
    $result = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($type in Get-Types $module.Types) {
        foreach ($method in $type.Methods) { $result.Add($method.FullName, $method) }
    }
    return ,$result
}
function Get-Body($method) {
    if (!$method.HasBody) { return '' }
    ($method.Body.Variables | ForEach-Object { $_.VariableType.FullName }) -join ';'
    ($method.Body.Instructions | ForEach-Object ToString) -join [char]10
    ($method.Body.ExceptionHandlers | ForEach-Object {
        "$($_.HandlerType):$($_.TryStart.Offset):$($_.TryEnd.Offset):$($_.HandlerStart.Offset):$($_.HandlerEnd.Offset):$($_.CatchType)"
    }) -join ';'
}
function Assert-Calls($method, $name, $count) {
    $actual = @($method.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq $name }).Count
    if ($actual -ne $count) { throw "$($method.FullName) calls ${name} $actual times; expected $count." }
}
function Audit($before, $after, $edited, $removed, $added) {
    if (Compare-Object @($before.AssemblyReferences.FullName | Sort-Object) @($after.AssemblyReferences.FullName | Sort-Object)) {
        throw 'Unexpected assembly reference change.'
    }
    $a = Get-Methods $before; $b = Get-Methods $after
    $checked = 0
    foreach ($name in $a.Keys) {
        if (!$b.ContainsKey($name)) { if ($name -cnotin $removed) { throw "Lost $name" }; continue }
        if ($name -cin $edited) { continue }
        if (((Get-Body $a[$name]) -join [char]10) -cne ((Get-Body $b[$name]) -join [char]10)) { throw "Unexpected IL change: $name" }
        $checked++
    }
    foreach ($name in $b.Keys) {
        if (!$a.ContainsKey($name) -and $name -cnotin $added) { throw "Unexpected addition: $name" }
    }
    foreach ($name in $edited + $added) {
        $method = $b[$name]
        foreach ($i in $method.Body.Instructions) {
            foreach ($target in @($i.Operand | Where-Object { $_ -is [Mono.Cecil.Cil.Instruction] })) {
                if (!$method.Body.Instructions.Contains($target)) { throw "Dangling branch in $name" }
                if ($i.OpCode.OperandType -eq 'ShortInlineBrTarget' -and [Math]::Abs($target.Offset - $i.Next.Offset) -gt 127) {
                    throw "Out-of-range short branch in $name"
                }
            }
        }
    }
    "$($after.Name): $checked unchanged methods verified."
}

$folder = (Resolve-Path -LiteralPath $BuildDirectory).Path
$a = [Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $folder 'Baseline/LmpClient.dll'))
$b = [Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $folder 'Client/LmpClient.dll'))
$c = [Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $folder 'Baseline/AetherfrontPersonalClient.dll'))
$d = [Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $folder 'Client/AetherfrontPersonalClient.dll'))
try {
    $window = 'LmpClient.Windows.Aetherfront.AetherfrontFactionWindow'
    $panel = 'Aetherfront.Personal.Client.FlightCheckpointClient'
    $version = 'System.String LmpClient.Apf.ApfClientSettings::get_ClientVersion()'
    $flush = 'System.Void LmpClient.Systems.KscScene.KscSceneSystem::FlushPendingRefreshes()'
    Audit $a $b @("System.Void ${window}::DrawWindowContent(System.Int32)", 'System.Void LmpClient.Aetherfront.AetherfrontUiTabs::.cctor()', $version, $flush) @() @("System.Void ${window}::OpenPersonalCheckpoints()", "System.Boolean ${window}::IsPersonalCheckpointsOpen()")
    Audit $c $d @("System.Void ${panel}::DrawWindow(System.Int32)", "System.Void ${panel}::Update()") @("System.Void ${panel}::OnGUI()") @("System.Void ${panel}::DrawEmbedded()", "System.Void ${panel}::DrawPersonalCheckpoints()")
    $ui = Get-Methods $b; $personal = Get-Methods $d
    Assert-Calls $ui["System.Void ${window}::DrawWindowContent(System.Int32)"] 'DrawPersonalCheckpoints' 1
    Assert-Calls $personal["System.Void ${panel}::Update()"] 'OpenPersonalCheckpoints' 2
    Assert-Calls $personal["System.Void ${panel}::Update()"] 'IsPersonalCheckpointsOpen' 1
    Assert-Calls $personal["System.Void ${panel}::DrawEmbedded()"] 'DrawWindow' 1
    Assert-Calls $personal["System.Void ${panel}::DrawEmbedded()"] 'Window' 0
    Assert-Calls $personal["System.Void ${panel}::DrawWindow(System.Int32)"] 'Request' 3
    Assert-Calls $ui[$flush] 'DoRefreshTrackingStationVessels' 1
    Assert-Calls $ui[$flush] 'get_realtimeSinceStartup' 2
    if (!($ui[$version].Body.Instructions | Where-Object Operand -CEQ 'kesas-rc69')) { throw 'Client version not advanced.' }
    if ($personal.ContainsKey("System.Void ${panel}::OnGUI()")) { throw 'Legacy floating checkpoint window still active.' }
    'PASS: integrated tab, both shortcuts, and existing save/refresh/restore actions.'
} finally { $a.Dispose(); $b.Dispose(); $c.Dispose(); $d.Dispose() }
