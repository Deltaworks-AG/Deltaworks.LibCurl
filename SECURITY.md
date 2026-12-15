# Security

Please use the repository's private vulnerability reporting feature if enabled, or contact a maintainer privately. Do not include tokens, private keys, production data or credentials in public issues.

Report issues in curl itself using the [curl security process](https://curl.se/docs/security.html). For this distribution include the package version, Windows version, CPU architecture and a minimal reproduction using synthetic data.

The packaging script checks archive and DLL SHA-256 values before packaging. The build workflow verifies the packaged DLLs and tests both Windows architectures. Review upstream notices and the curl security advisories when updating dependencies.
