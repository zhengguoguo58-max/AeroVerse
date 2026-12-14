param(
    [switch]$FrameworkDependent,
    [switch]$SkipFrontend
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$frontendDir = Join-Path $root 'frontend'
$desktopProj = Join-Path $root 'desktop\AeroVerseDesktop.csproj'
$dist = Join-Path $root 'dist\AeroVerse'

if (-not $SkipFrontend) {
    Write-Host 'Building AeroVerse frontend...'
    Push-Location $frontendDir
    try {
        if (-not (Test-Path -LiteralPath 'node_modules')) {
            npm install
            if ($LASTEXITCODE -ne 0) { throw 'Frontend npm install failed' }
        }
        npm run build
        if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed' }
    } finally {
        Pop-Location
    }
}

if (Test-Path -LiteralPath $dist) {
    Remove-Item -LiteralPath $dist -Recurse -Force
}

$commonProps = @(
    '-c', 'Release',
    '-p:PublishSingleFile=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-p:SatelliteResourceLanguages=zh-Hans'
)

if ($FrameworkDependent) {
    Write-Host 'Publishing lightweight AeroVerse (requires .NET 8 Desktop Runtime)...'
    dotnet publish $desktopProj @commonProps -r win-x64 --self-contained false -o $dist
} else {
    Write-Host 'Publishing zero-dependency self-contained AeroVerse (win-x64)...'
    dotnet publish $desktopProj @commonProps -r win-x64 --self-contained true -p:IncludeNativeLibrariesForSelfExtract=true -o $dist
}

if ($LASTEXITCODE -ne 0) { throw 'AeroVerse desktop publish failed' }

$exeSize = [math]::Round((Get-Item (Join-Path $dist 'AeroVerseDesktop.exe')).Length / 1MB, 1)
Write-Host ("Publish complete: {0} | AeroVerseDesktop.exe={1} MB" -f $dist, $exeSize)
