$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot)
try {
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup[0].Version
    if (!(Test-Path 'artifacts/tools/wix.exe')) {
        dotnet tool install wix --tool-path artifacts/tools --version 5.0.2
        if ($LASTEXITCODE) { throw 'WiX installation failed' }
    }
    dotnet build MiSync.slnx -c Release -p:FrameworkBuild=true
    if ($LASTEXITCODE) { throw 'Build failed' }
    & ./tests/MiSync.Tests/bin/Release/net48/MiSync.Tests.exe
    if ($LASTEXITCODE) { throw 'Tests failed' }
    $output = "artifacts/publish-$([guid]::NewGuid().ToString('N'))"
    dotnet publish src/MiSync -c Release -p:FrameworkBuild=true -p:DebugType=None -o $output
    if ($LASTEXITCODE) { throw 'Publish failed' }
    $payload = [xml]'<Include xmlns="http://wixtoolset.org/schemas/v4/wxs" />'
    foreach ($item in Get-ChildItem $output -File -Filter '*' | Where-Object Extension -In '.exe','.config','.dll') {
        $node = $payload.CreateElement('File', $payload.DocumentElement.NamespaceURI)
        if ($item.Extension -eq '.exe') { $node.SetAttribute('Id', 'Exe') }
        $node.SetAttribute('Source', $item.FullName)
        [void]$payload.DocumentElement.AppendChild($node)
    }
    $payload.Save("$PWD\artifacts\Payload.wxi")
    & ./artifacts/tools/wix.exe build installer/Product.wxs -I artifacts -arch x64 -d "Version=$version" -intermediateFolder artifacts/wix -pdbtype none -out "out/MiCloudDrive-$version-net48-x64.msi"
    if ($LASTEXITCODE) { throw 'MSI build failed' }
} finally { Pop-Location }
