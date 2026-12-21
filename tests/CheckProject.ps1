#Requires -Version 7.2
# Offline development gate. Never stages files, modifies Git state, signs or publishes.
param([switch]$ReleaseReview)
$ErrorActionPreference='Stop'
$base=Split-Path $PSScriptRoot -Parent
Push-Location $base
try {
    if(!$IsWindows){throw 'Windows only'}
    $files=@(git ls-files --cached --others --exclude-standard)
    if($LASTEXITCODE -ne 0){throw 'Cannot enumerate source tree'}
    foreach($path in $files){
        if($path -match '(^|/)(\.local|\.runtime|bin|obj|snapshots|node_modules)(/|$)|\.(exe|dll|zip|pfx|pem|key|log|dpapi)$|(^|/)(plan|verification|direct-bypass|before|job|system)\.json$'){
            throw 'Private or generated file included in project'
        }
    }
    foreach($check in '.local/test.json','src/Core/bin/library.dll','tests/obj/project.assets.json'){
        git check-ignore --quiet -- $check
        if($LASTEXITCODE -ne 0){throw 'Missing local exclusions'}
    }
    $props=([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup
    if($props.TreatWarningsAsErrors -ne 'true' -or $props.RuntimeIdentifier -ne 'win-x64' -or $props.NuGetAudit -ne 'true'){throw 'Platform or compiler policy'}
    foreach($item in 'packaging/portable.txt','packaging/portable-live.txt','src/Desktop/Program.cs'){
        if(!(Get-Content $item -Raw).Contains($props.Version)){throw 'Version mismatch'}
    }
    foreach($project in 'src/Core/Core.csproj','src/Desktop/Desktop.csproj','tests/Checks.csproj'){
        $projectXml=[xml](Get-Content $project -Raw)
        foreach($dep in $projectXml.SelectNodes('//PackageReference')){
            if($dep.Version -notmatch '^\d+\.\d+\.\d+$'){throw 'Unpinned dependency'}
        }
    }
    git diff --cached --check
    if($LASTEXITCODE -ne 0){throw 'Staged diff failed whitespace check'}
    if($ReleaseReview){
        git diff --cached --quiet
        if($LASTEXITCODE -ne 1){throw 'Manual release review requires a staged change'}
        git diff --cached --stat
        Write-Output 'Review the entire staged diff before any release. This command does not publish.'
    }
    'PASS Q05 source and package boundaries'
} finally { Pop-Location }
