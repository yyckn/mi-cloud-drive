param([switch]$SelfContained)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet build MiSync.slnx -c Release
    if ($LASTEXITCODE) { throw 'Build failed.' }
    dotnet run --project tests/MiSync.Tests -c Release --no-build
    if ($LASTEXITCODE) { throw 'Tests failed.' }
    $publish = @('publish', 'src/MiSync/MiSync.csproj', '-c', 'Release', '-r', 'win-x64',
        '-p:PublishSingleFile=true', '-p:DebugType=None')
    if ($SelfContained) {
        $publish += @('--self-contained', 'true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-o', 'out/portable')
    } else {
        $publish += @('--self-contained', 'false', '-o', 'out')
    }
    dotnet @publish
    if ($LASTEXITCODE) { throw 'Publish failed. Close the running copy of MiSync first.' }
} finally { Pop-Location }
