#requires -Version 7.0
# Produce one observation per process. Keep within-process samples together.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$InputDirectory)
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath $InputDirectory).Path
function Quantile([double[]]$values,[double]$p=0.5) {
    if(!$values.Count){throw 'Empty sample'}
    $ordered=@($values|Sort-Object)
    $i=($ordered.Count-1)*$p
    $left=[int][Math]::Floor($i)
    $right=[int][Math]::Ceiling($i)
    return $ordered[$left]+($i-$left)*($ordered[$right]-$ordered[$left])
}

function Observations([string]$side,[string]$target) {
    $folder="$root/$side/$target"
    $ui=@(Get-ChildItem -LiteralPath $folder -Filter 'ui-*.json')
    for($i=1;$i -le $ui.Count;$i++){
        $row=[ordered]@{target=$target;side=$side;pair=$i}
        foreach($page in 'ui','ready'){
            $path="$folder/$page-$i.json"
            if(!(Test-Path -LiteralPath $path)){continue}
            $window=Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
            $row["$($page)_issues"]=$window.count
            foreach($key in 'init','tray','trayPrivate','first','priv','ws','dialogMs','opened','retained'){
                $row["$($page)_$key"]=$window.$key
            }
            if($page -eq 'ready'){
                $row['dashboard']=$window.ready
                $row['transition']=$window.transition
            }
        }
        $sync=Get-Content -LiteralPath "$folder/sync-$i.json" -Raw|ConvertFrom-Json
        foreach($key in 'count','connect','first','firstBytes','managed','priv','ws','reopen'){
            $row["sync_$key"]=$sync.$key
        }
        foreach($size in $sync.count,1,64) {
            $batch=@($sync.samples|Where-Object size -eq $size)
            $row["n$($size)_ms"]=Quantile $batch.ms
            # AppDomain.MonitoringTotalAllocatedMemorySize updates in chunks on .NET 4.8.
            # The median of individual samples may be zero; average over the full burst.
            $row["n$($size)_bytes"]=($batch|Measure-Object bytes -Average).Average
        }
        if(Test-Path -LiteralPath "$folder/upload-$i.json"){
            $upload=Get-Content -LiteralPath "$folder/upload-$i.json" -Raw|ConvertFrom-Json
            foreach($group in $upload|Group-Object size){
                $row["upload_$($group.Name)"]=Quantile $group.Group.ms
            }
        }
        if(Test-Path -LiteralPath "$folder/duplicate-$i.json"){
            $duplicate=Get-Content -LiteralPath "$folder/duplicate-$i.json" -Raw|ConvertFrom-Json
            if($duplicate.exit -ne 0){throw "Duplicate launch failed: $folder/$i"}
            $row['duplicate']=$duplicate.ms
        }
        [pscustomobject]$row
    }
}

$observations=@()
$rows=foreach($target in 'net10','net48'){
    if(!(Test-Path -LiteralPath "$root/before/$target")){continue}
    $a=@(Observations before $target)
    $b=@(Observations after $target)
    if($a.Count -ne $b.Count -or $a.Count -lt 2){throw "Unmatched pairs: $target"}
    $observations+=$a
    $observations+=$b
    foreach($key in $a[0].psobject.Properties.Name){
        if($key -in 'target','side','pair'){continue}
        $left=@($a|ForEach-Object { $_.$key })
        $right=@($b|ForEach-Object { $_.$key })
        if($key -in 'sync_count','ui_issues','ready_issues'){
            if(@(($left+$right)|Select-Object -Unique).Count -ne 1){throw "Different workloads: $key"}
            continue
        }
        if($null -in $left -or $null -in $right){throw "Missing field: $key"}
        $old=Quantile $left
        $new=Quantile $right
        $lower=0
        for($i=0;$i -lt $left.Count;$i++){ if($right[$i] -lt $left[$i]){$lower++} }
        [pscustomobject]@{
            target=$target; metric=$key; pairs=$left.Count; lower=$lower
            before=$old; after=$new
            changePct=if($old){[math]::Round(($new/$old-1)*100,3)}
            factor=if($new){[math]::Round($old/$new,4)}
            oldQ1=Quantile $left 0.25; oldQ3=Quantile $left 0.75
            newQ1=Quantile $right 0.25; newQ3=Quantile $right 0.75
        }
    }
}
if(!$rows){throw 'No data'}
$observations|Export-Csv -Encoding utf8 -LiteralPath "$root/observations.csv"
$rows|Export-Csv -Encoding utf8 -LiteralPath "$root/comparison.csv"
$rows|ConvertTo-Json -Depth 4|Set-Content -Encoding utf8 -LiteralPath "$root/comparison.json"
$rows|Where-Object metric -in 'ui_first','dashboard','ready_priv','ready_dialogMs','sync_first','n1_ms','n64_ms','duplicate'|
    Format-Table target,metric,pairs,lower,before,after,changePct,factor
