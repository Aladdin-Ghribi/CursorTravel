# Builds CursorTravel with the C# compiler that ships with Windows, runs the tests and packages it.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$tools = Join-Path $root 'third_party\scrcpy'
$out = Join-Path $root 'dist\CursorTravel'
$bundle = 'adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll', 'scrcpy-server', 'LICENSE.txt'

if ($bundle | Where-Object { -not (Test-Path (Join-Path $tools $_)) }) {
    $name = 'scrcpy-win64-v5.0.1'
    $hash = 'b12a2c4ee8be317422451fc7dcf8ee20a71b5ea7ef9ad73ddd825a25316227a5'
    $tmp = Join-Path $env:TEMP ('cursortravel-' + [guid]::NewGuid())
    New-Item -ItemType Directory -Force $tmp, $tools | Out-Null
    $zip = Join-Path $tmp "$name.zip"
    Write-Host "Downloading $name from GitHub..."
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest "https://github.com/Genymobile/scrcpy/releases/download/v5.0.1/$name.zip" -OutFile $zip -UseBasicParsing
    if ((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower() -ne $hash) { throw 'Checksum mismatch, not using the download.' }
    Expand-Archive $zip $tmp -Force
    foreach ($f in $bundle) { Copy-Item (Join-Path $tmp "$name\$f") $tools -Force }
    Remove-Item -Recurse -Force $tmp
}

New-Item -ItemType Directory -Force (Join-Path $out 'tools'), (Join-Path $root 'build') | Out-Null
$refs = '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll'
$sources = Get-ChildItem (Join-Path $root 'src\*.cs') | ForEach-Object FullName

$testTools = Join-Path $root 'build\tools'
New-Item -ItemType Directory -Force $testTools | Out-Null
foreach ($f in $bundle) { Copy-Item (Join-Path $tools $f) $testTools -Force }

& $csc /nologo /warn:4 /optimize+ /target:exe /main:CursorTravel.Tests "/out:$root\build\tests.exe" $refs $sources "$root\tests\Tests.cs"
if ($LASTEXITCODE) { throw 'Test build failed.' }
& "$root\build\tests.exe"
if ($LASTEXITCODE) { throw 'Tests failed.' }

$assets = Join-Path $root 'assets'
$art = "/win32icon:$assets\app.ico", "/resource:$assets\app.ico,app.ico", "/resource:$assets\logo.png,logo.png"
& $csc /nologo /warn:4 /optimize+ /target:winexe /platform:anycpu "/out:$out\CursorTravel.exe" $refs $art $sources
if ($LASTEXITCODE) { throw 'Build failed.' }

foreach ($f in $bundle) { Copy-Item (Join-Path $tools $f) (Join-Path $out 'tools') -Force }
Copy-Item (Join-Path $root 'SETUP.txt') $out -Force
Compress-Archive -Path $out -DestinationPath (Join-Path $root 'dist\CursorTravel.zip') -Force
Get-Item "$out\CursorTravel.exe", "$root\dist\CursorTravel.zip" | ForEach-Object { '{0}  {1:N0} KB' -f $_.FullName, ($_.Length / 1KB) }
