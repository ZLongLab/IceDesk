param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'build\release'))
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    & .\build.ps1
    & .\test.ps1
    $out = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
    $zip = Join-Path $out 'IceDesk-v2.0.0-win-x64.zip'
    $files = 'IceDesk.exe', 'Baseline.exe', 'Codex.cmd', '使用说明.md' | ForEach-Object { Join-Path "$PSScriptRoot\dist" $_ }
    Compress-Archive -LiteralPath $files -DestinationPath $zip -CompressionLevel Optimal -Force
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetFileName($zip))" | Set-Content (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
    Write-Host "Created $zip"
} finally { Pop-Location }
