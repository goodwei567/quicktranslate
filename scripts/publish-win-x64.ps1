[CmdletBinding()]
param(
    [string]$Version,
    [ValidateSet("Portable", "Lite", "Both")]
    [string]$Mode = "Portable"
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
if (-not $Version) {
    $project = [xml](Get-Content -LiteralPath (Join-Path $projectRoot 'QuickTranslate.csproj') -Raw -Encoding UTF8)
    $Version = $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
}
$artifactsRoot = Join-Path $projectRoot "artifacts"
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

function Invoke-QuickTranslatePublish {
    param(
        [string]$SubFolder,
        [string]$ArchiveSuffix,
        [bool]$SelfContained,
        [bool]$WinAppSdkSelfContained
    )

    $publishDirectory = Join-Path $artifactsRoot $SubFolder
    $archivePath = Join-Path $artifactsRoot "QuickTranslate-v$Version-win-x64$ArchiveSuffix.zip"
    if (Test-Path -LiteralPath $publishDirectory) {
        Remove-Item -LiteralPath $publishDirectory -Recurse -Force
    }
    if (Test-Path -LiteralPath $archivePath) {
        Remove-Item -LiteralPath $archivePath -Force
    }
    New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null

    & $dotnet publish (Join-Path $projectRoot "QuickTranslate.csproj") `
        -c Release `
        -p:Platform=x64 `
        -p:RuntimeIdentifier=win-x64 `
        -p:SelfContained=$SelfContained `
        -p:WindowsAppSDKSelfContained=$WinAppSdkSelfContained `
        -p:PublishTrimmed=false `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -p:Version=$Version `
        -o $publishDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish ($SubFolder) failed."
    }

    # Keep Chinese and English WinUI MUI/resource folders; prune unused locale folders.
    $keepLocales = @("zh-cn", "zh-tw", "zh-hans", "zh-hant", "en-us", "en-gb")
    Get-ChildItem -LiteralPath $publishDirectory -Directory |
        Where-Object {
            ($_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]{2,8}){0,2}$') -and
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
}

if ($Mode -eq "Portable" -or $Mode -eq "Both") {
    Invoke-QuickTranslatePublish -SubFolder "publish\win-x64" -ArchiveSuffix "" -SelfContained $true -WinAppSdkSelfContained $true
}

if ($Mode -eq "Lite" -or $Mode -eq "Both") {
    Invoke-QuickTranslatePublish -SubFolder "publish-lite\win-x64" -ArchiveSuffix "-lite" -SelfContained $false -WinAppSdkSelfContained $false
}
