[CmdletBinding()]
param([switch] $PathOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'app\ScrRecorder.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$versionDir = Join-Path $root "artifacts\portable\$version"
$release = Join-Path $versionDir 'ScrRecorder'
$program = Join-Path $release 'ScrRecorder.exe'
if ($PathOnly) { return $program }

$dotnet = & (Join-Path $PSScriptRoot 'Find-DotNetSdk.ps1')
if (!$dotnet) { throw 'The .NET 10 SDK is missing. Run scripts\Bootstrap.ps1 first.' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$stage = Join-Path $versionDir ('.publish-' + [Guid]::NewGuid().ToString('N'))
$runtime = Join-Path $stage 'runtime'
$profile = Join-Path $PSScriptRoot 'Portable.pubxml'
New-Item -ItemType Directory -Path $runtime -Force | Out-Null
try {
    & $dotnet publish $project -c Release -r win-x64 --self-contained true -o $runtime "-p:PublishProfileFullPath=$profile" --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Release publish failed.' }
    if (!(Test-Path -LiteralPath (Join-Path $stage 'ScrRecorder.exe') -PathType Leaf)) { throw 'Portable publish did not generate its root apphost.' }
    Remove-Item -LiteralPath (Join-Path $runtime 'ScrRecorder.exe')
    foreach ($name in 'README.md', 'THIRD-PARTY-NOTICES.md') {
        Move-Item -LiteralPath (Join-Path $runtime $name) -Destination $stage
    }

    # Never mix a release with stale DLLs, or delete files in an existing release.
    $previous = $null
    if (Test-Path -LiteralPath $release) {
        $previous = Join-Path $versionDir ('ScrRecorder.previous-' + [Guid]::NewGuid().ToString('N'))
        [IO.Directory]::Move($release, $previous)
        Write-Output "Previous release preserved: $previous"
    }
    try {
        [IO.Directory]::Move($stage, $release)
    } catch {
        if ($previous -and !(Test-Path -LiteralPath $release)) { [IO.Directory]::Move($previous, $release) }
        throw
    }
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
Write-Output $program
