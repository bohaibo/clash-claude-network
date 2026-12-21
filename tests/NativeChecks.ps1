# Load only pure functions and readback auditors. No system mutation functions are available.
$ErrorActionPreference='Stop'
$native=Join-Path $PSScriptRoot '../src/Core/Integration/Native'
$allowed=@('Get-Ipv6ValueChange','Assert-FirewallValues','ConvertTo-FirewallIpv4Number','ConvertTo-FirewallAddressSet',
    'Assert-FirewallAddresses','ConvertTo-FirewallProgram','Assert-FirewallAvailable',
    'Test-BlockedSharedAccessRule','Assert-StrictFirewall','Assert-UnmanagedFirewall','Find-Adapter','Get-AdapterIpv6Binding','Get-AdapterIpv6Enabled')
foreach($file in Get-ChildItem -LiteralPath $native -Filter '*.ps1'){
    $tokens=$null
    $errors=$null
    $tree=[System.Management.Automation.Language.Parser]::ParseFile($file.FullName,[ref]$tokens,[ref]$errors)
    if($errors.Count){throw 'Native adapter syntax'}
    foreach($statement in $tree.EndBlock.Statements){
        if($statement -isnot [System.Management.Automation.Language.FunctionDefinitionAst]){throw 'Unexpected executable statement'}
        if($statement.Name -in $allowed){. ([scriptblock]::Create($statement.Extent.Text))}
    }
}
function Get-Service {param($Name) foreach($entry in $Name){[pscustomobject]@{Name=$entry;Status=$health}}}
function Get-NetFirewallProfile {param($PolicyStore) $profiles}
function Get-NetAdapter {param([switch]$IncludeHidden) $cards}
function Get-NetAdapterBinding {param([switch]$IncludeHidden,[switch]$AllBindings,$ComponentID) $bindings}
function Get-CimInstance {param($ClassName,$Filter) foreach($path in $images){[pscustomobject]@{ExecutablePath=$path}}}
function Get-NetFirewallRule {param($PolicyStore) $stores[$PolicyStore]}
function Get-NetFirewallApplicationFilter {process{$_}}
function Get-NetFirewallInterfaceFilter {process{$_}}
function Get-NetFirewallInterfaceTypeFilter {process{$_}}
function Get-NetFirewallPortFilter {process{$_}}
function Get-NetFirewallServiceFilter {process{$_}}
function Get-NetFirewallSecurityFilter {process{$_}}
function Get-NetFirewallAddressFilter {process{$_}}
$fixture=$PSCommandPath
function Initialize-Fixture {
    $script:health='Running'
    $script:images=@($fixture)
    $script:profiles=@('Domain','Private','Public' | ForEach-Object {
        [pscustomobject]@{Name=$_;Enabled=$true;DefaultOutboundAction='Block';AllowLocalFirewallRules='True'}
    })
    $script:cards=@([pscustomobject]@{Name='Meta';Status='Up';InterfaceGuid='v1'})
    $script:stores=@{}
    foreach($key in 'PersistentStore','ActiveStore'){
        $script:stores[$key]=@(foreach($role in 'Core','TUN','LAN','DHCP','SharedAccess-Block'){
            $r=[pscustomobject]@{
                Name="CCN-Portable-$role";DisplayName="Claude network $role outbound";Direction='Outbound'
                Action='Allow';Profile='Any';Enabled=$true;Program='Any';InterfaceAlias='Any';InterfaceType='Any'
                LocalAddress='Any';RemoteAddress='Any';Service='Any';LocalPort='Any';RemotePort='Any';Protocol='Any'
                OverrideBlockRules=$false;Package='Any';Authentication='NotRequired';Encryption='NotRequired'
                LocalUser='Any';RemoteUser='Any';RemoteMachine='Any';PolicyStoreSourceType='Local'
            }
            switch($role){
                Core {$r.Program=$fixture}
                TUN {$r.InterfaceAlias='Meta'}
                LAN {$r.RemoteAddress=@('10.0.0.0/255.0.0.0','100.64.0.0/10','127.0.0.0/8','169.254.0.0/16','172.16.0.0/12','192.168.0.0/16','224.0.0.0/4')}
                DHCP {$r.Program=Join-Path $env:SystemRoot 'System32\svchost.exe';$r.Service='Dhcp';$r.LocalPort='68';$r.RemotePort='67';$r.Protocol='UDP'}
                SharedAccess-Block {$r.Service='SharedAccess';$r.Action='Block'}
            }
            $r
        })
    }
}
Initialize-Fixture
Assert-StrictFirewall $fixture
$count=1
foreach($change in @(
    {$profiles[0].AllowLocalFirewallRules='False'},{$profiles[1].Enabled=$false},
    {$profiles[2].DefaultOutboundAction='Allow'},{$script:health='Stopped'},{$script:images+=@($fixture)},
    {$cards[0].Status='Down'},{$script:cards+=$cards[0]},{$script:images=@('C:\fixture\other.exe')},
    {$stores.ActiveStore[0].Program='Any'},{$stores.PersistentStore[1].InterfaceAlias='Any'},
    {$stores.ActiveStore[2].RemoteAddress+=@('1.2.3.4')},{$stores.PersistentStore[2].RemoteAddress=@('10.0.0.0/255.0.255.0')},
    {$stores.ActiveStore[3].Service='Any'},{$stores.ActiveStore[3].Protocol='TCP'},{$stores.ActiveStore[3].RemotePort='68'},
    {$stores.PersistentStore[3].LocalPort='Any'},{$stores.ActiveStore[4].OverrideBlockRules=$true},
    {$stores.ActiveStore[4].Service='Any'},{$stores.ActiveStore[4].Authentication='Required'},
    {$stores.ActiveStore[4].Package='Restricted'},{$stores.ActiveStore[4].LocalUser='Narrow'},
    {$stores.ActiveStore[4].InterfaceType='Narrow'},{$stores.PersistentStore=@()},
    {$stores.ActiveStore+=[pscustomobject]@{Name='Foreign';PolicyStoreSourceType='Dynamic';Enabled=$true;Direction='Outbound';Action='Allow'}},
    {$stores.PersistentStore+=[pscustomobject]@{Name='Foreign';PolicyStoreSourceType='Local';Enabled=$true;Direction='Outbound';Action='Allow'}}
)){
    Initialize-Fixture
    & $change
    $failed=$false
    try{Assert-StrictFirewall $fixture}catch{$failed=$true}
    if(!$failed){throw "Mutation accepted $change"}
    $count++
}
Assert-StrictFirewall $fixture -AllowAdditionalLocalRules
$count++
Initialize-Fixture
$cards+=@([pscustomobject]@{Name='Ethernet* 1';InterfaceGuid='x1'},[pscustomobject]@{Name='Ethernet 1';InterfaceGuid='x2'})
$bindings=@([pscustomobject]@{Name='Ethernet* 1';Enabled=$false},[pscustomobject]@{Name='Ethernet 1';Enabled=$true})
if((Get-AdapterIpv6Enabled $cards[1]) -ne $false -or (Get-AdapterIpv6Enabled $cards[2]) -ne $true){throw 'Wildcard match'}
if($null -ne (Find-Adapter 'unknown' 'Ethernet 1' '')){throw 'Rebuilt adapter'}
$count+=2
foreach($case in 'managed','empty','external','inbound'){
    Initialize-Fixture
    if($case -ne 'managed'){
        $localRule=[pscustomobject]@{Name='Example';Enabled=$true;Direction='Inbound';Action='Allow';PolicyStoreSourceType='Local'}
        $stores.PersistentStore=@($localRule)
        $stores.ActiveStore=@($localRule)
        if($case -eq 'empty'){$stores.ActiveStore=@()}
        if($case -eq 'external'){$localRule.Direction='Outbound';$localRule.PolicyStoreSourceType='GroupPolicy'}
    }
    $refused=$false
    try{Assert-UnmanagedFirewall}catch{$refused=$true}
    if($refused -ne ($case -ne 'inbound')){throw "Preflight $case"}
    $count++
}
$absent=@{exists=$false}
$zero=@{exists=$true;value=0}
$blocked=@{exists=$true;value=255}
if((Get-Ipv6ValueChange $absent $blocked) -ne 'remove'){throw 'S11 remove'}
if((Get-Ipv6ValueChange $absent $absent) -ne 'keep'){throw 'S11 absent'}
if((Get-Ipv6ValueChange $zero $absent) -ne 'write'){throw 'S11 zero'}
if((Get-Ipv6ValueChange $zero $blocked) -ne 'write'){throw 'S11 mismatch'}
if((Get-Ipv6ValueChange $zero $zero) -ne 'keep'){throw 'S11 exact'}
$invalid=$false
try{Get-Ipv6ValueChange $absent @{} | Out-Null}catch{$invalid=$true}
if(!$invalid){throw 'S11 unknown'}
$count+=6
'PASS S11 IPv6 global value transitions'
"$count native adapter checks passed."
