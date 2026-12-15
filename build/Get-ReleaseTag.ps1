#Requires -Version 7.2
# Emit a release tag only for the exact two-file update merged by a maintainer.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Before,
    [Parameter(Mandatory)][string]$After,
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$PullRequests
)
$ErrorActionPreference = 'Stop'
if ($Before -notmatch '^[0-9a-f]{40}$' -or $After -notmatch '^[0-9a-f]{40}$') { throw 'Invalid commit' }

$pulls = @($PullRequests | ConvertFrom-Json | Where-Object {
    $_.merged_at -and $_.merge_commit_sha -eq $After -and $_.base.ref -ceq 'main' -and
    $_.head.repo.full_name -eq $Repository -and $_.user.login -eq 'github-actions[bot]' -and
    $_.head.ref -cmatch '^codex/curl-\d+\.\d+\.\d+_[1-9]\d*$'
})
if ($pulls.Count -eq 0) { Write-Host 'Not a merged curl update PR.'; return }
if ($pulls.Count -ne 1) { throw 'Ambiguous curl PR' }

$files = @(git diff --name-only --no-renames $Before $After)
if ($LASTEXITCODE -or $files.Count -ne 2 -or $files -cnotcontains 'build/upstream.json' -or
    $files -cnotcontains 'Directory.Build.props') { throw 'Expected only the two version files' }
function Read-FileAt($sha, $path) {
    $lines = git show "$($sha):$path"
    if ($LASTEXITCODE) { throw "Cannot read $path" }
    $lines -join [Environment]::NewLine
}
$old = Read-FileAt $Before 'Directory.Build.props'
$new = Read-FileAt $After 'Directory.Build.props'
$props = ([xml]$old).Project.PropertyGroup
$http = [version]$props.HttpVersion
$next = "$($http.Major).$($http.Minor).$($http.Build + 1)"
$pin = (Read-FileAt $After 'build/upstream.json') | ConvertFrom-Json
if ($pulls[0].head.ref -cne "codex/curl-$($pin.build)") { throw 'Unexpected curl branch' }
$native = $pin.build.Replace('_','.')
if ([version]$native -le [version]$props.NativeVersion) { throw 'Expected a newer curl build' }
$expected = $old.Replace("<NativeVersion>$($props.NativeVersion)</NativeVersion>", "<NativeVersion>$native</NativeVersion>")
$expected = $expected.Replace("<HttpVersion>$http</HttpVersion>", "<HttpVersion>$next</HttpVersion>")
if ($new -cne $expected) { throw 'Unexpected project changes or stale package versions' }
"v$next"
