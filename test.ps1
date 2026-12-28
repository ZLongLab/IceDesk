# Run after build.ps1. Keep test data out of dist.
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $f = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
    $refs = 'PresentationFramework','PresentationCore','WindowsBase' | ForEach-Object { "/r:$f\WPF\$_.dll" }
    $out = Join-Path $PSScriptRoot 'build\checks'
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    Copy-Item -LiteralPath .\dist\IceDesk.exe -Destination $out -Force
    foreach ($name in 'Acceptance','UpgradeChecks','ReviewEdges') {
        if ($name -eq 'UpgradeChecks') {
            # Includes the simulated devices in Preview.cs for the WPF scheduler test.
            $src = Get-ChildItem src -Recurse -File -Filter *.cs |
                Where-Object { $_.Directory.Name -ne 'Tests' -and $_.Name -ne 'Baseline.cs' } |
                ForEach-Object { $_.FullName }
            & "$f\csc.exe" /nologo /optimize+ /platform:x64 /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Drawing.dll @refs /main:UpgradeChecks "/out:$out\$name.exe" @src "tests\$name.cs"
        } else {
            & "$f\csc.exe" /nologo /platform:x64 /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll @refs "/r:$out\IceDesk.exe" "/out:$out\$name.exe" "tests\$name.cs"
        }
        if ($LASTEXITCODE) { throw "$name compile failed" }
        & "$out\$name.exe"
        if ($LASTEXITCODE) { throw "$name failed" }
    }
} finally { Pop-Location }
