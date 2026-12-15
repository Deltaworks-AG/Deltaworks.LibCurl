# Deltaworks.LibCurl

Use upstream libcurl with .NET `HttpClient` for buffered HTTPS requests on Windows x64 and ARM64. The handler can try HTTP/3 over QUIC and fall back to TCP when UDP is blocked. It runs in process. The package contains no browser or command-line executable.

This independent distribution is maintained by Deltaworks AG. The [curl project](https://curl.se/windows/) provides the original Windows binaries.

## Quick start

```shell
dotnet add package Deltaworks.LibCurl.Http
```

```csharp
using Deltaworks.LibCurl.Http;

using var client = new HttpClient(new CurlHttpHandler { EnableHttp3 = true });
using var response = await client.GetAsync("https://curl.se/");
Console.WriteLine($"HTTP/{response.Version} {(int)response.StatusCode}");
```

Reuse the client across requests. Each handler owns a libcurl multi handle and its connection cache. The negotiated protocol depends on the server, proxy, network and connections available for reuse.

| Package | Purpose |
| --- | --- |
| [Deltaworks.LibCurl.Http](https://www.nuget.org/packages/Deltaworks.LibCurl.Http) | Async handler for .NET 10. Includes the native package transitively. |
| [Deltaworks.LibCurl.Native](https://www.nuget.org/packages/Deltaworks.LibCurl.Native) | Native `libcurl.dll` assets and redistribution notices for Windows x64 and ARM64. |

## Behavior and limits

- Use asynchronous HTTPS requests. Requests with URI credentials, plain HTTP, synchronous sends, browser profiles, cookie storage, automatic redirects, proxy authentication and client certificates are unsupported.
- Direct requests use libcurl's [HTTP/3 connection race](https://curl.se/libcurl/c/CURLOPT_HTTP_VERSION.html) by default. Set `EnableHttp3 = false` to negotiate HTTP/2 or HTTP/1.1. The handler controls negotiation for non-exact requests. Exact requests support HTTP/1.1 and direct HTTP/3 only.
- The handler uses `HttpClient.DefaultProxy` by default. For an HTTP or HTTPS proxy it uses TCP. Set `Proxy = null` only when direct connections are intended.
- TLS verifies the peer and hostname using the Windows trust store via libcurl's native CA option. `CaFile` accepts a fully qualified PEM file for a private CA. TLS is handled by the bundled LibreSSL build.
- Both request and response bodies are buffered. Each limit defaults to 128 MiB. Adjust `MaxRequestBodyBytes` and `MaxResponseBodyBytes` before use. The response limit applies after automatic decompression. `ResponseHeadersRead` does not enable streaming.
- Use cancellation tokens and `HttpClient.Timeout` for deadlines. The optional `IdleTimeout` limits periods without body or header progress and defaults to infinite. A failed established connection can still interrupt a call. The handler adds no application-level retries. A missing response does not establish whether the server processed a write.
- Inspect `CurlHttpHandler.NativeVersion` for native build information. Avoid combining packages that ship different copies of `libcurl.dll`.

## Build and test

On a QUIC-capable Windows host with the .NET 10 SDK or later, .NET 10 ASP.NET Core runtime and PowerShell 7.2+, run:

```powershell
./build/Test-Packages.ps1
dotnet run --project samples/HelloCurl -- https://curl.se/
```

The script verifies both upstream archives and extracted DLLs, builds NuGet packages into `artifacts/feed`, installs them into a fresh cache, exercises loopback HTTPS and checks framework-dependent publish output for both architectures. The test certificate is scoped to the test client. No machine trust-store changes are required.

## Licenses

Deltaworks code is [MIT licensed](LICENSE). Native components retain their own licenses. Keep the generated redistribution notices with distributed applications. See the [native package documentation](src/Native/README.md) and [pinned upstream hashes](build/upstream.json).
