# Contributing

Please include a focused regression test for transport changes. Run `./build/Test-Packages.ps1` on a Windows machine with QUIC support. Keep tests on loopback and use synthetic headers and payloads.

For native upgrades, review [upstream advisories](https://curl.se/docs/security.html) and the [Windows release](https://curl.se/windows/). Verify both ZIP hashes independently, calculate SHA-256 for the two DLLs, and update `build/upstream.json`. Set NativeVersion in Directory.Build.props to the upstream version with the Windows build counter as a fourth component. Review all third-party licenses and the exact source links in the generated package. Use an empty artifacts/feed directory for a new version.

Review changes on both architectures before a release. Native package versions follow the Windows build. The HTTP package has its own semantic version and depends on the minimum native package version it supports. Keep release credentials out of pull request jobs.

## Publishing

A maintainer authorizes a stable release by pushing a tag such as `v1.0.0` at a reviewed commit on main. The tag must match HttpVersion. The publish workflow repeats the checks and publishes the same tested packages using the GitHub `release` environment and NuGet Trusted Publishing. It then creates a GitHub release. Ordinary pushes and scheduled checks never publish.

The workflow uses the triggering GitHub username as the NuGet profile name. If they differ, set the GitHub variable `NUGET_USER` to the policy creator's NuGet profile name. The NuGet.org policy must trust `Deltaworks-AG/Deltaworks.LibCurl`, workflow `publish.yml`, environment `release`, and cover `Deltaworks.LibCurl.*`. Keep tag creation and environment access restricted to maintainers.
