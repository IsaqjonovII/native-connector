# Builds AIBAConnector.cfe through a 1C base that may be used for it (a bench copy; Designer must get the configuration lock).
#   build.ps1 -Server 'localhost:3541\b_bilim' -LoginFile <connection string file> [-Platform 8.3.15]
param([Parameter(Mandatory)][string]$Server, [Parameter(Mandatory)][string]$LoginFile, [string]$Platform = '8.3.15', [string]$Version = '0.1.0')
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot; $out = Join-Path $here 'out'; $cfe = Join-Path $here 'AIBAConnector.cfe'
python (Join-Path $here 'make_ext.py') (Join-Path $out 'xml') $Version
$c = @{}; (Get-Content $LoginFile -Raw) -split ';' | Where-Object { $_.Trim() } | ForEach-Object { $k, $v = $_ -split '=', 2; $c[$k.Trim()] = $v.Trim().Trim('"') }
$env:AIBA_BUILD_PW = $c.Pwd
$designer = Join-Path $HOME '.claude\skills\onec-designer\scripts\onec_designer.py'
$load = @('/LoadConfigFromFiles', (Join-Path $out 'xml'), '-Extension', 'AIBAConnector')
$dump = @('/DumpCfg', $cfe, '-Extension', 'AIBAConnector')
foreach ($a in @($load, $dump)) {
    $r = python $designer run --platform $Platform --server $Server --user $c.Usr --password-env AIBA_BUILD_PW --allow-warnings --timeout 600 --op-name ext --log-dir (Join-Path $out 'logs') -- @a | ConvertFrom-Json
    "$($a[0]) ok=$($r.ok)"
    if (-not $r.ok) { Get-Content $r.log -Raw; $env:AIBA_BUILD_PW = $null; exit 1 }
}
$env:AIBA_BUILD_PW = $null
Get-Item $cfe | Select-Object Name, Length
