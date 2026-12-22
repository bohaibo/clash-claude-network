# Internal functions loaded only by the Windows worker. No automatic execution.
function Write-AtomicUtf8File([string]$Path,[string]$Content,[switch]$Replace) {
  if($Replace -and (Test-Path -LiteralPath $Path) -and ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw '拒绝覆盖符号链接。'}
  $temporary=$Path+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
  $bytes=[Text.UTF8Encoding]::new($false).GetBytes($Content)
  try{
    $stream=[IO.File]::Open($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
    if($Replace){Move-Item -LiteralPath $temporary -Destination $Path -Force -ErrorAction Stop}
    else{[IO.File]::Move($temporary,$Path)}
  }finally{
    if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue}
  }
}
function Get-ProjectFirewallRules {
 param([string]$PolicyStore='PersistentStore')
 return @(Get-NetFirewallRule -PolicyStore $PolicyStore -ErrorAction Stop | Where-Object {$_.Name -like ($prefix+'*') -or $_.DisplayName -like ($displayPrefix+'*')})
}
# Adapter identity helpers. Never resolve an adapter by Name through a cmdlet that
# accepts wildcards: Windows names virtual adapters "Local Area Connection* 1",
# so -Name matching silently hits the wrong adapter or nothing at all.
function Get-AdapterIpv6Binding($adapter) {
  # Name is only compared literally after enumerating ALL bindings. Never pass
  # a virtual adapter name containing '*' to a wildcard-taking Name parameter.
  if($adapter.InterfaceGuid){
    $current=@(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object {[string]$_.InterfaceGuid -eq [string]$adapter.InterfaceGuid})
    if($current.Count -ne 1){return $null};$adapter=$current[0]
  }
  try{$all=@(Get-NetAdapterBinding -IncludeHidden -AllBindings -ComponentID ms_tcpip6 -ErrorAction Stop)}
  catch{if("$($_.FullyQualifiedErrorId)" -like 'CmdletizationQuery_NotFound*'){return $null};throw}
  $binding=@($all | Where-Object {[string]$_.Name -ceq [string]$adapter.Name})
  if($binding.Count -gt 1){throw '同一网卡存在多条 IPv6 绑定，无法安全处理。'}
  if($binding.Count){return $binding[0]};return $null
}
function Get-AdapterIpv6Enabled($adapter) {
  $binding=Get-AdapterIpv6Binding $adapter
  if($null -ne $binding){return [bool]$binding.Enabled}
  return $null
}
function Set-AdapterIpv6Binding($adapter,[bool]$enabled) {
  $binding=Get-AdapterIpv6Binding $adapter
  if($null -eq $binding){throw '该网卡的 IPv6 绑定不存在，无法更改。'}
  # Mutate the binding instance, not a wildcard adapter name.
  if($enabled){$binding | Enable-NetAdapterBinding -Confirm:$false -ErrorAction Stop}
  else{$binding | Disable-NetAdapterBinding -Confirm:$false -ErrorAction Stop}
}
function Find-Adapter([string]$Guid,[string]$Name,[string]$Description) {
  $all=@(Get-NetAdapter -IncludeHidden -ErrorAction Stop)
  if($Guid){$hit=@($all | Where-Object {[string]$_.InterfaceGuid -eq $Guid});if($hit.Count -eq 1){return $hit[0]};return $null}
  if($Description){$hit=@($all | Where-Object {[string]$_.InterfaceDescription -ceq $Description});if($hit.Count -eq 1){return $hit[0]}}
  if($Name){$hit=@($all | Where-Object {[string]$_.Name -ceq $Name});if($hit.Count -eq 1){return $hit[0]}}
  return $null
}
function Repair-Tcpip6Service {
  # If the Tcpip6 driver is set to Manual/Disabled, no IPv6 interface exists at all,
  # so per-adapter binding changes have no visible effect. Restore system start (1).
  $key='HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6'
  $current=(Get-ItemProperty -LiteralPath $key -Name Start -ErrorAction SilentlyContinue).Start
  if($null -eq $current){return $false}
  if([int]$current -le 2){return $false}
  New-ItemProperty -LiteralPath $key -Name Start -PropertyType DWord -Value 1 -Force | Out-Null
  return $true
}
function Restore-Firewall($saved) {
  $all=@(Get-NetFirewallRule -PolicyStore PersistentStore -ErrorAction Stop)
  $currentProject=@($all | Where-Object {$_.Name -like 'CCN-Portable-*' -or $_.DisplayName -like 'Claude network *'})
  $original=@($saved.projectFirewallRules | Where-Object {$null -ne $_})
  if(!$saved.PSObject.Properties['projectFirewallRules']){
    # Legacy manual snapshots did not save fingerprints; preserve recorded IDs.
    $original=@($saved.enabledOutboundRules | Where-Object {$_ -like 'CCN-Portable-*' -or $_ -like 'Claude network *'} | ForEach-Object {[pscustomobject]@{name=[string]$_;enabled='True'}})
  }
  foreach($entry in $original){
    $rule=@($currentProject | Where-Object {$_.Name -eq $entry.name})
    if($rule.Count -ne 1){throw '该快照原有的项目防火墙规则已缺失，不能把删除后的状态当作恢复成功。'}
    if($entry.fingerprint -and (Get-ProjectFirewallState $rule[0]).fingerprint -ine $entry.fingerprint){throw '项目防火墙规则内容与该快照不一致，请检查后重试恢复。'}
  }
  foreach($firewallProfile in $saved.firewallProfiles){Set-NetFirewallProfile -Name $firewallProfile.Name -DefaultOutboundAction ([int]$firewallProfile.DefaultOutboundAction) -ErrorAction Stop}
  $remove=@($currentProject | Where-Object {$_.Name -notin @($original.name)})
  if($remove.Count){$remove | Remove-NetFirewallRule -ErrorAction Stop}
  $restore=@($all | Where-Object {$_.Name -in $saved.enabledOutboundRules -and $_.Name -notin $remove.Name -and $_.Direction.ToString() -eq 'Outbound' -and $_.Action.ToString() -eq 'Allow'})
  if($restore.Count){$restore | Enable-NetFirewallRule -ErrorAction Stop}
  foreach($entry in $original){
    $rule=@($currentProject | Where-Object {$_.Name -eq $entry.name})
    if($entry.enabled -eq 'True'){$rule | Enable-NetFirewallRule -ErrorAction Stop}else{$rule | Disable-NetFirewallRule -ErrorAction Stop}
  }
  Restore-AdditionalOutboundRules $stateDir
}
function Disable-CurrentIpv6Bindings([object[]]$Targets) {
  if(!$PSBoundParameters.ContainsKey('Targets')){$Targets=@(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object {(Get-AdapterIpv6Enabled $_) -eq $true})}
  $journal=Join-Path $stateDir 'disabled-by-apply.json'
  $records=@()
  if(Test-Path -LiteralPath $journal){$records=Get-Content -LiteralPath $journal -Raw -Encoding UTF8 | ConvertFrom-Json}
  $records=@(ConvertTo-AdapterChangeList $records)
  foreach($adapter in $targets){
    $guid=[string]$adapter.InterfaceGuid
    $known=@($records | Where-Object {if($guid){$_.guid -eq $guid}else{!$_.guid -and $_.name -ceq [string]$adapter.Name -and $_.description -ceq [string]$adapter.InterfaceDescription}})
    if(!$known.Count){
      $records+=@{name=[string]$adapter.Name;guid=[string]$adapter.InterfaceGuid;description=[string]$adapter.InterfaceDescription}
    }
  }
  # Write ahead and accumulate; repeated runs must retain all recovery records.
  Write-AtomicUtf8File $journal (ConvertTo-Json -InputObject @($records) -Depth 3) -Replace
  foreach($adapter in $targets){Set-AdapterIpv6Binding $adapter $false}
  $checked=@(Get-NetAdapter -IncludeHidden -ErrorAction Stop)
  $remaining=@($checked | Where-Object {(Get-AdapterIpv6Enabled $_) -eq $true})
  if($remaining.Count){throw '仍有网卡的 IPv6 绑定启用（可能在扫描期间新增），配置未完成；请重试配置或补充配置。'}
  Write-Host ('  已复查 '+$checked.Count+' 块适配器，本次关闭 '+$targets.Count+' 块的 IPv6；其余原本关闭或没有 IPv6 绑定。')
}
function Get-Ipv6ValueChange($expected,$observed) {
  if($expected.exists -isnot [bool] -or $observed.exists -isnot [bool]){throw 'IPv6 记录缺少明确状态'}
  if(!$expected.exists){
    if($observed.exists){return 'remove'}
    return 'keep'
  }
  if($null -eq $expected.value){throw 'IPv6 记录缺少原始值'}
  if(!$observed.exists -or [int]$observed.value -ne [int]$expected.value){return 'write'}
  return 'keep'
}
function Read-Ipv6Value([string]$path) {
  $key=Get-Item -LiteralPath $path -ErrorAction Stop
  if($key.GetValueNames() -notcontains 'DisabledComponents'){return @{exists=$false;value=$null}}
  if($key.GetValueKind('DisabledComponents').ToString() -ne 'DWord'){throw 'IPv6 全局值类型不符'}
  $value=$key.GetValue('DisabledComponents',$null)
  if($null -eq $value){throw '读取 IPv6 全局值失败'}
  return @{exists=$true;value=[int]$value}
}
function Set-RecordedIpv6Value([string]$path,$expected) {
  $action=Get-Ipv6ValueChange $expected (Read-Ipv6Value $path)
  if($action -eq 'write'){
    New-ItemProperty -LiteralPath $path -Name DisabledComponents -PropertyType DWord -Value ([int]$expected.value) -Force -ErrorAction Stop | Out-Null
  }elseif($action -eq 'remove'){
    Remove-ItemProperty -LiteralPath $path -Name DisabledComponents -ErrorAction Stop
  }
  if((Get-Ipv6ValueChange $expected (Read-Ipv6Value $path)) -ne 'keep'){throw 'IPv6 全局值还原后读回不符'}
}
function Restore-RecordedIpv6($saved,[string]$directory) {
  $key='HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters'
  # Restore exactly what was recorded; repair is a separate explicit action.
  Set-RecordedIpv6Value $key $saved.ipv6
  $failed=New-Object System.Collections.Generic.List[string]
  $records=@();$journal=Join-Path $directory 'disabled-by-apply.json'
  if(Test-Path -LiteralPath $journal){$records=Get-Content -LiteralPath $journal -Raw -Encoding UTF8 | ConvertFrom-Json}
  $records=@(ConvertTo-AdapterChangeList $records)
  foreach($record in $records){
    if(!$record){continue}
    $adapter=Find-Adapter ([string]$record.guid) ([string]$record.name) ([string]$record.description)
    if(!$adapter){Write-Warning ('记录中的网卡已不存在：'+$record.name);continue}
    try{Set-AdapterIpv6Binding $adapter $true;if((Get-AdapterIpv6Enabled $adapter) -ne $true){throw 'Binding unchanged'}}catch{$failed.Add([string]$record.name)}
  }
  # Baseline values take precedence, including intentional Disabled states.
  foreach($binding in @($saved.bindings)){
    if(!$binding -or $null -eq $binding.enabled){continue}
    $adapter=Find-Adapter ([string]$binding.guid) ([string]$binding.name) ([string]$binding.description)
    if(!$adapter){Write-Warning ('快照中的网卡已不存在：'+$binding.name);continue}
    try{Set-AdapterIpv6Binding $adapter ([bool]$binding.enabled);if((Get-AdapterIpv6Enabled $adapter) -ne [bool]$binding.enabled){throw 'Binding unchanged'}}catch{$failed.Add([string]$binding.name)}
  }
  if($failed.Count){throw ('部分网卡的 IPv6 还原失败：'+($failed -join '、')+'。恢复未完成，请检查后重试。')}
  Write-Host '  IPv6 已按快照及补充记录逐块处理；原本关闭的绑定保持关闭。'
}
# Keep location recovery additive so an older pinned system.json is never rewritten.
function Save-LocationState {
  $record=Join-Path $stateDir 'location.json'
  if(Test-Path -LiteralPath $record){return}
  try{$key=Get-Item -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors' -ErrorAction Stop}
  catch [System.Management.Automation.ItemNotFoundException]{$key=$null}
  $exists=$null -ne $key -and 'DisableLocation' -in @($key.GetValueNames())
  $entry=[ordered]@{exists=$exists;kind=$null;value=$null}
  if($exists){
    $entry.kind=$key.GetValueKind('DisableLocation').ToString()
    if($entry.kind -ne 'DWord'){throw '定位策略类型异常，未修改定位设置。'}
    $entry.value=$key.GetValue('DisableLocation')
    if($null -eq $entry.value){throw '定位策略在读取期间发生变化，未写入恢复记录。'}
  }
  Write-AtomicUtf8File $record ($entry | ConvertTo-Json)
}
function Disable-SystemLocation {
  Save-LocationState
  $key='HKLM:\SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors'
  New-Item -Path $key -Force | Out-Null
  New-ItemProperty -LiteralPath $key -Name DisableLocation -PropertyType DWord -Value 1 -Force | Out-Null
  if((Get-ItemProperty -LiteralPath $key -Name DisableLocation).DisableLocation -ne 1){throw '系统定位关闭策略写入验证失败。'}
}
function Restore-SystemLocation {
  $record=Join-Path $stateDir 'location.json'
  if(!(Test-Path -LiteralPath $record)){
    Write-Warning '该恢复点没有定位记录；未改动系统定位设置。'
    return
  }
  $entry=Get-Content -LiteralPath $record -Raw -Encoding UTF8 | ConvertFrom-Json
  if($entry.exists -isnot [bool]){throw '定位恢复记录无效。'}
  $key='HKLM:\SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors'
  if($entry.exists){
    if($entry.kind -ne 'DWord' -or $null -eq $entry.value){throw '定位恢复记录类型无效。'}
    New-Item -Path $key -Force | Out-Null
    New-ItemProperty -LiteralPath $key -Name DisableLocation -PropertyType DWord -Value $entry.value -Force | Out-Null
    if((Get-ItemProperty -LiteralPath $key -Name DisableLocation).DisableLocation -ne $entry.value){throw '定位策略恢复验证失败。'}
  }else{
    if(Test-Path -LiteralPath $key -ErrorAction Stop){
      $before=Get-ItemProperty -LiteralPath $key -ErrorAction Stop
      if($null -ne $before -and $null -ne $before.PSObject.Properties['DisableLocation']){
        Remove-ItemProperty -LiteralPath $key -Name DisableLocation -ErrorAction Stop
      }
      $after=Get-ItemProperty -LiteralPath $key -ErrorAction Stop
      if($null -ne $after -and $null -ne $after.PSObject.Properties['DisableLocation']){throw '定位策略移除失败。'}
    }
  }
}
function Invoke-IntegrationStep {
param([Parameter(Mandatory)][ValidateSet('Preflight','SupplementCheck','ReapplyCheck','Snapshot','Manual','System','Firewall','Audit','Supplement','Location','RegionTime','ServiceStartup','Ipv6','LegacyRegion','Languages','Environment','Proxy','WinHttp','Rollback','Repair','Recheck','Incremental','VerifyFirewall','VerifyFirewallWait')][string]$Action,
      [string]$stateDir,[string]$coreProgram,[string]$regionCode,[string]$cultureName,[string]$timeZoneId)
$ErrorActionPreference='Stop'
$prefix='CCN-Portable-'
$displayPrefix='Claude network '
$plan=@{core_program=$coreProgram}
$file=Join-Path $stateDir 'system.json'
if($Action -eq 'Incremental'){Save-RegionTimeState $stateDir;Save-LocationState;return}
if($Action -in 'VerifyFirewall','VerifyFirewallWait'){
  Assert-StrictFirewall $coreProgram -WaitForTun:($Action -eq 'VerifyFirewallWait')
  if((Get-Service clash_verge_service).Status -ne 'Running'){throw '核心服务异常'}
  return
}
if($Action -in 'Preflight','SupplementCheck','ReapplyCheck'){
  $null=Assert-FirewallAvailable
  if((Get-Service clash_verge_service).Status -ne 'Running'){throw '核心服务未启动'}
  $core=@(Get-CimInstance Win32_Process -Filter "Name = 'verge-mihomo.exe'")
  if($core.Count -ne 1 -or $core[0].ExecutablePath -ine $coreProgram -or !(Test-Path -LiteralPath $coreProgram -PathType Leaf)){throw '核心身份无法确认'}
  if(@(Get-NetAdapter -ErrorAction Stop | Where-Object {$_.Name -ceq 'Meta'}).Count -gt 1){throw 'Meta 网卡不唯一'}
  if($Action -eq 'SupplementCheck'){
    Assert-StrictFirewall $coreProgram -AllowAdditionalLocalRules
  }elseif($Action -eq 'ReapplyCheck' -and (@(Get-ProjectFirewallRules 'PersistentStore').Count -or @(Get-ProjectFirewallRules 'ActiveStore').Count)){
    Assert-StrictFirewall $coreProgram -AllowAdditionalLocalRules
  }else{
    Assert-UnmanagedFirewall
  }
  return
}
if($Action -in 'Snapshot','Manual'){
  if(Test-Path -LiteralPath $file){throw '禁止覆盖恢复点'}
  $kind=$Action
  Save-RegionTimeState $stateDir
  Save-LocationState
  if($kind -ne 'manual' -and @(Get-ProjectFirewallRules).Count){throw '发现本项目残留的防火墙规则，但没有原始基线。请改为「保存当前快照」，不要新建自动快照。'}
  $ipKey='HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters'
  $ipValue=Read-Ipv6Value $ipKey
  $proxyKey='HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
  $proxy=[ordered]@{}
  foreach($name in @('ProxyEnable','ProxyServer','ProxyOverride','AutoConfigURL')) {
    $value=Get-ItemProperty -LiteralPath $proxyKey -Name $name -ErrorAction SilentlyContinue
    $proxy[$name]=@{exists=($null -ne $value);value=if($value){$value.$name}else{$null}}
  }
  $environment=[ordered]@{}
  foreach($scope in @('User','Machine')){
    $values=[ordered]@{};foreach($name in @('HTTP_PROXY','HTTPS_PROXY','ALL_PROXY','NO_PROXY')){$values[$name]=[Environment]::GetEnvironmentVariable($name,$scope)};$environment[$scope]=$values
  }
  $appFiles=[ordered]@{}
  $userRoot=[Environment]::GetFolderPath('UserProfile')
  if((Get-Item -LiteralPath $userRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw '用户目录不能是符号链接。'}
  foreach($relative in @('.gitconfig','.npmrc','.docker\config.json')){
    $path=Join-Path $userRoot $relative
    $parent=Split-Path -Parent $path
    if((Test-Path -LiteralPath $parent) -and ((Get-Item -LiteralPath $parent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw ('配置目录不能是符号链接：'+$relative)}
    $exists=Test-Path -LiteralPath $path
    if($exists -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw ('配置文件不能是符号链接：'+$relative)}
    $entry=@{path=$path;exists=$exists;copy=('app-'+($appFiles.Count)+'.original')}
    if($entry.exists){Copy-Item -LiteralPath $path -Destination (Join-Path $stateDir $entry.copy)};$appFiles[$relative]=$entry
  }
  $winhttpDump=(& (Join-Path ([Environment]::SystemDirectory) "netsh.exe") winhttp dump) -join "`r`n"
  if($LASTEXITCODE -ne 0){throw "WinHTTP 备份失败"}
  Write-AtomicUtf8File (Join-Path $stateDir 'winhttp.txt') $winhttpDump -Replace
  $firewallFile=Join-Path $stateDir 'firewall.wfw'
  if(Test-Path -LiteralPath $firewallFile){Remove-Item -LiteralPath $firewallFile -Force}
  & (Join-Path ([Environment]::SystemDirectory) "netsh.exe") advfirewall export $firewallFile | Out-Null
  if($LASTEXITCODE -ne 0){throw '防火墙导出失败，未改动任何系统设置。'}
  $systemJson=[ordered]@{timezone=(Get-TimeZone).Id;culture=(Get-Culture).Name;languages=@(Get-WinUserLanguageList);serviceStartupType=(Get-Service clash_verge_service).StartType.ToString();
    ipv6=$ipValue;
    bindings=@(Get-NetAdapter -IncludeHidden -ErrorAction Stop | ForEach-Object {
      $adapter=$_
      [ordered]@{name=[string]$adapter.Name;guid=[string]$adapter.InterfaceGuid;description=[string]$adapter.InterfaceDescription;enabled=(Get-AdapterIpv6Enabled $adapter)}});
    firewallProfiles=@(Get-NetFirewallProfile | Select-Object Name,DefaultOutboundAction);
    enabledOutboundRules=@(Get-EnabledOutboundAllowRules | Select-Object -ExpandProperty Name);
    projectFirewallRules=@(Get-ProjectFirewallRules | ForEach-Object {Get-ProjectFirewallState $_});
    proxy=$proxy;environment=$environment;appFiles=$appFiles} | ConvertTo-Json -Depth 12
  Write-AtomicUtf8File $file $systemJson
  return
}
if($Action -eq 'Repair'){
  # Standalone repair for machines restored by an older version of this script:
  # re-enable ms_tcpip6 on every adapter, drop the global IPv6 kill switch, and
  # make sure the Tcpip6 driver itself is allowed to load at boot.
  $serviceFixed=Repair-Tcpip6Service
  if($serviceFixed){Write-Warning 'Tcpip6 驱动被设为手动/禁用，已改回随系统启动。需要重启 Windows 后 IPv6 才会生效。'}
  Set-RecordedIpv6Value 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters' @{exists=$false}
  $failed=New-Object System.Collections.Generic.List[string]
  foreach($adapter in @(Get-NetAdapter -IncludeHidden -ErrorAction Stop)){
    if((Get-AdapterIpv6Enabled $adapter) -eq $false){
      try{Set-AdapterIpv6Binding $adapter $true}catch{$failed.Add("$($adapter.Name): $($_.Exception.Message)")}
    }
  }
  foreach($entry in $failed){Write-Warning "以下网卡无法重新启用 IPv6：$entry"}
  if($failed.Count){throw '仍有网卡的 IPv6 处于禁用状态，可能其 TCP/IPv6 组件已被移除；可能需要执行 netcfg -d 后重启。'}
  Write-Host '已重新启用所有网卡的 IPv6，重启 Windows 后生效。'
  return
}
$saved=Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
# Validate legacy journals before touching firewall, IPv6, language or proxies.
# In particular, a failed rollback must not change more state before discovering
# that its additional-rule journal is unreadable.
$null=@(Read-FirewallRuleJournal $stateDir)
$regionRecord=Join-Path $stateDir 'region-time.json'
if($Action -ne 'Rollback' -and (Test-Path -LiteralPath $regionRecord)){Assert-RegionTimeState (Get-Content -LiteralPath $regionRecord -Raw -Encoding UTF8 | ConvertFrom-Json)}
if($Action -eq 'Recheck'){Disable-CurrentIpv6Bindings;return}
if($Action -eq 'Audit'){
  Assert-StrictFirewall $coreProgram -WaitForTun
  if((Get-Service clash_verge_service).Status -ne 'Running'){throw '核心服务异常'}
  if(@(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object {(Get-AdapterIpv6Enabled $_) -eq $true}).Count){throw '检测到新的 IPv6 绑定'}
  if((Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters' -Name DisabledComponents).DisabledComponents -ne 255){throw 'IPv6 全局设置不符'}
  if((Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors' -Name DisableLocation).DisableLocation -ne 1){throw '定位策略不符'}
  if((Get-TimeZone).Id -ne $timeZoneId -or (Get-Culture).Name -ne $cultureName -or (Get-WinHomeLocation).GeoId -ne [Globalization.RegionInfo]::new($regionCode).GeoId){throw '区域或时区读回不符'}
  foreach($service in 'W32Time','tzautoupdate'){
    $current=Get-RegionServiceState $service
    if($current.running -or $current.start -ne 4){throw '自动时间状态不符'}
  }
  if((Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\W32Time\Parameters' -Name Type).Type -ne 'NoSync'){throw '校时模式不符'}
  return
}
if($Action -eq 'Supplement'){
  Assert-StrictFirewall -coreProgram ([string]$plan.core_program) -AllowAdditionalLocalRules
  $inbound=@(Get-NetFirewallRule -PolicyStore PersistentStore -ErrorAction Stop | Where-Object {$_.Direction.ToString() -eq 'Inbound'})
  Write-Host ('  已扫描 '+$inbound.Count+' 条本地入站规则；按现有策略保留，不批量禁用。')
  # Local rollback only undoes this run, leaving previous protection in place.
  $outbound=@(Get-EnabledOutboundAllowRules | Where-Object {$_.Name -notlike 'CCN-Portable-*' -and $_.DisplayName -notlike 'Claude network *'})
  $adapters=@(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object {(Get-AdapterIpv6Enabled $_) -eq $true})
  $regionTimeStarted=$false
  try{
    Disable-NonProjectOutboundRules $saved $stateDir -Targets $outbound
    Disable-CurrentIpv6Bindings -Targets $adapters
    Assert-StrictFirewall -coreProgram ([string]$plan.core_program)
    $regionTimeStarted=$true
    Set-SystemRegionTime $stateDir $RegionCode $CultureName $TimeZoneId
    Disable-SystemLocation
  }catch{
    $failure=$_
    if($regionTimeStarted){
      try{Restore-SystemRegionTime $stateDir}catch{Write-Warning '本次区域/时间回滚未完成，请使用菜单 2 恢复。'}
    }
    try{if($outbound.Count){$outbound | Enable-NetFirewallRule -ErrorAction Stop}}catch{Write-Warning '本次出站规则回滚未完成，请使用菜单 2 恢复。'}
    foreach($adapter in $adapters){
      try{Set-AdapterIpv6Binding $adapter $true}catch{Write-Warning '本次网卡回滚未完成，请使用菜单 2 恢复。'}
    }
    throw $failure
  }
  return
}
if($Action -eq 'Rollback'){Restore-Firewall $saved;return}
# Each call is one resumable step of SnapshotVault. The caller verifies the same sealed point before continuing.
if($Action -eq 'Location'){Restore-SystemLocation;return}
if($Action -eq 'RegionTime'){Restore-SystemRegionTime $stateDir;return}
if($Action -eq 'ServiceStartup'){
  Set-Service -Name clash_verge_service -StartupType $saved.serviceStartupType
  return
}
if($Action -eq "Ipv6"){Restore-RecordedIpv6 $saved $stateDir;return}
if($Action -eq "LegacyRegion"){
  if(!(Test-Path -LiteralPath $regionRecord)){Set-TimeZone -Id $saved.timezone;Set-Culture -CultureInfo $saved.culture}
  return
}
if($Action -eq "Languages"){
  # @(Get-WinUserLanguageList) is stored one level too deep in the snapshot
  # ([ [ {..}, {..} ] ]), so .LanguageTag used to return an array and
  # New-WinUserLanguageList -Language rejected it, aborting the whole restore.
    $savedLanguages=@($saved.languages)
    if($savedLanguages.Count -eq 1 -and $savedLanguages[0] -is [System.Array]){$savedLanguages=@($savedLanguages[0])}
    $savedLanguages=@($savedLanguages | Where-Object {$null -ne $_ -and $_ -isnot [System.Array]})
    if($savedLanguages.Count){
      $languages=New-WinUserLanguageList ([string]($savedLanguages[0].LanguageTag));$languages.Clear()
      foreach($entry in $savedLanguages){$item=(New-WinUserLanguageList ([string]($entry.LanguageTag)))[0];$item.InputMethodTips.Clear();foreach($tip in @($entry.InputMethodTips)){$item.InputMethodTips.Add([string]$tip)};$item.Spellchecking=[bool]$entry.Spellchecking;$item.Handwriting=[bool]$entry.Handwriting;$languages.Add($item)}
      Set-WinUserLanguageList -LanguageList $languages -Force
    }
  return
}
if($Action -eq 'Environment'){
  foreach($scope in @('User','Machine')){
    foreach($property in $saved.environment.$scope.PSObject.Properties){
      if($property.Name -notin @('HTTP_PROXY','HTTPS_PROXY','ALL_PROXY','NO_PROXY')){throw '未知代理环境字段'}
      [Environment]::SetEnvironmentVariable($property.Name,$property.Value,$scope)
    }
  }
  return
}
if($Action -eq 'Proxy'){
  $key='HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
  foreach($property in $saved.proxy.PSObject.Properties){
    if($property.Name -notin @('ProxyEnable','ProxyServer','ProxyOverride','AutoConfigURL')){throw '未知代理字段'}
    if($property.Value.exists){$kind=if($property.Name -eq 'ProxyEnable'){'DWord'}else{'String'};New-ItemProperty -LiteralPath $key -Name $property.Name -Value $property.Value.value -PropertyType $kind -Force | Out-Null}
    else {Remove-ItemProperty -LiteralPath $key -Name $property.Name -ErrorAction SilentlyContinue}
  }
  return
}
if($Action -eq "WinHttp"){
  # Set-Content -Encoding UTF8 writes a BOM, and netsh cannot parse "\ufeff" as
  # the first command, so exec failed on a dump this project itself produced.
  # Re-write a BOM-free copy before replaying it.
  $dumpFile=Join-Path $stateDir 'winhttp.txt'
  $dumpText=Get-Content -LiteralPath $dumpFile -Raw -Encoding UTF8
  $commands=@($dumpText -split '\r?\n' | ForEach-Object {$_.Trim()} | Where-Object {$_ -and !$_.StartsWith('#')})
  if($commands.Count -lt 3 -or $commands[0] -ine 'pushd winhttp' -or $commands[-1] -ine 'popd'){throw 'WinHTTP 恢复记录不完整'}
  foreach($command in $commands[1..($commands.Count-2)]){
    if($command -notmatch '^(?:reset proxy|set (?:proxy|advproxy|tracing|proxysettingperuser)(?: .*)?)$'){throw '未知 WinHTTP 命令'}
  }
  $execFile=Join-Path $stateDir 'winhttp.exec.txt'
  try{
    Write-AtomicUtf8File $execFile $dumpText -Replace
    & (Join-Path ([Environment]::SystemDirectory) "netsh.exe") exec $execFile | Out-Null
    if($LASTEXITCODE -ne 0){throw 'WinHTTP 还原失败，请查看保留的导出文件。'}
  }finally{
    if(Test-Path -LiteralPath $execFile){Remove-Item -LiteralPath $execFile -Force -ErrorAction SilentlyContinue}
  }
  return
}
if($Action -eq 'System'){
Set-SystemRegionTime $stateDir $RegionCode $CultureName $TimeZoneId
Disable-SystemLocation
# Applying does not create any browser/account identity or install Claude.
Set-Service -Name clash_verge_service -StartupType Automatic
New-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters' -Name DisabledComponents -PropertyType DWord -Value 255 -Force | Out-Null
# Record exactly which adapters this run disabled, so restore can re-enable them even
# when they are later renamed, rebuilt or re-plugged and no longer match the snapshot.
Disable-CurrentIpv6Bindings
foreach($scope in @('User','Machine','Process')){foreach($name in @('HTTP_PROXY','HTTPS_PROXY','ALL_PROXY','NO_PROXY')){[Environment]::SetEnvironmentVariable($name,$null,$scope)}}
$key='HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings';New-ItemProperty -LiteralPath $key -Name ProxyEnable -PropertyType DWord -Value 0 -Force | Out-Null
Remove-ItemProperty -LiteralPath $key -Name ProxyServer,AutoConfigURL -ErrorAction SilentlyContinue
& (Join-Path ([Environment]::SystemDirectory) "netsh.exe") winhttp reset proxy | Out-Null
if($LASTEXITCODE -ne 0){throw 'WinHTTP 代理重置失败。'}
  return
}
if($Action -ne 'Firewall'){throw '未知系统操作'}
$null=Assert-FirewallAvailable
if(@(Get-ProjectFirewallRules 'PersistentStore').Count -or @(Get-ProjectFirewallRules 'ActiveStore').Count){
  Assert-StrictFirewall $coreProgram -AllowAdditionalLocalRules
  $tun=Get-NetAdapter | Where-Object {$_.Name -eq 'Meta'}
  if(@($tun).Count -ne 1){throw '找不到 Meta TUN 网卡，或者存在多个同名网卡。改防火墙之前必须先确认实际网卡。'}
  Disable-NonProjectOutboundRules $saved $stateDir
  Set-NetFirewallProfile -Profile Domain,Private,Public -DefaultOutboundAction Block
  Assert-StrictFirewall $coreProgram -WaitForTun
  return
}
Assert-UnmanagedFirewall
$tun=Get-NetAdapter | Where-Object {$_.Name -eq 'Meta'}
if(@($tun).Count -ne 1){throw '找不到 Meta TUN 网卡，或者存在多个同名网卡。改防火墙之前必须先确认实际网卡。'}
Disable-NonProjectOutboundRules $saved $stateDir
New-NetFirewallRule -Name ($prefix+'SharedAccess-Block') -DisplayName 'Claude network SharedAccess-Block outbound' -Direction Outbound -Action Block -Service SharedAccess -Profile Any | Out-Null
New-NetFirewallRule -Name ($prefix+'Core') -DisplayName 'Claude network core outbound' -Direction Outbound -Action Allow -Program $plan.core_program -Profile Any | Out-Null
New-NetFirewallRule -Name ($prefix+'TUN') -DisplayName 'Claude network TUN outbound' -Direction Outbound -Action Allow -InterfaceAlias $tun.Name -Profile Any | Out-Null
New-NetFirewallRule -Name ($prefix+'LAN') -DisplayName 'Claude network LAN outbound' -Direction Outbound -Action Allow -RemoteAddress @('10.0.0.0/8','100.64.0.0/10','127.0.0.0/8','169.254.0.0/16','172.16.0.0/12','192.168.0.0/16','224.0.0.0/4') -Profile Any | Out-Null
New-NetFirewallRule -Name ($prefix+'DHCP') -DisplayName 'Claude network DHCP outbound' -Direction Outbound -Action Allow -Program "$env:SystemRoot\System32\svchost.exe" -Service Dhcp -Protocol UDP -LocalPort 68 -RemotePort 67 -Profile Any | Out-Null
Set-NetFirewallProfile -Profile Domain,Private,Public -DefaultOutboundAction Block
Assert-StrictFirewall $coreProgram -WaitForTun
}
