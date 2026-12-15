# Contributing

Please include a focused regression test for transport changes. Run `./build/Test-Packages.ps1` on a Windows machine with QUIC support. Keep tests on loopback and use synthetic headers and payloads. Use an empty `artifacts/feed` for a new version.

## Updating curl

[Check upstream curl](https://github.com/Deltaworks-AG/Deltaworks.LibCurl/actions/workflows/check-upstream.yml) runs daily at 06:17 UTC and on demand from main. It compares both [official Windows ZIP checksums](https://curl.se/windows/), hashes each DLL without loading it, and opens one PR per newer build. The PR changes only `build/upstream.json` and `Directory.Build.props`. Native versions include the Windows build number as the fourth component. The HTTP package gets a patch increment and depends on that native version.

Review the hashes, [advisories](https://curl.se/docs/security.html), generated license notices, source links and CI results. GitHub may ask a maintainer to approve the PR test run. Close the PR to skip a version. Reopen it to reconsider. If an intervening release changes the versions, refresh the branch from main and regenerate the changes before merging.

To check upstream locally without writing files, run `./build/Update-Curl.ps1 -CheckOnly`. Run `./build/Test-CurlUpdate.ps1` for an offline rehearsal of checksum validation, version selection and release restrictions.

## Publishing

Merging a generated curl PR into main authorizes a release. The workflow checks the merged PR, changed files and version increments, builds both packages, and tests the same artifacts on Windows x64 and ARM64. After success, it tags the tested merge commit, pushes Native and Http through NuGet Trusted Publishing and creates the GitHub release. Re-run failed jobs on the original run if publishing was interrupted. Existing tags are never moved.

For a manual release, push a stable tag matching `HttpVersion` (for example `v1.0.1`) at a reviewed commit on main. The workflow reuses a native version already published on NuGet.org. Ordinary merges, Dependabot updates and the scheduled check alone do not publish packages.

Allow GitHub Actions to create pull requests in the repository settings. The updater uses the built-in token and never approves PRs. Keep tag creation, merges and the `release` environment restricted to maintainers. The NuGet.org policy must trust `Deltaworks-AG/Deltaworks.LibCurl`, workflow `publish.yml`, environment `release`, and cover `Deltaworks.LibCurl.*`. Set the repository variable `NUGET_USER` to the policy creator's NuGet profile name if it differs from the merging GitHub user.
