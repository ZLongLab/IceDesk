$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot

$framework = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'

$refs = @('PresentationFramework', 'PresentationCore', 'WindowsBase') | ForEach-Object { "/r:$framework\WPF\$_.dll" }
$common = @(
    '/nologo',
    '/optimize+',
    '/platform:x64',
    '/r:System.Web.Extensions.dll',
    '/r:System.Xaml.dll',
    '/r:System.Windows.Forms.dll',
    '/r:System.Drawing.dll'
) + $refs

$coreSrc = @(
    'src\Core\LocalStorage.cs',
    'src\Core\Abstractions.cs',
    'src\Disk\ProtectionGuard.cs',
    'src\Disk\SnapshotModel.cs',
    'src\Disk\SnapshotComparer.cs',
    'src\Disk\DiskScanner.cs',
    'src\Disk\ScanScheduler.cs',
    'src\Tasks\SessionTracker.cs',
    'src\App\NotificationManager.cs'
)

$appSrc = $coreSrc + @(
    'src\App\UiPrimitives.cs',
    'src\App\MainApp.cs',
    'src\UI\DrivePanel.cs',
    'src\UI\CodexWidget.cs'
)

$buildDir = Join-Path $PSScriptRoot 'build'
$distDir  = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
New-Item -ItemType Directory -Force -Path $distDir  | Out-Null

Write-Host '[1/4] Compiling Test.exe ...'
& $csc @common /main:Ice.Test /out:"$buildDir\Test.exe" @appSrc 'src\Tests\Test.cs'
if ($LASTEXITCODE) { throw 'Test build failed' }

Write-Host '[2/4] Running automated test suite ...'
& "$buildDir\Test.exe"
if ($LASTEXITCODE) { throw 'Tests failed' }

Write-Host '[3/4] Compiling release package (dist\IceDesk.exe, dist\Baseline.exe) ...'
& $csc @common /target:winexe /main:Ice.MainApp /out:"$distDir\IceDesk.exe" /win32manifest:app.manifest @appSrc
if ($LASTEXITCODE) { throw 'IceDesk build failed' }

& $csc @common /main:Ice.Baseline /out:"$distDir\Baseline.exe" @coreSrc 'src\Tools\Baseline.cs'
if ($LASTEXITCODE) { throw 'Baseline build failed' }

if (Test-Path '使用说明.md') { Copy-Item -LiteralPath '使用说明.md' -Destination "$distDir\使用说明.md" -Force }
if (Test-Path 'Codex.cmd') { Copy-Item -LiteralPath 'Codex.cmd' -Destination "$distDir\Codex.cmd" -Force }

Write-Host '[4/4] Compiling isolated Preview.exe ...'
& $csc @common /main:Ice.Preview /out:"$buildDir\Preview.exe" /win32manifest:app.manifest @appSrc 'src\Tools\Preview.cs'
if ($LASTEXITCODE) { throw 'Preview build failed' }

Write-Host 'Build succeeded!'
Write-Host "  Release package : $distDir\IceDesk.exe"
Write-Host "  Baseline tool   : $distDir\Baseline.exe"
Write-Host "  Test runner     : $buildDir\Test.exe"
Write-Host "  Isolated preview: $buildDir\Preview.exe"
