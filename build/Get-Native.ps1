#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path $PSScriptRoot
$cache = Join-Path $root 'artifacts/cache'
$out = Join-Path $root 'artifacts/native'
$pin = Get-Content "$PSScriptRoot/upstream.json" -Raw | ConvertFrom-Json -AsHashtable
$build = $pin.build
$version = ([xml](Get-Content "$root/Directory.Build.props" -Raw)).Project.PropertyGroup.NativeVersion
if ($build.Replace('_','.') -ne $version) { throw "NativeVersion must match $build" }

function Assert-Sha256($path, $expected) {
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $expected) {
        throw "SHA-256 mismatch for $path"
    }
}

New-Item -ItemType Directory -Path $cache, $out -Force | Out-Null
foreach ($rid in 'win-x64','win-arm64') {
    $target = $pin.targets[$rid]
    $name = "curl-$build-$($target.suffix)-mingw"
    $zip = "$cache/$name.zip"
    if (!(Test-Path -LiteralPath $zip)) {
        Invoke-WebRequest "https://curl.se/windows/dl-$build/$name.zip" -OutFile $zip
    }
    Assert-Sha256 $zip $target.archive
    $temp = Join-Path $cache ([guid]::NewGuid().ToString('N'))
    Expand-Archive -LiteralPath $zip -DestinationPath $temp
    $src = "$temp/$name"
    $dll = "$src/bin/libcurl-$($rid.Substring(4)).dll"
    Assert-Sha256 $dll $target.library
    New-Item -ItemType Directory -Path "$out/$rid" -Force | Out-Null
    Copy-Item -LiteralPath $dll -Destination "$out/$rid/libcurl.dll" -Force

    $manifest = Get-Content "$src/BUILD-MANIFEST.txt" -Raw
    $components = Get-ChildItem "$src/dep" -Directory | Where-Object Name -ne 'trurl' | Sort-Object Name
    $notices = @(
        "curl for Windows $build (https://curl.se/windows/)"
        'This product includes software developed by the OpenSSL Project for use in the OpenSSL Toolkit. (http://www.openssl.org/)'
        'This product includes cryptographic software written by Eric Young (eay@cryptsoft.com).'
        'This product includes software written by Tim Hudson (tjh@cryptsoft.com).'
        'The Public Suffix List is available in source form under the Mozilla Public License 2.0 at the psl URL below.'
        $manifest
        (Get-Content "$src/COPYING.txt" -Raw)
    )
    foreach ($component in $components) {
        $files = @(Get-ChildItem $component.FullName -File | Where-Object Name -Match '^(COPYING|LICEN[CS]E|NOTICE)')
        if (!$files.Count) { throw "Check licensing for $($component.Name)" }
        $notices += "----- $($component.Name) -----"
        foreach ($file in $files) { $notices += Get-Content -LiteralPath $file.FullName -Raw }
    }
    $text = ($notices -join [Environment]::NewLine)
    if ($rid -eq 'win-x64') {
        $first = $text
        $text | Set-Content "$out/LICENSES.txt" -Encoding utf8
        Copy-Item "$src/BUILD-MANIFEST.txt" $out -Force
    } elseif ($text -cne $first) { throw 'Check architecture-specific source and license changes.' }
    Write-Host "Verified upstream $build for $rid"
}
