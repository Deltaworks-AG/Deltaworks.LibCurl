#Requires -Version 7.2
[CmdletBinding()]
param([switch]$CheckOnly)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path $PSScriptRoot
$pinPath = Join-Path $PSScriptRoot 'upstream.json'
$propsPath = Join-Path $root 'Directory.Build.props'
$pin = Get-Content $pinPath -Raw | ConvertFrom-Json -AsHashtable
$props = Get-Content $propsPath -Raw
$versions = ([xml]$props).Project.PropertyGroup

function Get-CurlRelease([string]$html) {
    # Require matching links and SHA-256 values for both official Windows builds.
    $pattern = 'href="(?:https://curl\.se/windows/)?dl-(?<build>\d+\.\d+\.\d+_[1-9]\d*)/curl-\k<build>-(?<arch>win64a?)-mingw\.zip\.txt">sha256</a>:\s*(?<sha>[0-9a-f]{64})\b'
    $links = [regex]::Matches($html, $pattern)
    $hashes = @{}
    foreach ($link in $links) {
        $build = $link.Groups['build'].Value
        if ($build -ne $links[0].Groups['build'].Value) { throw 'Ambiguous Windows build' }
        $hashes.Add($link.Groups['arch'].Value, $link.Groups['sha'].Value)
    }
    if ($hashes.Count -ne 2) { throw 'Missing Windows archive checksums' }
    return @{ build = $build; hashes = $hashes }
}

function Get-CurlLibraryHash($archive, $name, $rid) {
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $path = "$name/bin/libcurl-$($rid.Substring(4)).dll"
        $entries = @($zip.Entries | Where-Object FullName -ceq $path)
        if ($entries.Count -ne 1) { throw "Expected one $path" }
        $stream = $entries[0].Open()
        try { return (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash.ToLowerInvariant() }
        finally { $stream.Dispose() }
    } finally { $zip.Dispose() }
}

$current = $pin.build
if ($current.Replace('_','.') -ne $versions.NativeVersion) { throw 'Inconsistent native version' }
$release = Get-CurlRelease (Invoke-WebRequest 'https://curl.se/windows/').Content
$build = $release.build
$native = $build.Replace('_','.')
if ([version]$native -lt [version]$versions.NativeVersion) { throw 'Refusing a downgrade' }
$changed = $build -ne $current
$http = [version]$versions.HttpVersion
$next = "$($http.Major).$($http.Minor).$($http.Build + 1)"

foreach ($rid in 'win-x64','win-arm64') {
    $target = $pin.targets[$rid]
    $hash = $release.hashes[$target.suffix]
    if (!$hash) { throw "Unknown target $rid" }
    if (!$changed -and $target.archive -ne $hash) { throw "Upstream hash changed for pinned $rid" }
    if (!$changed -and !$CheckOnly) { continue }

    $name = "curl-$build-$($target.suffix)-mingw"
    $url = "https://curl.se/windows/dl-$build/$name.zip"
    $tmp = [IO.Path]::GetTempFileName()
    try {
        Invoke-WebRequest $url -OutFile $tmp
        if ((Get-FileHash -LiteralPath $tmp -Algorithm SHA256).Hash -ne $hash) { throw "Wrong archive hash for $rid" }
        $dll = Get-CurlLibraryHash $tmp $name $rid
    } finally { Remove-Item -LiteralPath $tmp }
    if (!$changed -and $target.library -ne $dll) { throw "Wrong library hash for $rid" }
    $target.archive = $hash
    $target.library = $dll
    Write-Host "Verified $url and libcurl.dll ($dll)"
}

if (!$changed) { Write-Host "Already on curl $current"; return }
Write-Host "curl $current -> $build, Native $native, Http $next"
if ($CheckOnly) { return }
$pin.build = $build
$props = $props.Replace("<NativeVersion>$($versions.NativeVersion)</NativeVersion>", "<NativeVersion>$native</NativeVersion>")
$props = $props.Replace("<HttpVersion>$http</HttpVersion>", "<HttpVersion>$next</HttpVersion>")
$props | Set-Content -LiteralPath $propsPath -NoNewline -Encoding utf8
$pin | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $pinPath -Encoding utf8
