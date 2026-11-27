[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path $PSScriptRoot -Parent
$findSdk = Join-Path $PSScriptRoot 'Find-DotNetSdk.ps1'
if (!(& $findSdk)) {
    $installer = Join-Path $env:TEMP ("scr-dotnet-install-" + [Guid]::NewGuid() + ".ps1")
    try {
        Invoke-WebRequest -UseBasicParsing 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer
        $installDir = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -Channel 10.0 -Architecture x64 -InstallDir $installDir -NoPath
        if ($LASTEXITCODE -ne 0 -or !(& $findSdk)) { throw 'Failed to install the .NET 10 SDK.' }
    } finally { if (Test-Path -LiteralPath $installer) { Remove-Item -LiteralPath $installer } }
}
Write-Output 'Dependencies ready. Run scripts\Build.ps1 or scripts\Run.ps1.'
