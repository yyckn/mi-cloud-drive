# Run in a signed-in Windows desktop. Uses temporary sync roots and no real credentials.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Output,
    [ValidateRange(1,50)][int]$Runs=5,
    [ValidateRange(100,50000)][int]$Files=2048,
    [ValidateRange(1,5000)][int]$Issues=1000,
    [ValidateSet('net10','net48')][string[]]$Targets=@('net10','net48'),
    [switch]$SaveBinaries,
    [switch]$NoBuild,
    [switch]$NoCapture,
    [switch]$OnlyUI
)
$ErrorActionPreference='Stop'
$Output=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
Push-Location (Split-Path $PSScriptRoot)
try {
    foreach ($target in $Targets) {
        $framework=$target -eq 'net48'
        $tfm=if($framework){'net48'}else{'net10.0-windows10.0.19041.0'}
        $root=Join-Path $Output $target
        New-Item -Type Directory -Path $root -Force | Out-Null
        if(!$NoBuild){
            dotnet build MiSync.slnx -c Release "-p:FrameworkBuild=$framework"
            if($LASTEXITCODE){throw "Build failed: $target"}
        }
        $desktop=".\tests\MiSync.DesktopTests\bin\Release\$tfm\MiSync.DesktopTests.exe"
        $core=".\tests\MiSync.Tests\bin\Release\$tfm\MiSync.Tests.exe"
        if($SaveBinaries){
            foreach($project in 'MiSync.Tests','MiSync.DesktopTests'){
                $snapshot="$Output/bin/$tfm/$project"
                if(Test-Path -LiteralPath $snapshot){throw "Snapshot already exists: $snapshot"}
                $null=New-Item -Type Directory -Path $snapshot
                Copy-Item -Path "tests/$project/bin/Release/$tfm/*" -Destination $snapshot -Recurse
            }
        }
        if(!$NoCapture){
            & $desktop --capture $root
            if($LASTEXITCODE){throw "Window capture failed: $target"}
        }
        for($i=1;$i -le $Runs;$i++){
            $ui=& $desktop --measure $Issues
            if($LASTEXITCODE){throw "Desktop probe failed: $target"}
            $ui | Set-Content -Encoding utf8 "$root/ui-$i.json"
            $u=$ui | ConvertFrom-Json
            Write-Host "$target $i UI first=$($u.first) ms, private=$($u.priv), issues=$($u.dialogMs) ms"
            if($OnlyUI){continue}
            $sync=& $core --measure $Files
            if($LASTEXITCODE){throw "Sync probe failed: $target"}
            $sync | Set-Content -Encoding utf8 "$root/sync-$i.json"
            $s=$sync | ConvertFrom-Json
            Write-Host "$target $i Sync first=$($s.first) ms, retained=$($s.managed), private=$($s.priv)"
        }
    }
} finally { Pop-Location }
