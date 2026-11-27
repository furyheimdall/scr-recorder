[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$build = Join-Path $PSScriptRoot 'Build.ps1'
$program = & $build -PathOnly
if (!(Test-Path -LiteralPath $program -PathType Leaf)) { & $build }
Start-Process -FilePath $program -WorkingDirectory (Split-Path $program -Parent)
