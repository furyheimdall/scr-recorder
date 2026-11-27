# Return a dotnet host with the .NET 10 SDK, not just a runtime or older SDK.
$localHost = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$hosts = @($localHost) + @(Get-Command dotnet.exe -CommandType Application -All -ErrorAction SilentlyContinue | ForEach-Object { $_.Source })
foreach ($candidate in ($hosts | Select-Object -Unique)) {
    if (!(Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
    $sdks = & $candidate --list-sdks
    if ($LASTEXITCODE -eq 0 -and ($sdks -match '^10\.0\.\d+\s+\[')) { return $candidate }
}
