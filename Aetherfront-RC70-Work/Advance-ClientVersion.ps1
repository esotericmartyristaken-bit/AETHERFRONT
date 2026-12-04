#requires -Version 7.5
param([Parameter(Mandatory)][string]$InputDll,[Parameter(Mandatory)][string]$OutputDll,[Parameter(Mandatory)][string]$Cecil,
      [Parameter(Mandatory)][string]$KspManaged,[Parameter(Mandatory)][string]$ClientDependencies)
$ErrorActionPreference='Stop'
if((Get-FileHash -LiteralPath $InputDll).Hash -cne '3FF6A36DAA14B1297402460E786F4C0846C7A433FCB28349C73B548B25E97F90' -or (Test-Path -LiteralPath $OutputDll)){throw 'Use exact RC69 client and a fresh output'}
Add-Type -Path (Resolve-Path -LiteralPath $Cecil).Path
$resolver=[Mono.Cecil.DefaultAssemblyResolver]::new()
foreach($dir in $KspManaged,$ClientDependencies){$resolver.AddSearchDirectory((Resolve-Path -LiteralPath $dir).Path)}
$options=[Mono.Cecil.ReaderParameters]::new()
$options.AssemblyResolver=$resolver
$module=[Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path -LiteralPath $InputDll).Path,$options)
try{
    $getter=@($module.GetType('LmpClient.Apf.ApfClientSettings').Methods|Where-Object Name -CEQ 'get_ClientVersion')
    $version=@($getter[0].Body.Instructions|Where-Object {$_.OpCode.Code -eq 'Ldstr'})
    $field=@($module.GetType('LmpClient.Apf.ApfClientBuildVersion').Fields|Where-Object Name -CEQ 'Value')
    if($getter.Count -ne 1 -or $version.Count -ne 1 -or $field.Count -ne 1 -or
        $version[0].Operand -cne 'kesas-rc69' -or $field[0].Constant -cne 'kesas-rc69'){throw 'Unexpected RC69 build identity'}
    $version[0].Operand='kesas-rc70';$field[0].Constant='kesas-rc70'
    $module.Write([IO.Path]::GetFullPath($OutputDll))
}finally{$module.Dispose();$resolver.Dispose()}
