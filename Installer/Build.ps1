# Run from PowerShell 7 on Windows with the .NET 10 SDK and Unicode NSIS 3.
[CmdletBinding()]
param(
    [string] $MakeNsis,
    [switch] $SkipPublish,
    [switch] $TestPackage
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'DesktopOrganizer.csproj'
$properties = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup
$version = $properties.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Expected a three-part project version" }
$work = Join-Path $root "bin\installer\$version"
$payload = Join-Path $work 'payload'
$exe = Join-Path $payload 'DesktopOrganizer.exe'
if (!$MakeNsis) {
    $MakeNsis = (Get-Command makensis.exe -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (!$MakeNsis) {
        $paths = @(
            (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'NSIS\makensis.exe')
            (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'NSIS\makensis.exe')
            (Join-Path $env:USERPROFILE 'AppData\Local\electron-builder\Cache\nsis-*\nsis-*\Bin\makensis.exe')
        )
        $MakeNsis = (Get-Item -Path $paths -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
    }
}
if (!$MakeNsis -or !(Test-Path -LiteralPath $MakeNsis -PathType Leaf)) { throw 'Provide the path to NSIS 3 makensis.exe with -MakeNsis.' }
if (!$SkipPublish) {
    & dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false -p:DebugType=None -p:DebugSymbols=false -p:UseSharedCompilation=false -p:NuGetAudit=false --nologo -warnaserror -o $payload | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
}
$app = Get-Item -LiteralPath $exe
if (($app.VersionInfo.ProductVersion -split '\+')[0] -ne $version) { throw 'Staged binary version does not match the project.' }
$deps = Get-Content -LiteralPath (Join-Path $root "bin\Release\$($properties.TargetFramework)\win-x64\DesktopOrganizer.deps.json") -Raw | ConvertFrom-Json -AsHashtable
$packages = $deps.targets[$deps.runtimeTarget.name]["DesktopOrganizer/$version"].dependencies
$nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$core = $packages['runtimepack.Microsoft.NETCore.App.Runtime.win-x64']
$desktop = $packages['runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64']
if (!$core -or !$desktop) { throw 'The Windows Desktop runtime must be included.' }
$notices = Join-Path $work 'DesktopOrganizer-NOTICES.txt'
@(
    "DesktopOrganizer $version ($($properties.PackageLicenseExpression))"
    $properties.Copyright
    "Source code available at $($properties.RepositoryUrl)"
    Get-Content -Raw -LiteralPath (Join-Path $root 'LICENSE')
    ".NET Runtime $core"
    Get-Content -Raw -LiteralPath (Join-Path $nuget "microsoft.netcore.app.runtime.win-x64\$core\LICENSE.TXT")
    "Windows Desktop Runtime $desktop"
    Get-Content -Raw -LiteralPath (Join-Path $nuget "microsoft.windowsdesktop.app.runtime.win-x64\$desktop\LICENSE")
    Get-Content -Raw -LiteralPath (Join-Path $nuget "microsoft.netcore.app.runtime.win-x64\$core\THIRD-PARTY-NOTICES.TXT")
) | Set-Content -LiteralPath $notices -Encoding utf8

$defines = @('/INPUTCHARSET','UTF8','/V2','/WX',"/DVERSION=$version","/DBINARY=$exe","/DNOTICES=$notices",
    "/DICONFILE=$root\Assets\Organizer.ico","/DSIZEKB=$([math]::Ceiling(($app.Length+(Get-Item -LiteralPath $notices).Length)/1KB))")
if ($TestPackage) {
    # Compile-time isolation. The public installer has no switch that redirects registry/shortcut operations.
    $id = [guid]::NewGuid().ToString('N')
    $out = Join-Path $work "tests\$id"
    $file = Join-Path $out 'test-only.exe'
    $defines += "/DTESTID=$id"
    $defines += "/DTESTROOT=$out"
} else {
    $out = Join-Path $root "bin\publish\$version"
    $file = Join-Path $out "DesktopOrganizer-$version-Setup-x64.exe"
}
$null = [IO.Directory]::CreateDirectory($out)
& $MakeNsis @defines "/DOUTPUT=$file" (Join-Path $PSScriptRoot 'DesktopOrganizer.nsi') | Out-Host
if ($LASTEXITCODE -ne 0) { throw "makensis failed ($LASTEXITCODE)" }
$result = Get-Item -LiteralPath $file
if ($result.VersionInfo.ProductVersion -ne $version) { throw 'Installer version mismatch.' }
$sha = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
if (!$TestPackage) { "$sha  $($result.Name)" | Set-Content -LiteralPath "$file.sha256" -Encoding utf8 }
[pscustomobject]@{ Installer=$file; Version=$version; Size=$result.Length; SHA256=$sha; Payload=$exe }
