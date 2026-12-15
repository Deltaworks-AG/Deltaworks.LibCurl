#Requires -Version 7.2
# Offline rehearsal in a temporary, unconnected Git repository.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$temp = Join-Path ([IO.Path]::GetTempPath()) "curl-test-$([guid]::NewGuid())"
New-Item -ItemType Directory "$temp/build" | Out-Null
Copy-Item "$PSScriptRoot/Update-Curl.ps1" "$temp/build/"
Push-Location $temp
try {
    function Invoke-TestGit {
        $result = git @args
        if ($LASTEXITCODE) { throw "Git failed ($args)" }
        $result
    }
    function New-TestCommit {
        Invoke-TestGit add --all
        Invoke-TestGit -c user.name=test -c user.email=test@example.invalid commit -qm fixture
        Invoke-TestGit rev-parse HEAD
    }
    $build = '8.20.0_2'
    $html = ''
    $pin = Get-Content "$root/build/upstream.json" -Raw | ConvertFrom-Json -AsHashtable
    $pin.build = '8.20.0_1'
    foreach ($rid in 'win-x64','win-arm64') {
        $name = "curl-$build-$($pin.targets[$rid].suffix)-mingw"
        $zip = [IO.Compression.ZipFile]::Open("$temp/$name.zip", 'Create')
        $entry = $zip.CreateEntry("$name/bin/libcurl-$($rid.Substring(4)).dll")
        $writer = [IO.StreamWriter]::new($entry.Open())
        $writer.Write("test $rid")
        $writer.Dispose()
        $zip.Dispose()
        $sha = (Get-FileHash "$name.zip").Hash.ToLowerInvariant()
        $html += '<a href="dl-{0}/{1}.zip.txt">sha256</a>: {2}<br>' -f $build,$name,$sha
    }
    function Invoke-WebRequest([uri]$Uri, [string]$OutFile) {
        if (!$OutFile) { return @{Content = $html} }
        Copy-Item -LiteralPath (Split-Path $Uri.AbsolutePath -Leaf) -Destination $OutFile -Force
    }

    $pin | ConvertTo-Json -Depth 5 | Set-Content build/upstream.json
    '<Project><PropertyGroup><NativeVersion>8.20.0.1</NativeVersion><HttpVersion>1.2.3</HttpVersion></PropertyGroup></Project>' | Set-Content Directory.Build.props
    Invoke-TestGit init -q
    $before = New-TestCommit
    $valid = $html
    $html = $html.Replace($sha, '0' * 64)
    try { ./build/Update-Curl.ps1; throw 'Accepted invalid checksum' }
    catch { if ($_.Exception.Message -notlike 'Wrong archive hash*') { throw } }
    if (Invoke-TestGit status --porcelain) { throw 'Invalid checksum changed tracked files' }
    $html = $valid
    ./build/Update-Curl.ps1
    $after = New-TestCommit
    ./build/Update-Curl.ps1 -CheckOnly
    ./build/Update-Curl.ps1
    if (Invoke-TestGit status --porcelain) { throw 'Second run changed files' }

    $pr = @{
        merged_at = '2026-01-01'; merge_commit_sha = $after; base = @{ref='main'}
        head = @{ref="codex/curl-$build"; repo=@{full_name='owner/repo'}}
        user = @{login='github-actions[bot]'}
    }
    function Get-TestTag {
        $json = ConvertTo-Json -InputObject @($pr) -Depth 6 -Compress
        & "$root/build/Get-ReleaseTag.ps1" -Before $before -After $after -Repository owner/repo -PullRequests $json
    }
    if ((Get-TestTag) -cne 'v1.2.4') { throw 'Expected one patch release' }
    $pr.head.repo.full_name = 'fork/repo'
    if (Get-TestTag) { throw 'Accepted fork' }
    $pr.head.repo.full_name = 'owner/repo'
    $pr.user.login = 'other'
    if (Get-TestTag) { throw 'Accepted unrelated PR' }
    $pr.user.login = 'github-actions[bot]'
    $pr.merged_at = $null
    if (Get-TestTag) { throw 'Accepted unmerged PR' }
    $pr.merged_at = '2026-01-01'
    'unexpected' | Set-Content extra.txt
    $after = New-TestCommit
    $pr.merge_commit_sha = $after
    try { Get-TestTag; throw 'Accepted extra files' }
    catch { if ($_.Exception.Message -notlike 'Expected only the two version files*') { throw } }
    Write-Host 'PASS curl update, hash rejection, idempotence, tag selection and merge restrictions'
} finally {
    Pop-Location
    Remove-Item -LiteralPath $temp -Recurse -Force
}
