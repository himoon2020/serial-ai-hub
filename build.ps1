$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $Csc)) {
    throw "Windows .NET Framework C# compiler not found at $Csc"
}

$BinDir = Join-Path $Root 'bin'
New-Item -ItemType Directory -Path $BinDir -Force | Out-Null

$OutExe = Join-Path $BinDir 'serial-ai-hub.exe'
$UiHtml = Join-Path $Root 'webui\index.html'
$SrcFiles = Get-ChildItem (Join-Path $Root 'src') -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName }

$ArgsList = @(
    '/nologo',
    '/optimize+',
    '/target:exe',
    ('/out:' + $OutExe),
    '/reference:System.dll',
    '/reference:System.Core.dll',
    '/reference:System.Web.Extensions.dll',
    ('/resource:' + $UiHtml + ',SerialAiHub.index.html')
) + $SrcFiles

Write-Host "Building $OutExe ..."
& $Csc @ArgsList
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE"
}
Write-Host "Build succeeded: $OutExe"
