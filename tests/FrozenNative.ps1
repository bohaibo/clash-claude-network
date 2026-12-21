#Requires -Version 7.2
param([Parameter(Mandatory)][string]$Work)
$ErrorActionPreference='Stop'
$project=(Resolve-Path "$PSScriptRoot/..").Path
$workPath=(Resolve-Path -LiteralPath $Work).Path
if((Split-Path $workPath -Parent) -ne "$project\.local\builds"){throw 'Invalid evidence folder'}
$dir=New-Item -Path (Join-Path $workPath ('native-'+[guid]::NewGuid().ToString('N'))) -ItemType Directory
$null=New-Item -Path "$dir/.local" -ItemType Directory
$null=New-Item -Path "$dir/tests" -ItemType Directory
$source="$project/src/Core/Integration/Native"
function Read-Tree([string]$text) {
    $issues=$null
    $tree=[Management.Automation.Language.Parser]::ParseInput($text,[ref]$null,[ref]$issues)
    if($issues){throw 'Fixture parse error'}
    return $tree
}
$allow=@('Join-Path','Split-Path','Out-Null','Compare-Object','Select-Object','ForEach-Object','Where-Object',
    'Write-Output','Write-Warning','Write-Host','ConvertFrom-Json','ConvertTo-Json','Add-Member','Start-Sleep',
    'Set-Content','Get-Content','New-Object','Group-Object','Sort-Object','Test-Path','New-Item','Remove-Item',
    'Microsoft.PowerShell.Management\Get-Item','Microsoft.PowerShell.Management\Test-Path')
foreach($case in 'firewall_rules','region_time_logic','location_logic','system_logic'){
    $legacy=git -C "$project/../clash-claude-network" show "7c99a69bdf232a357d02d8bcaee51021052a7dd4:scripts/test_$case.ps1"
    if($LASTEXITCODE){throw 'Frozen source unavailable'}
    $file=switch($case){firewall_rules{'Firewall'} region_time_logic{'Region'} location_logic{'System'} system_logic{'System'}}
    $functions=(Read-Tree (Get-Content "$source/$file.ps1" -Raw)).EndBlock.Statements
    $take=switch($file){
        'Firewall' {'^(Assert-Firewall(Values|Addresses|Available)|ConvertTo-Firewall(Ipv4Number|AddressSet|Program)|Assert-StrictFirewall|Test-BlockedSharedAccessRule)$'}
        'Region' {'^(?!Get-RegionRegistryValue$).+$'}
        'System' {'^(Save-LocationState|Disable-SystemLocation|Restore-SystemLocation)$'}
    }
    $selected=$functions | Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -match $take}
    $body=($legacy | Select-Object -Skip $(if($file -eq 'System'){9}else{3})) -join "`n"
    if($case -eq 'system_logic'){
        $fire=(Read-Tree (Get-Content "$source/Firewall.ps1" -Raw)).EndBlock.Statements
        $selected=@($functions+$fire|Where-Object {$_.Name -in @('ConvertTo-RuleNameList','ConvertTo-AdapterChangeList','Read-FirewallRuleJournal',
            'Get-Ipv6ValueChange','Set-RecordedIpv6Value','Restore-RecordedIpv6','Find-Adapter','Restore-Firewall','Disable-CurrentIpv6Bindings')})
        $body=@(
            $legacy[9..10]
            'function Read-Ipv6Value {return @{exists=($null -ne $script:registry);value=$script:registry}}'
            $legacy[11..87]
            $fire|Where-Object {$_.Name -in @('Restore-AdditionalOutboundRules','Disable-NonProjectOutboundRules')}|ForEach-Object {$_.Extent.Text}
            $legacy[93..113]
            # FIX-019. Preserve a one-element JSON array in PowerShell 7. Keep the original assertion.
            $legacy[114].Replace('ConvertFrom-Json','ConvertFrom-Json -NoEnumerate')
            $legacy[115..123]
            $functions|Where-Object {$_.Name -in @('Get-AdapterIpv6Binding','Get-AdapterIpv6Enabled','Set-AdapterIpv6Binding')}|ForEach-Object {$_.Extent.Text}
            $legacy[128..140]
            'Write-Output ("Offline system cases passed: "+$script:cases)'
        ) -join "`n"
    }
    $mock=(Read-Tree $body).EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst]}|ForEach-Object Name|Sort-Object -Unique
    # Rewrite every cmdlet mock and its calls. A missing mock cannot resolve to the real system cmdlet.
    $native=($selected|ForEach-Object {$_.Extent.Text}) -join "`n"
    foreach($command in $mock){
        $pattern='(?<![\\\w-])'+[regex]::Escape($command)+'(?![\w-])'
        $native=$native -replace $pattern,("Fixture-"+$command)
        $body=$body -replace $pattern,("Fixture-"+$command)
    }
    if($file -eq 'System'){$body=$body.Replace('Fixture-New-Item -ItemType Directory -Path $stateDir','New-Item -ItemType Directory -Path $stateDir')}
    $test='$ErrorActionPreference="Stop"'+"`n"+$native+"`n"+$body
    $tree=Read-Tree $test
    $known=$allow+$selected.Name+@($mock|ForEach-Object {"Fixture-$_"})
    if($case -eq 'system_logic'){$known+='Move-Item'}
    foreach($cmd in $tree.FindAll({param($e)$e -is [Management.Automation.Language.CommandAst]},$true)){
        if($cmd.GetCommandName() -notin $known){throw "Unmocked command $($cmd.GetCommandName())"}
    }
    if($case -eq 'location_logic'){
        $test+=@'

function Fixture-Get-Item {throw [UnauthorizedAccessException]::new()}
$denied=$false
try { Save-LocationState } catch [UnauthorizedAccessException] {$denied=$true}
if(!$denied -or [IO.File]::Exists($record)){throw 'Denied registry read must not become a missing value'}
Write-Output 'PASS FIX-020 location access denied'
'@
    }
    $path="$dir/tests/$case.ps1"
    [IO.File]::WriteAllText($path,$test)
    & $path
    "PASS frozen $case"
}
