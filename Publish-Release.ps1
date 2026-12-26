param([Parameter(Mandatory=$true)][string]$OutputDirectory, [string]$Dotnet = 'dotnet', [string]$InstallerCompiler)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Quota.Desktop/Quota.Desktop.csproj'
$projectProperties = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup
$version = $projectProperties.Version | Where-Object { $_ } | Select-Object -First 1
$framework = $projectProperties.TargetFramework | Where-Object { $_ } | Select-Object -First 1
$output = [IO.Path]::GetFullPath($OutputDirectory)
$name = "CodexQuota-$version-win-x64"
$payload = Join-Path $output $name
$setup = Join-Path $output "$name-setup.exe"
$feed = Join-Path $output 'CodexQuota-update.json'
if (Test-Path -LiteralPath $feed) { throw 'Update feed already exists; use a fresh output directory.' }
if ($InstallerCompiler) {
    $iscc = (Get-Command $InstallerCompiler -CommandType Application -ErrorAction Stop).Source
    if (Test-Path -LiteralPath $setup) { throw 'Installer already exists; use a fresh output directory.' }
}
if (Test-Path -LiteralPath $payload) { throw 'Use a fresh output directory; existing releases are never overwritten.' }
New-Item -ItemType Directory -Force -Path $payload | Out-Null
# Compress the ZIP and installer, not the assemblies mapped on every launch.
& $Dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReferencesDocumentationFiles=false -p:DebugType=None -p:DebugSymbols=false -p:IncludeSourceRevisionInInformationalVersion=false -o $payload
if ($LASTEXITCODE) { throw 'Desktop publish failed' }
$deps = Get-Content -LiteralPath (Join-Path $PSScriptRoot "Quota.Desktop/bin/Release/$framework/win-x64/CodexQuota.deps.json") -Raw | ConvertFrom-Json
$runtimeVersion = (($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/*' }) -split '/')[-1]
$desktopVersion = (($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64/*' }) -split '/')[-1]
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination (Join-Path $payload 'LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $cache "microsoft.netcore.app.runtime.win-x64/$runtimeVersion/LICENSE.TXT") -Destination (Join-Path $payload 'DOTNET-LICENSE.txt')
$notices = Join-Path $payload 'DOTNET-THIRD-PARTY-NOTICES.txt'
Copy-Item -LiteralPath (Join-Path $cache "microsoft.netcore.app.runtime.win-x64/$runtimeVersion/THIRD-PARTY-NOTICES.TXT") -Destination $notices
Copy-Item -LiteralPath (Join-Path $cache "microsoft.windowsdesktop.app.runtime.win-x64/$desktopVersion/LICENSE") -Destination (Join-Path $payload 'WINDOWSDESKTOP-LICENSE.txt')
$webViewVersion = (($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'Microsoft.Web.WebView2/*' }) -split '/')[-1]
# Keep the existing payload filenames so older updaters can install the bundle.
Add-Content -LiteralPath $notices -Encoding utf8 -Value @('', '', "Microsoft Edge WebView2 SDK $webViewVersion - LICENSE", '')
Add-Content -LiteralPath $notices -Encoding utf8 -Value (Get-Content -LiteralPath (Join-Path $cache "microsoft.web.webview2/$webViewVersion/LICENSE.txt") -Raw -Encoding utf8)
Add-Content -LiteralPath $notices -Encoding utf8 -Value @('', 'Microsoft Edge WebView2 SDK - NOTICE', '')
Add-Content -LiteralPath $notices -Encoding utf8 -Value (Get-Content -LiteralPath (Join-Path $cache "microsoft.web.webview2/$webViewVersion/NOTICE.txt") -Raw -Encoding utf8)
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs/portable.md') -Destination (Join-Path $payload 'README.md')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs/portable.en.md') -Destination (Join-Path $payload 'README.en.md')
$files = @(Get-ChildItem -LiteralPath $payload -File -Recurse | ForEach-Object { [IO.Path]::GetRelativePath($payload, $_.FullName).Replace('\','/') }) + @('install-files.json')
$manifest = @{ Format=1; Version=[string]$version; Files=@($files | Sort-Object) } | ConvertTo-Json -Depth 4
[IO.File]::WriteAllText((Join-Path $payload 'install-files.json'), $manifest)
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = Join-Path $output ($name + '.zip')
if (Test-Path -LiteralPath $zip) { throw 'Release ZIP already exists' }
[IO.Compression.ZipFile]::CreateFromDirectory($payload, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
$asset = Get-Item -LiteralPath $zip
$digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
$metadata = [ordered]@{
    draft = $false; prerelease = $false; tag_name = "v$version"
    assets = @([ordered]@{
        name = $asset.Name; size = $asset.Length; digest = "sha256:$digest"
        browser_download_url = "https://github.com/IcebearHound/CodexQuota/releases/download/v$version/$($asset.Name)"
    })
}
[IO.File]::WriteAllText($feed, ($metadata | ConvertTo-Json -Depth 4))
Write-Output $zip
Write-Output $feed
if ($InstallerCompiler) {
    $installer = Join-Path $PSScriptRoot 'installer/CodexQuota.iss'
    & $iscc '/Qp' "/DReleaseVersion=$version" "/DPayloadDir=$payload" "/O$output" $installer | Out-Host
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $setup)) { throw 'Installer compilation failed.' }
    Write-Output $setup
}
