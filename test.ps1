$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

& (Join-Path $Root 'build.ps1')

$BinDir = Join-Path $Root 'bin'
$TestExe = Join-Path $BinDir 'serial-ai-hub-tests.exe'
$UiHtml = Join-Path $Root 'webui\index.html'
$SrcFiles = Get-ChildItem (Join-Path $Root 'src') -Filter '*.cs' | Where-Object { $_.Name -ne 'Program.cs' } | Sort-Object Name | ForEach-Object { $_.FullName }
$TestFile = Join-Path $Root 'tests\RunTests.cs'

$ArgsList = @(
    '/nologo',
    '/target:exe',
    ('/out:' + $TestExe),
    '/reference:System.dll',
    '/reference:System.Core.dll',
    '/reference:System.Web.Extensions.dll',
    ('/resource:' + $UiHtml + ',SerialAiHub.index.html')
) + $SrcFiles + @($TestFile)

Write-Host "Building test runner $TestExe ..."
& $Csc @ArgsList
if ($LASTEXITCODE -ne 0) {
    throw "Test build failed with exit code $LASTEXITCODE"
}

Write-Host "Running end-to-end tests ..."
& $TestExe (Join-Path $BinDir 'serial-ai-hub.exe')
$TestExit = $LASTEXITCODE
Remove-Item $TestExe -ErrorAction SilentlyContinue
if ($TestExit -ne 0) {
    throw "Tests failed with exit code $TestExit"
}
