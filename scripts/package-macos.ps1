param(
    [switch]$SkipPublish,
    [string]$DmgTool,
    [string]$Rcodesign
)
$ErrorActionPreference = 'Stop'
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Push-Location -LiteralPath $projectRoot
try {
    $desktopProject = Join-Path $projectRoot 'src\MintOtp.Desktop\MintOtp.Desktop.csproj'
    [xml]$projectXml = Get-Content -LiteralPath $desktopProject -Raw
    $version = $projectXml.Project.PropertyGroup.Version
    if (-not $DmgTool) { $DmgTool = Join-Path $projectRoot 'artifacts\build-tools\mint-dmg-pack.exe' }
    if (-not $Rcodesign) {
        $signingTool = Get-ChildItem -LiteralPath (Join-Path $projectRoot 'artifacts\build-tools\rcodesign') -Filter rcodesign.exe -Recurse | Select-Object -First 1
        if (-not $signingTool) { throw 'rcodesign not found. Pass -Rcodesign with its path.' }
        $Rcodesign = $signingTool.FullName
    }
    if (-not (Test-Path -LiteralPath $DmgTool)) { throw 'DMG packaging tool not found. Build scripts/dmg-pack first.' }
    $publish = Join-Path $projectRoot 'artifacts\macos-arm64\publish-single'
    if (-not $SkipPublish) {
        $publish = Join-Path $projectRoot ('artifacts\macos-arm64\publish-' + [Guid]::NewGuid().ToString('N'))

        dotnet publish $desktopProject -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false -p:EnableCompressionInSingleFile=true -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false -o $publish
        if ($LASTEXITCODE -ne 0) { throw 'macOS publish failed' }
        # Some incremental .NET publishes leave native assets only in the RID output.
        $nativeOutput = Join-Path $projectRoot 'src\MintOtp.Desktop\bin\Release\net8.0\osx-arm64'
        foreach ($library in 'libAvaloniaNative.dylib', 'libHarfBuzzSharp.dylib', 'libSkiaSharp.dylib') {
            $publishedLib = Join-Path $publish $library
            if (-not (Test-Path -LiteralPath $publishedLib -PathType Leaf)) {
                Copy-Item -LiteralPath (Join-Path $nativeOutput $library) -Destination $publishedLib
            }
        }
    }
    # Fresh staging prevents obsolete files from leaking into a later app version.
    $stage = Join-Path $projectRoot ('artifacts\macos-arm64\stage-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff'))
    $bundle = Join-Path $stage 'Mint.app'
    $macos = Join-Path $bundle 'Contents\MacOS'
    $resources = Join-Path $bundle 'Contents\Resources'
    New-Item -ItemType Directory -Path $macos,$resources -Force | Out-Null
    Get-ChildItem -LiteralPath $publish | Copy-Item -Destination $macos -Recurse
    Copy-Item -LiteralPath (Join-Path $projectRoot 'packaging\macos\Info.plist') -Destination (Join-Path $bundle 'Contents\Info.plist')
    Copy-Item -LiteralPath (Join-Path $projectRoot 'packaging\macos\ThirdPartyNotices.txt') -Destination $resources
    & $DmgTool --icon (Join-Path $projectRoot 'src\MintOtp.Desktop\Assets\Mint.png') (Join-Path $resources 'Mint.icns')
    if ($LASTEXITCODE -ne 0) { throw 'ICNS generation failed' }
    $entitlements = Join-Path $projectRoot 'packaging\macos\Entitlements.plist'
    $signLog = Join-Path $stage 'signing.log'
    & $Rcodesign sign --timestamp-url none --entitlements-xml-file "main:$entitlements" $bundle *> $signLog
    if ($LASTEXITCODE -ne 0) { throw 'Ad-hoc signing failed' }
    # rcodesign's verify subcommand reports an empty CMS as an error for valid
    # ad-hoc signatures. Independently verify pages, slots and bundle offsets.
    node (Join-Path $PSScriptRoot 'verify-macos-bundle.mjs') $bundle
    if ($LASTEXITCODE -ne 0) { throw 'Bundle integrity audit failed' }
    $destination = Join-Path $projectRoot 'dist\macOS'
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    $output = Join-Path $destination "Mint-$version-AppleSilicon.dmg"
    & $DmgTool $bundle $output (Join-Path $projectRoot 'src\MintOtp.Desktop\Assets\Mint.png')
    if ($LASTEXITCODE -ne 0) { throw 'DMG creation failed' }
    Write-Output "Bundle: $bundle"
    Write-Output "DMG: $output"
    Get-FileHash -LiteralPath $output -Algorithm SHA256
} finally { Pop-Location }
