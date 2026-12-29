param(
    [string]$Config = "",
    [int]$HttpPort = 0,
    [switch]$NoBrowser
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Exe = Join-Path $Root 'bin\serial-ai-hub.exe'

if (-not (Test-Path $Exe)) {
    & (Join-Path $Root 'build.ps1')
}

$ArgsList = @('serve')
if ($Config) {
    $ArgsList += @('--config', $Config)
} else {
    $DefaultCfg = Join-Path $Root 'config.json'
    $ExampleCfg = Join-Path $Root 'config.example.json'
    if (-not (Test-Path $DefaultCfg) -and (Test-Path $ExampleCfg)) {
        Copy-Item $ExampleCfg $DefaultCfg
    }
    $ArgsList += @('--config', $DefaultCfg)
}
if ($HttpPort -gt 0) {
    $ArgsList += @('--http-port', $HttpPort.ToString())
}
if (-not $NoBrowser) {
    $ArgsList += '--open'
}

& $Exe @ArgsList
