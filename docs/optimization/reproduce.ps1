#requires -Version 7.0
# Runs on an interactive Windows desktop. Two clean checkouts, no credentials or installed-app changes.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Output,
    [ValidateRange(2,30)][int]$Pairs=10
)
$ErrorActionPreference='Stop'
$project=(Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
$Output=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if(Test-Path -LiteralPath $Output){throw "Choose a new output folder: $Output"}
$null=New-Item -ItemType Directory -Path $Output
$old="$Output/original"
$new="$Output/candidate"
$patch=(Resolve-Path -LiteralPath "$PSScriptRoot/reference-tests.patch").Path
function Check-Git([string]$stage) {
    if($LASTEXITCODE){throw "Git failure: $stage"}
}

foreach($folder in $old,$new){
    git clone --quiet --no-hardlinks --local --no-checkout $project $folder
    Check-Git 'clone (use a full repository with history)'
    $rev=if($folder -eq $old){'405931f'}else{'c1972ebef668a2e911dedc23c0107958102e9166'}
    git -C $folder checkout --quiet --detach $rev
    Check-Git "checkout $rev"
}
git -C $old diff --exit-code --quiet 6ce5543 HEAD -- src Directory.Build.props
Check-Git 'baseline must not change the product'

# Only the driver needs the binary snapshot option; the first measurement uses
# precisely the original probes. Do not rebuild that snapshot after patching.
Copy-Item -LiteralPath "$new/tests/Measure.ps1" -Destination "$old/tests/Measure.ps1" -Force
& "$old/tests/Measure.ps1" -Output "$Output/before" -Runs 1 -SaveBinaries
& "$new/tests/Measure.ps1" -Output "$Output/after" -Runs 1 -SaveBinaries

# Add the later dashboard and upload instruments to an isolated reference tree.
git -C $old apply --index --unidiff-zero $patch
Check-Git 'reference probe overlay'
git -C $old diff --exit-code --quiet HEAD -- src Directory.Build.props
Check-Git 'reference overlay must not change the product'
foreach($framework in $false,$true){
    dotnet build "$old/MiSync.slnx" -c Release "-p:FrameworkBuild=$framework"
    if($LASTEXITCODE){throw "Reference build failed: FrameworkBuild=$framework"}
}
$options=@{
    Before="$Output/before/bin"
    After="$Output/after/bin"
    Output="$Output/pairs"
    Pairs=$Pairs
    DashboardReference="$old/tests/MiSync.DesktopTests/bin/Release"
    UploadReference="$old/tests/MiSync.Tests/bin/Release"
    DuplicateStartup=$true
}
& "$new/tests/Compare.ps1" @options
& "$new/tests/Compare-Summary.ps1" -InputDirectory "$Output/pairs"
