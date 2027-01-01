#requires -Version 7.0
# Compare trusted Release test binaries copied with Measure.ps1 -SaveBinaries.
# Uses new processes, temporary sync roots and fake services. Never run in parallel.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Before,
    [Parameter(Mandatory)][string]$After,
    [Parameter(Mandatory)][string]$Output,
    [ValidateRange(2,30)][int]$Pairs=10,
    [ValidateRange(100,50000)][int]$Files=2048,
    [ValidateRange(1,5000)][int]$Issues=1000,
    [ValidateSet('net10','net48')][string[]]$Targets=@('net10','net48'),
    [string]$UploadReference,
    [string]$DashboardReference,
    [switch]$DuplicateStartup
)
$ErrorActionPreference='Stop'
$bins=@{ before=(Resolve-Path -LiteralPath $Before).Path; after=(Resolve-Path -LiteralPath $After).Path }
$Output=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if(Test-Path -LiteralPath $Output){throw "Choose an unused output directory: $Output"}
$null=New-Item -ItemType Directory -Path $Output

function Save-Probe([string]$exe,[string[]]$arguments,[string]$result) {
    $json=& $exe @arguments
    if($LASTEXITCODE){throw "Probe exit $LASTEXITCODE ($exe $arguments)"}
    $null=$json|ConvertFrom-Json
    $json|Set-Content -Encoding utf8 -LiteralPath $result
}

function Measure-Duplicate([string]$folder) {
    # Keep the named object alive, without taking ownership. Both versions must
    # already support the exact same --startup guard. No activation or login.
    $current=[Diagnostics.Process]::GetCurrentProcess()
    try { $name='Local\MiSync.' + $current.SessionId } finally { $current.Dispose() }
    $guard=[Threading.Mutex]::new($false,$name)
    try {
        $exe=Join-Path $folder '小米云盘PC.exe'
        $p=Start-Process -FilePath $exe -ArgumentList '--startup' -WindowStyle Hidden -PassThru
        try {
            if(!$p.WaitForExit(8000) -or $p.ExitCode){throw 'Duplicate did not exit cleanly'}
            [PSCustomObject]@{ms=($p.ExitTime-$p.StartTime).TotalMilliseconds;exit=$p.ExitCode}
        } finally { $p.Dispose() }
    } finally { $guard.Dispose() }
}

foreach ($t in $Targets) {
    $tfm=if($t -eq 'net48'){'net48'}else{'net10.0-windows10.0.19041.0'}
    foreach($side in 'before','after'){
        $null=New-Item -ItemType Directory -Path "$Output/$side/$t"
    }
    for($i=1;$i -le $Pairs;$i++){
        $order=if($i % 2){'before','after'}else{'after','before'}
        foreach($side in $order){
            $root="$($bins[$side])/$tfm"
            $dest="$Output/$side/$t"
            $desktop="$root/MiSync.DesktopTests"
            $core="$root/MiSync.Tests/MiSync.Tests.exe"
            Save-Probe "$desktop/MiSync.DesktopTests.exe" @('--measure',$Issues) "$dest/ui-$i.json"
            if ($DashboardReference) {
                $ready=if($side -eq 'before'){"$DashboardReference/$tfm"}else{$desktop}
                Save-Probe "$ready/MiSync.DesktopTests.exe" @('--measure-ready',$Issues) "$dest/ready-$i.json"
            }
            Save-Probe $core @('--measure',$Files) "$dest/sync-$i.json"
            if ($UploadReference) {
                $io=if($side -eq 'before'){"$UploadReference/$tfm/MiSync.Tests.exe"}else{$core}
                Save-Probe $io @('--measure-upload') "$dest/upload-$i.json"
            }
            if ($DuplicateStartup) {
                Measure-Duplicate $desktop | ConvertTo-Json -Compress | Set-Content -Encoding utf8 "$dest/duplicate-$i.json"
            }
            Write-Host "$t $i/$Pairs $side verified"
        }
    }
}
