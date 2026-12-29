#Requires -Version 7.2
param([switch]$NoRestore,[switch]$TestsOnly,[switch]$Live,[string]$ReleasePublicKey,[switch]$KeepWork,[switch]$RequireCredentialCheck)
$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$local=Join-Path $PWD '.local'
$env:DOTNET_CLI_HOME=Join-Path $local 'sdk'
$env:NUGET_PACKAGES=Join-Path $local 'packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='1'
$env:DOTNET_NOLOGO='1'
function Clear-DirectoryChildren([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        Get-ChildItem -LiteralPath $Path -Force | Remove-Item -Recurse -Force
    }
}
if (!$KeepWork) {
    Clear-DirectoryChildren (Join-Path $local 'builds')
    Clear-DirectoryChildren (Join-Path $local 'tests')
}
$work=Join-Path $local ('builds/'+[guid]::NewGuid().ToString('N'))
$pub=Join-Path $work 'publish'
$stage=Join-Path $work 'portable'
$test=Join-Path $work '中文 路径'
$release=Join-Path $local 'releases'
$buildOptions=@('-p:NetworkManagerLive=false','-p:ContinuousIntegrationBuild=true','-p:Deterministic=true')
$env:NM_EXPECT_LIVE='0'
if ($Live) {
    if (!$NoRestore) { throw 'Live builds require pre-restored dependencies and -NoRestore' }
    $pubKey=(Resolve-Path -LiteralPath $ReleasePublicKey -ErrorAction Stop).Path
    $bytes=[IO.File]::ReadAllBytes($pubKey)
    $key=[Security.Cryptography.ECDsa]::Create()
    try {
        $used=0
        $key.ImportSubjectPublicKeyInfo($bytes,[ref]$used)
        if ($used -ne $bytes.Length -or $key.ExportParameters($false).Curve.Oid.Value -ne '1.2.840.10045.3.1.7') { throw 'Expected P-256 SPKI public key' }
    } finally { $key.Dispose() }
    $keyHash=(Get-FileHash -LiteralPath $pubKey).Hash
    $buildOptions=@('-p:NetworkManagerLive=true',"-p:ReleasePublicKey=$pubKey",'-p:ContinuousIntegrationBuild=true','-p:Deterministic=true')
    $env:NM_EXPECT_LIVE='1'
} else { $release=Join-Path $release 'preview' }
$null=New-Item -ItemType Directory -Path $stage,$release -Force
function Confirm-BuildStep {
    if ($LASTEXITCODE -ne 0) { throw "Build step failed ($LASTEXITCODE)" }
}
function Invoke-PackageCheck([string]$mode, [int]$expected=0) {
    $proc=Start-Process -FilePath $file -ArgumentList $mode -WindowStyle Hidden -PassThru
    if (!$proc.WaitForExit(60000)) { throw "Timeout: $mode" }
    if ($proc.ExitCode -ne $expected) { throw "$mode failed with $($proc.ExitCode)" }
}
& ./tests/CheckProject.ps1
if (!$NoRestore) {
    dotnet restore NetworkManager.slnx --source https://api.nuget.org/v3/index.json
    Confirm-BuildStep
}
dotnet build NetworkManager.slnx -c Release --no-restore @buildOptions
Confirm-BuildStep
& .\tests\NativeChecks.ps1 | Tee-Object -FilePath (Join-Path $work 'native.log')
& .\tests\bin\Release\net10.0-windows\win-x64\Checks.exe --credential-fixture | Tee-Object -FilePath (Join-Path $work 'credential.log')
$credentialCode = $LASTEXITCODE
if ($credentialCode -ne 0 -and $credentialCode -ne 77) { throw 'Credential regression failed' }
if ($credentialCode -eq 77) { Write-Warning 'DPAPI unavailable. Credential integration remains unverified.' }
function Confirm-CredentialCoverage {
    if ($credentialCode -eq 77 -and $RequireCredentialCheck) { throw 'Required Windows DPAPI integration unavailable' }
}
& .\tests\bin\Release\net10.0-windows\win-x64\Checks.exe | Tee-Object -FilePath (Join-Path $work 'core.log')
Confirm-BuildStep
if ($TestsOnly) { Confirm-CredentialCoverage; Write-Output "Test evidence $work"; return }
dotnet publish src/Desktop/Desktop.csproj -c Release --no-restore -o $pub @buildOptions
Confirm-BuildStep
$props=([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup
$runtime=$props.RuntimeFrameworkVersion
$base="NetworkManager-$($props.Version)-win-x64"
if (!$Live) { $base+='-preview' }
$coreXml=[xml](Get-Content 'src/Core/Core.csproj' -Raw)
$bcVersion=$coreXml.SelectSingleNode("//PackageReference[@Include='BouncyCastle.Cryptography']").Version
if ([string]::IsNullOrWhiteSpace($bcVersion)) { throw 'Missing BouncyCastle.Cryptography version in src/Core/Core.csproj' }
$files=[ordered]@{
    'NetworkManager.exe'=Join-Path $pub 'NetworkManager.exe'
    '使用说明.txt'=$(if ($Live) { 'packaging/portable-live.txt' } else { 'packaging/portable.txt' })
    'LICENSE.txt'='LICENSE'
    'Runtime/YamlDotNet-LICENSE.txt'='packaging/YamlDotNet-LICENSE.txt'
    'Runtime/BouncyCastle-LICENSE.md'=Join-Path $env:NUGET_PACKAGES "bouncycastle.cryptography/$bcVersion/LICENSE.md"
    'Runtime/Script-LICENSE.txt'='packaging/Script-LICENSE.txt'
    'Runtime/LICENSE.txt'=Join-Path $env:NUGET_PACKAGES "microsoft.netcore.app.runtime.win-x64\$runtime\LICENSE.TXT"
    'Runtime/THIRD-PARTY-NOTICES.txt'=Join-Path $env:NUGET_PACKAGES "microsoft.netcore.app.runtime.win-x64\$runtime\THIRD-PARTY-NOTICES.TXT"
    'Runtime/Desktop-LICENSE.txt'=Join-Path $env:NUGET_PACKAGES "microsoft.windowsdesktop.app.runtime.win-x64\$runtime\LICENSE"
}
$null=New-Item -ItemType Directory -Path (Join-Path $stage 'Runtime')
$manifest=foreach ($item in $files.GetEnumerator()) {
    $dest=Join-Path $stage $item.Key
    Copy-Item -LiteralPath $item.Value -Destination $dest
    "$((Get-FileHash -LiteralPath $dest).Hash)  $($item.Key)"
}
$manifest | Set-Content (Join-Path $stage 'SHA256SUMS.txt') -Encoding utf8
$archive=Join-Path $work "$base.zip"
$fixedZipTime=[DateTimeOffset]::new(2026,1,1,0,0,0,[TimeSpan]::Zero)
$zipEntries=[string[]](@($files.Keys) + 'SHA256SUMS.txt')
[Array]::Sort($zipEntries,[StringComparer]::Ordinal)
$zip=[IO.Compression.ZipFile]::Open($archive,[IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($entryName in $zipEntries) {
        $entry=$zip.CreateEntry($entryName.Replace('\','/'),[IO.Compression.CompressionLevel]::Fastest)
        $entry.LastWriteTime=$fixedZipTime
        $src=[IO.File]::OpenRead((Join-Path $stage $entryName))
        try {
            $dst=$entry.Open()
            try { $src.CopyTo($dst) } finally { $dst.Dispose() }
        } finally { $src.Dispose() }
    }
} finally { $zip.Dispose() }
[IO.Compression.ZipFile]::ExtractToDirectory($archive,$test)
$relative=@(Get-ChildItem -LiteralPath $test -Recurse -Force -File | ForEach-Object {
    [IO.Path]::GetRelativePath($test,$_.FullName).Replace('\','/')
})
if (Compare-Object -ReferenceObject (@($files.Keys) + 'SHA256SUMS.txt') -DifferenceObject $relative) { throw 'Unexpected package contents' }
foreach ($key in $files.Keys) {
    if ((Get-FileHash -LiteralPath (Join-Path $test $key)).Hash -ne (Get-FileHash -LiteralPath (Join-Path $stage $key)).Hash) { throw 'File hash mismatch' }
}
$file=Join-Path $test 'NetworkManager.exe'
$env:DOTNET_ROOT=Join-Path $work 'empty-runtime'
$env:DOTNET_ROOT_X64=$env:DOTNET_ROOT
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR=Join-Path $work 'bundle'
$timer=[Diagnostics.Stopwatch]::StartNew()
Invoke-PackageCheck '--self-check'
$cold=$timer.ElapsedMilliseconds
$timer.Restart()
Invoke-PackageCheck '--self-check'
$warm=$timer.ElapsedMilliseconds
# Verify the actual binary before any preview-only negative command tests.
$self=Get-Content (Join-Path $test '.local/self-check.json') -Raw | ConvertFrom-Json
if (!$self.Passed -or $self.Live -isnot [bool] -or $self.Live -ne $Live.IsPresent) { throw 'Incorrect build mode' }
if ($Live) {
    if ($self.ReleaseKeyHash -ne $keyHash) { throw 'Embedded key mismatch' }
    Invoke-PackageCheck '--installed-health'
    # Modify only the extracted fixture, never the staged files or the release archive.
    $sample=Join-Path $test 'LICENSE.txt'
    try {
        [IO.File]::AppendAllText($sample, 'offline-mismatch')
        Invoke-PackageCheck '--installed-health' 1
    } finally {
        Copy-Item -LiteralPath (Join-Path $stage 'LICENSE.txt') -Destination $sample -Force
    }
    Invoke-PackageCheck '--installed-health'
} else {
    Invoke-PackageCheck '--apply' 2
    Invoke-PackageCheck '--restore' 2
    Invoke-PackageCheck '--scheduled-rules' 2
    Invoke-PackageCheck '--silent-update' 2
    Invoke-PackageCheck '--audit' 2
    Invoke-PackageCheck '--drill-recover' 2
    foreach($arg in '--snapshot','--supplement','--reconfigure','--update','--verify','--settings-recover','--update-recover','--bypass') {
        Invoke-PackageCheck $arg 2
    }
}
Invoke-PackageCheck '--window-check'
$result=Get-Content (Join-Path $test '.local/self-check.json') -Raw | ConvertFrom-Json
if (!$result.Passed -or $result.Indexed -ne 149 -or !(Test-Path (Join-Path $test '.local/window.png'))) { throw 'Window test failed' }
if ($Live) {
    $reply=('0' | & $file --menu | Out-String)
    if ($LASTEXITCODE -ne 0 -or $reply -notmatch '完整配置' -or $reply -match '未开放') { throw 'Live menu check failed' }
} else {
    $reply=(@('1','2','3','4','5','99','0') | & $file --menu | Out-String)
    if ([regex]::Matches($reply,'未执行').Count -ne 5 -or $reply -notmatch '无效选择') { throw 'Menu check failed' }
}
$bundle=(Get-ChildItem $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR -Recurse -File | Measure-Object Length -Sum).Sum
$payload=(Get-ChildItem $stage -Recurse -File | Measure-Object Length -Sum).Sum
$stats=[ordered]@{
    InstalledHealth=$(if ($Live) { 'passed, modified file rejected' } else { 'not applicable' })
    CredentialCheck=$(if ($credentialCode -eq 0) { 'passed' } else { 'unavailable' })
    Live=$self.Live; ReleaseKeyHash=$self.ReleaseKeyHash; Version=$props.Version; ExeBytes=(Get-Item $file).Length; ZipBytes=(Get-Item $archive).Length
    PayloadBytes=$payload; NativeCacheBytes=$bundle; FirstCheckMs=$cold; RepeatCheckMs=$warm
    PackageFiles=$relative.Count; WindowCheck=$result.Passed; Build=$work
}
$stats | ConvertTo-Json | Set-Content (Join-Path $work 'report.json')
Confirm-CredentialCoverage
# Keep existing release bundles, signatures and user files when verifying a new build.
if (Test-Path -LiteralPath (Join-Path $release "$base.zip.sig")) {
    throw "Signed archive already exists. Retaining original release. Verified build is in $work"
}
Copy-Item -LiteralPath $archive -Destination $release
"$((Get-FileHash $archive).Hash)  $base.zip" | Set-Content (Join-Path $release "$base.zip.sha256") -Encoding ascii
Copy-Item -LiteralPath (Join-Path $test '.local/window.png') -Destination (Join-Path $release "$base.preview.png")
Copy-Item -LiteralPath (Join-Path $work 'report.json') -Destination (Join-Path $release "$base.report.json")
if (!$KeepWork) {
    Remove-Item -LiteralPath $work -Recurse -Force
    Clear-DirectoryChildren (Join-Path $local 'tests')
}
$stats | ConvertTo-Json
