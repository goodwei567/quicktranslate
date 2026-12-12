[CmdletBinding()]
param(
    [string]$Version = "1.3.0"
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$artifactsRoot = Join-Path $projectRoot "artifacts"
$publishDirectory = Join-Path $artifactsRoot "publish\win-x64"
$archivePath = Join-Path $artifactsRoot "QuickTranslate-v$Version-win-x64.zip"
$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
$dotnet = if ($dotnetCmd) { $dotnetCmd.Source } else { "C:\Program Files\dotnet\dotnet.exe" }

if (-not (Test-Path -LiteralPath $dotnet)) {
    throw ".NET SDK was not found. Install the .NET 8 SDK and retry."
}

$resolvedRoot = [System.IO.Path]::GetFullPath($projectRoot)
$resolvedArtifacts = [System.IO.Path]::GetFullPath($artifactsRoot)
if (-not $resolvedArtifacts.StartsWith($resolvedRoot + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to clean an artifacts directory outside the repository."
}

if (Test-Path -LiteralPath $artifactsRoot) {
    Remove-Item -LiteralPath $artifactsRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null

& $dotnet restore (Join-Path $projectRoot "QuickTranslate.csproj") -r win-x64
if ($LASTEXITCODE -ne 0) {
    throw "dotnet restore failed."
}

& $dotnet publish (Join-Path $projectRoot "QuickTranslate.csproj") `
    -c Release `
    -p:Platform=x64 `
    -p:RuntimeIdentifier=win-x64 `
    -p:SelfContained=true `
    -p:PublishTrimmed=false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -p:Version=$Version `
    --no-restore `
    -o $publishDirectory
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed."
}

# Keep Chinese and English WinUI MUI/resource folders; prune unused locale folders from the portable bundle.
$keepLocales = @("zh-cn", "zh-tw", "zh-hans", "zh-hant", "en-us", "en-gb")
Get-ChildItem -LiteralPath $publishDirectory -Directory |
    Where-Object {
        ($_.Name -match '^[a-z]{2,3}(-[A-Za-z]{2,4}){0,2}$') -and
        ($keepLocales -notcontains $_.Name.ToLowerInvariant()) -and
        ((Get-ChildItem -LiteralPath $_.FullName -File | Where-Object { $_.Name -notmatch '\.(mui|resources\.dll)$' }).Count -eq 0)
    } |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }

# Remove any stray debug symbols.
Get-ChildItem -LiteralPath $publishDirectory -Filter "*.pdb" -File |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }

Compress-Archive -Path (Join-Path $publishDirectory "*") -DestinationPath $archivePath -CompressionLevel Optimal

$publishedFiles = Get-ChildItem -LiteralPath $publishDirectory -Recurse -File
$unpackedMb = (($publishedFiles | Measure-Object Length -Sum).Sum) / 1MB
$archiveMb = (Get-Item -LiteralPath $archivePath).Length / 1MB
$hash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash

Write-Host ("Published: {0} ({1} files, {2:N2} MB unpacked)" -f $publishDirectory, $publishedFiles.Count, $unpackedMb)
Write-Host ("Archive:   {0} ({1:N2} MB)" -f $archivePath, $archiveMb)
Write-Host ("SHA-256:   {0}" -f $hash)
