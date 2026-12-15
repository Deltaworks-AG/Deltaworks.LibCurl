# Deltaworks.LibCurl.Native

Windows runtime assets from the [curl project's official builds](https://curl.se/windows/), packaged independently by Deltaworks AG. Both win-x64 and win-arm64 ship with HTTP/3, HTTP/2 and TLS enabled. The unmodified DLL for each architecture is named `libcurl.dll`. There is no executable, managed API or download at application startup.

For .NET HttpClient use [Deltaworks.LibCurl.Http](https://github.com/Deltaworks-AG/Deltaworks.LibCurl) instead. It depends on this package.

Use a modern SDK-style project with PackageReference. For native interop resolve `libcurl` through the .NET runtime. Avoid other packages that ship a DLL of the same name. Windows C long is 32 bits on both supported platforms.

The package contains the upstream build manifest, pinned SHA-256 checksums and redistribution notices. Keep the generated `licenses/Deltaworks.LibCurl.Native/LICENSES.txt` with your distribution. See that file for component licenses and corresponding source links.
