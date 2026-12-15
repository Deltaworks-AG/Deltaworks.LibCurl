#Requires -Version 7.2
[CmdletBinding()]
param([switch] $UseExistingPackages)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Push-Location $root
$previous = $env:NUGET_PACKAGES
try {
    # A fresh cache ensures the tests exercise this build even when the version has not changed.
    $env:NUGET_PACKAGES = Join-Path $root "artifacts/test-cache/$([guid]::NewGuid().ToString('N'))"
    $feed = Join-Path $root 'artifacts/feed'
    New-Item -ItemType Directory -Path $feed -Force | Out-Null
    $props = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup
    $targets = dotnet msbuild src/Http/Deltaworks.LibCurl.Http.csproj -getProperty:TargetFrameworks
    if ($LASTEXITCODE) { throw 'Cannot determine target frameworks' }
    $frameworks = $targets.Trim().Split(';')
    if ($frameworks.Count -ne 2 -or $frameworks[0] -ne 'net10.0' -or $frameworks[1] -notmatch '^net\d+\.0$' -or $frameworks[1] -eq $frameworks[0]) {
        throw "Expected .NET 10 and the current stable framework. Got $targets"
    }
    $pin = Get-Content build/upstream.json -Raw | ConvertFrom-Json -AsHashtable
    if (!$UseExistingPackages) {
        & ./build/Get-Native.ps1
        foreach ($project in 'Native','Http') {
            dotnet pack "src/$project" -c Release -o $feed -p:ContinuousIntegrationBuild=true -p:NuGetAudit=false
            if ($LASTEXITCODE) { throw "$project pack failed" }
        }
    }
    $expected = @("Deltaworks.LibCurl.Native.$($props.NativeVersion).nupkg", "Deltaworks.LibCurl.Http.$($props.HttpVersion).nupkg")
    $actual = @(Get-ChildItem $feed -File -Filter '*.nupkg' -Name)
    if (!$actual.Count -or (Compare-Object $expected $actual)) { throw 'Unexpected feed contents. Start with an empty artifacts/feed directory.' }
    foreach ($package in $expected) {
        $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $feed $package))
        try {
            if (!$zip.GetEntry('README.md')) { throw 'Missing README' }
            if ($zip.Entries.FullName -match '\.(exe|pfx|pem|config|key)$') { throw 'Unexpected package asset' }
            if ($package -like '*.Http.*') {
                foreach ($framework in $frameworks) {
                    if (!$zip.GetEntry("lib/$framework/Deltaworks.LibCurl.Http.dll")) { throw "Missing $framework handler" }
                }
            }
            if ($package -like '*.Native.*') {
                if (!$zip.GetEntry('LICENSES.txt')) { throw 'Missing license file' }
                foreach ($rid in 'win-x64','win-arm64') {
                    $entry = $zip.GetEntry("runtimes/$rid/native/libcurl.dll")
                    if (!$entry) { throw "Missing DLL for $rid" }
                    $stream = $entry.Open()
                    try { $digest = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
                    finally { $stream.Dispose() }
                    if ($digest -ne $pin.targets[$rid].library) { throw "Wrong library for $rid" }
                }
            }
        } finally { $zip.Dispose() }
    }

    foreach ($framework in $frameworks) {
        Write-Host "Testing the package on $framework"
        dotnet run -c Release --project tests/Loopback --framework $framework -p:NuGetAudit=false
        if ($LASTEXITCODE) { throw "Loopback checks failed on $framework" }
    }
    foreach ($rid in 'win-x64','win-arm64') {
        $output = Join-Path $root "artifacts/sample/$rid"
        dotnet publish samples/HelloCurl -c Release --runtime $rid --self-contained false -o $output -p:NuGetAudit=false
        if ($LASTEXITCODE) { throw "Sample publish failed for $rid" }
        if ((Get-FileHash "$output/libcurl.dll").Hash -ne $pin.targets[$rid].library) { throw "Invalid $rid publish" }
        if (!(Test-Path "$output/licenses/Deltaworks.LibCurl.Native/LICENSES.txt")) { throw 'Missing notices' }
        if ($rid -eq "win-$([Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture)") {
            dotnet "$output/HelloCurl.dll"
            if ($LASTEXITCODE) { throw 'Published sample failed' }
        }
    }
} finally {
    $env:NUGET_PACKAGES = $previous
    Pop-Location
}
