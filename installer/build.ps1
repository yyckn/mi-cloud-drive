$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot)
try {
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup[0].Version
    if (!(Test-Path 'artifacts/tools/wix.exe')) {
        dotnet tool install wix --tool-path artifacts/tools --version 5.0.2
        if ($LASTEXITCODE) { throw 'WiX installation failed' }
    }

    if (!(Test-Path '.wix/extensions/WixToolset.Netfx.wixext/5.0.2')) {
        & ./artifacts/tools/wix.exe extension add WixToolset.Netfx.wixext/5.0.2
        if ($LASTEXITCODE) { throw 'WiX Netfx extension installation failed' }
    }
    $stage = (New-Item -ItemType Directory -Path "artifacts/build-$([guid]::NewGuid().ToString('N'))").FullName
    $packages = foreach ($flavor in 'net48','net10') {
        $framework = $flavor -eq 'net48'
        $target = "-p:FrameworkBuild=$framework"
        dotnet build MiSync.slnx -c Release $target | Out-Host
        if ($LASTEXITCODE) { throw "$flavor build failed" }
        if ($framework) {
            & ./tests/MiSync.Tests/bin/Release/net48/MiSync.Tests.exe | Out-Host
        } else {
            dotnet run --project tests/MiSync.Tests -c Release --no-build | Out-Host
        }
        if ($LASTEXITCODE) { throw "$flavor tests failed" }

        $output = Join-Path $stage $flavor
        $options = @($target, '-p:DebugType=None', '-o', $output)
        if (!$framework) {
            $options += @('-r','win-x64','--self-contained','false','-p:PublishSingleFile=true')
        }
        dotnet publish src/MiSync -c Release @options | Out-Host
        if ($LASTEXITCODE) { throw "$flavor publish failed" }
        $exe = Get-Item -LiteralPath (Join-Path $output '小米云盘PC.exe')
        if ($exe.VersionInfo.ProductVersion -ne $version) { throw "$flavor executable version mismatch" }
        if (!$framework) {
            $config = Get-Content 'src/MiSync/bin/Release/net10.0-windows10.0.19041.0/win-x64/小米云盘PC.runtimeconfig.json' -Raw | ConvertFrom-Json
            if ($config.runtimeOptions.frameworks.name -notcontains 'Microsoft.WindowsDesktop.App' -or
                $config.runtimeOptions.includedFrameworks -or $exe.Length -gt 50MB) { throw 'Expected a framework-dependent desktop build' }
        }
        if ($framework) {
            $payload = [xml]'<Include xmlns="http://wixtoolset.org/schemas/v4/wxs" />'
            foreach ($item in Get-ChildItem $output -File | Where-Object Extension -In '.config','.dll') {
                $node = $payload.CreateElement('File', $payload.DocumentElement.NamespaceURI)
                $node.SetAttribute('Source', $item.FullName)
                [void]$payload.DocumentElement.AppendChild($node)
            }
            $payload.Save((Join-Path $stage 'Payload.wxi'))
        }
        $msi = Join-Path $stage "MiCloudDrive-$version-$flavor-x64.msi"
        & ./artifacts/tools/wix.exe build installer/Product.wxs -ext WixToolset.Netfx.wixext/5.0.2 -I $stage -arch x64 -d "Version=$version" -d "Flavor=$flavor" -d "PayloadDir=$output" -intermediateFolder "$stage/wix-$flavor" -pdbtype none -out $msi | Out-Host
        if ($LASTEXITCODE) { throw "$flavor MSI build failed" }
        Get-Item -LiteralPath $msi
    }
    if ($packages.Count -ne 2) { throw 'Expected two packages' }
    New-Item -ItemType Directory -Force -Path out | Out-Null
    $lines = foreach ($package in $packages) {
        Copy-Item -LiteralPath $package.FullName -Destination out -Force
        "$((Get-FileHash $package.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($package.Name)"
    }
    $lines | Set-Content "out/MiCloudDrive-$version-SHA256SUMS.txt" -Encoding ascii
    $lines
} finally { Pop-Location }
