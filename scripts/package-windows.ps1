param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$project = Join-Path $projectRoot 'src\MintOtp\MintOtp.csproj'
[xml]$projectXml = Get-Content -LiteralPath $project -Raw
$version = [string]$projectXml.Project.PropertyGroup.Version
$destination = Join-Path $projectRoot "dist\$version"

Push-Location -LiteralPath $projectRoot
try {
    $commonArguments = @(
        'publish', $project, '-c', $Configuration, '-r', 'win-x64',
        '-p:PublishSingleFile=true', '-p:EnableSingleFileAnalyzer=false',
        '-p:EnableTrimAnalyzer=false', '-p:DebugType=None', '-p:DebugSymbols=false'
    )
    & dotnet @commonArguments --self-contained true `
        '-p:IncludeNativeLibrariesForSelfExtract=true' `
        '-p:EnableCompressionInSingleFile=true' -o (Join-Path $destination '便携版')
    if ($LASTEXITCODE -ne 0) { throw 'Portable Windows build failed.' }

    & dotnet @commonArguments --self-contained false -o (Join-Path $destination '轻量版')
    if ($LASTEXITCODE -ne 0) { throw 'Framework-dependent Windows build failed.' }

    Get-Item -LiteralPath (Join-Path $destination '便携版\MintOtp.exe'),
        (Join-Path $destination '轻量版\MintOtp.exe') |
        Select-Object FullName, Length
} finally {
    Pop-Location
}
