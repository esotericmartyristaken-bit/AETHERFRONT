#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$ReleaseArchive,
    [Parameter(Mandatory)][string]$CecilPath,
    [Parameter(Mandatory)][string]$KspManaged,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$Output = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $Output) { throw 'Use a fresh staging directory.' }
$archive = (Resolve-Path -LiteralPath $ReleaseArchive).Path
if ((Get-FileHash -LiteralPath $archive).Hash -ne '72D4FBFC9A75B502C09491D590DB1C9234CFCDB476842706C206A3DF06BCF1B4') {
    throw 'This graft requires the exact shipping RC68 archive.'
}
Add-Type -Path (Resolve-Path -LiteralPath $CecilPath).Path

function One($values) {
    if (@($values).Count -ne 1) { throw "Expected one pinned IL match; found $(@($values).Count)." }
    $values
}
function Method($type, $name) { One @($type.Methods | Where-Object Name -CEQ $name) }
function Before($processor, $target, $opcode, $operand) {
    if ($null -eq $operand) { $processor.InsertBefore($target, $processor.Create($opcode)) }
    else { $processor.InsertBefore($target, $processor.Create($opcode, $operand)) }
}
function New-Method($type, $name, $returnType) {
    $method = [Mono.Cecil.MethodDefinition]::new($name, 'Public, Static, HideBySig', $returnType)
    $type.Methods.Add($method)
    $method
}

$release = [IO.Compression.ZipFile]::OpenRead($archive)
$template = [IO.MemoryStream]::new()
try {
    $entry = $release.GetEntry('ClientTemplate.zip').Open()
    try { $entry.CopyTo($template) } finally { $entry.Dispose() }
} finally { $release.Dispose() }
$template.Position = 0
$zip = [IO.Compression.ZipArchive]::new($template)
$resolver = [Mono.Cecil.DefaultAssemblyResolver]::new()
$resolver.AddSearchDirectory((Resolve-Path -LiteralPath $KspManaged).Path)
$baseline = Join-Path $Output 'Baseline'
$null = New-Item -ItemType Directory -Path $baseline
$resolver.AddSearchDirectory($baseline)
foreach ($plugin in $zip.Entries | Where-Object FullName -like 'GameData/LunaMultiplayer/Plugins/*.dll') {
    [IO.Compression.ZipFileExtensions]::ExtractToFile($plugin, (Join-Path $baseline $plugin.Name))
}
$reader = [Mono.Cecil.ReaderParameters]::new()
$reader.InMemory = $true
$reader.AssemblyResolver = $resolver
function Read-Plugin($name) {
    [Mono.Cecil.ModuleDefinition]::ReadModule((Join-Path $baseline $name), $reader)
}

$client = Read-Plugin 'LmpClient.dll'
$personal = Read-Plugin 'AetherfrontPersonalClient.dll'
$zip.Dispose()
$op = [Mono.Cecil.Cil.OpCodes]
$tab = 10
$window = $client.GetType('LmpClient.Windows.Aetherfront.AetherfrontFactionWindow')
$tabs = Method ($client.GetType('LmpClient.Aetherfront.AetherfrontUiTabs')) '.cctor'
$il = $tabs.Body.GetILProcessor()
$count = $tabs.Body.Instructions[0]
if ($count.OpCode.Code -ne 'Ldc_I4_S' -or $count.Operand -ne $tab) { throw 'Unexpected tab list.' }
$count.Operand = [sbyte]($tab + 1)
$names = One @($tabs.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stsfld' -and $_.Operand.Name -ceq 'Names' })
Before $il $names $op::Dup
Before $il $names $op::Ldc_I4 ([int]$tab)
Before $il $names $op::Ldstr 'Checkpoints'
Before $il $names $op::Stelem_Ref

$field = One @($window.Fields | Where-Object Name -CEQ '_tab')
$singleton = (Method ($client.GetType('LmpClient.MainSystem')) 'HandleWindowEvents').Body.Instructions |
    Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq 'get_Singleton' -and $_.Operand.DeclaringType.FullName -match 'AetherfrontFactionWindow' } |
    Select-Object -First 1 -ExpandProperty Operand
if ($null -eq $singleton) { throw 'Missing Aetherfront window singleton reference.' }
# SelectTab calls GUI.FocusControl: defer it to the existing IMGUI callback, not the hotkey Update().
$requested = [Mono.Cecil.FieldDefinition]::new('checkpointTabRequested', 'Private, Static', $client.TypeSystem.Boolean)
$window.Fields.Add($requested)
$open = New-Method $window 'OpenPersonalCheckpoints' $client.TypeSystem.Void
$il = $open.Body.GetILProcessor()
$il.Emit($op::Ldc_I4_1); $il.Emit($op::Stsfld, $requested)
$il.Emit($op::Call, $singleton); $il.Emit($op::Ldc_I4_1)
$il.Emit($op::Callvirt, (Method $window 'set_Display')); $il.Emit($op::Ret)

$isOpen = New-Method $window 'IsPersonalCheckpointsOpen' $client.TypeSystem.Boolean
$il = $isOpen.Body.GetILProcessor()
$closed = $il.Create($op::Ldc_I4_0)
$il.Emit($op::Call, $singleton); $il.Emit($op::Callvirt, (Method $window 'get_Display'))
$il.Emit($op::Brfalse, $closed)
$il.Emit($op::Call, $singleton); $il.Emit($op::Ldfld, $field)
$il.Emit($op::Ldc_I4, [int]$tab); $il.Emit($op::Ceq); $il.Emit($op::Ret)
$il.Append($closed); $il.Emit($op::Ret)

$checkpoint = $personal.GetType('Aetherfront.Personal.Client.FlightCheckpointClient')
$legacyPanel = Method $checkpoint 'OnGUI'
$legacyPanel.Name = 'DrawEmbedded'
$il = $legacyPanel.Body.GetILProcessor()
$start = One @($legacyPanel.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq 'get_width' })
$exit = $legacyPanel.Body.Instructions[-1]
$remove = @($legacyPanel.Body.Instructions | Where-Object { $_.Offset -gt $start.Offset -and $_ -ne $exit })
# Keep the original active/scene guard; replace only the floating button and GUILayout.Window.
$start.OpCode = $op::Ldarg_0; $start.Operand = $null
foreach ($i in $remove) { $il.Remove($i) }
Before $il $exit $op::Ldc_I4_0
Before $il $exit $op::Call (Method $checkpoint 'DrawWindow')

$drawPanel = Method $checkpoint 'DrawWindow'
$il = $drawPanel.Body.GetILProcessor()
$close = One @($drawPanel.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldstr' -and $_.Operand -ceq 'Close' })
$remove = @($drawPanel.Body.Instructions | Where-Object { $_.Offset -gt $close.Offset })
$close.OpCode = $op::Ret; $close.Operand = $null
foreach ($i in $remove) { $il.Remove($i) }

$draw = New-Method $checkpoint 'DrawPersonalCheckpoints' $personal.TypeSystem.Void
$il = $draw.Body.GetILProcessor()
$live = One @($checkpoint.Fields | Where-Object Name -CEQ 'live')
$ready = $il.Create($op::Ldsfld, $live)
$label = (One @($drawPanel.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -match 'GUILayout::Label\(System.String,UnityEngine.GUILayoutOption\[\]\)' } | Select-Object -First 1)).Operand
$il.Emit($op::Ldsfld, $live); $il.Emit($op::Brtrue, $ready)
$il.Emit($op::Ldstr, 'Personal checkpoints are not available in this session yet.')
$il.Emit($op::Ldc_I4_0); $il.Emit($op::Newarr, $label.Parameters[1].ParameterType.ElementType)
$il.Emit($op::Call, $label); $il.Emit($op::Ret)
$il.Append($ready); $il.Emit($op::Call, $legacyPanel); $il.Emit($op::Ret)

$update = Method $checkpoint 'Update'
$il = $update.Body.GetILProcessor()
$stores = @($update.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stfld' -and $_.Operand.Name -ceq 'visible' })
if ($stores.Count -ne 2) { throw 'Expected exactly two checkpoint hotkey sites.' }
foreach ($store in $stores) {
    # Insert just before the original store so existing short branches keep their target.
    Before $il $store.Previous.Previous $op::Call ($personal.ImportReference($open))
}
$read = One @($update.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldfld' -and $_.Operand.Name -ceq 'visible' })
$read.Previous.OpCode = $op::Nop
$read.OpCode = $op::Call; $read.Operand = $personal.ImportReference($isOpen)

$content = Method $window 'DrawWindowContent'
$il = $content.Body.GetILProcessor()
# Apply the hotkey after the host has refreshed/reset its server and faction context.
$context = One @($content.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq 'SynchronizeFactionContext' })
$next = $context.Next
Before $il $next $op::Ldsfld $requested
Before $il $next $op::Brfalse $next
Before $il $next $op::Ldc_I4_0
Before $il $next $op::Stsfld $requested
Before $il $next $op::Ldarg_0
Before $il $next $op::Ldc_I4 ([int]$tab)
Before $il $next $op::Call (Method $window 'SelectTab')
$switch = One @($content.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Switch' })
$endScroll = One @($content.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -ceq 'EndScrollView' })
Before $il $switch $op::Dup
Before $il $switch $op::Ldc_I4 ([int]$tab)
Before $il $switch $op::Bne_Un $switch
Before $il $switch $op::Pop
Before $il $switch $op::Call ($client.ImportReference($draw))
Before $il $switch $op::Br $endScroll

# New instructions can push an existing short branch beyond its one-byte displacement.
foreach ($method in @($update, $content)) {
    $long = @{ Br_S=$op::Br; Brfalse_S=$op::Brfalse; Brtrue_S=$op::Brtrue; Beq_S=$op::Beq; Bne_Un_S=$op::Bne_Un; Leave_S=$op::Leave }
    foreach ($i in $method.Body.Instructions) {
        $key = $i.OpCode.Code.ToString()
        if ($long.ContainsKey($key)) { $i.OpCode = $long[$key] }
        elseif ($i.OpCode.OperandType -eq 'ShortInlineBrTarget') { throw "Unhandled short branch: $key" }
    }
}

$getter = Method ($client.GetType('LmpClient.Apf.ApfClientSettings')) 'get_ClientVersion'
$versionText = One @($getter.Body.Instructions | Where-Object OpCode -EQ $op::Ldstr)
$versionField = One @($client.GetType('LmpClient.Apf.ApfClientBuildVersion').Fields | Where-Object Name -CEQ 'Value')
if ($versionText.Operand -cne 'kesas-rc68' -or $versionField.Constant -cne 'kesas-rc68') { throw 'Unexpected client version.' }
$versionText.Operand = $versionField.Constant = 'kesas-rc69'

# Lock replies can arrive across many frames; keep the dirty flag until one shared rebuild can consume it.
$ksc = $client.GetType('LmpClient.Systems.KscScene.KscSceneSystem')
$flush = Method $ksc 'FlushPendingRefreshes'
$il = $flush.Body.GetILProcessor()
$at = One @($flush.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldc_I4_0' })
$exit = $flush.Body.Instructions[-1]
$enter = One @($flush.Body.Instructions | Where-Object { $_.Operand -eq $at })
$clock = (One @($update.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -ceq 'System.Single UnityEngine.Time::get_realtimeSinceStartup()' } | Select-Object -First 1)).Operand
$deadline = [Mono.Cecil.FieldDefinition]::new('trackingStationNextRefresh', 'Private, Static', $client.TypeSystem.Single)
$ksc.Fields.Add($deadline)
$gate = $il.Create($op::Call, $client.ImportReference($clock))
$il.InsertBefore($at, $gate)
$enter.Operand = $gate
Before $il $at $op::Ldsfld $deadline
Before $il $at $op::Blt_Un $exit
Before $il $at $op::Call ($client.ImportReference($clock))
Before $il $at $op::Ldc_R4 ([single]0.25)
Before $il $at $op::Add
Before $il $at $op::Stsfld $deadline

$candidate = Join-Path $Output 'Client'
$null = New-Item -ItemType Directory -Path $candidate
try {
    $personal.Write((Join-Path $candidate 'AetherfrontPersonalClient.dll'))
    $client.Write((Join-Path $candidate 'LmpClient.dll'))
    Get-FileHash -LiteralPath (Join-Path $candidate 'AetherfrontPersonalClient.dll'), (Join-Path $candidate 'LmpClient.dll')
} finally { $personal.Dispose(); $client.Dispose(); $resolver.Dispose() }
