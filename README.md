# Deltaworks.LibCurl

[**Http on NuGet**](https://www.nuget.org/packages/Deltaworks.LibCurl.Http) · [**Native on NuGet**](https://www.nuget.org/packages/Deltaworks.LibCurl.Native) · [Releases](https://github.com/Deltaworks-AG/Deltaworks.LibCurl/releases) · [Build and test](https://github.com/Deltaworks-AG/Deltaworks.LibCurl/actions/workflows/build.yml)

Use HTTP/3 with `HttpClient` on Windows x64 and ARM64. For direct HTTPS connections, libcurl tries QUIC and can fall back to HTTP/2 or HTTP/1.1 over TCP when UDP is blocked. Reuse the client to keep connections available for later requests.

## Install

For .NET 10 and later, install **one package**. NuGet brings in the native runtime assets automatically.

```shell
dotnet add package Deltaworks.LibCurl.Http
```

```csharp
using Deltaworks.LibCurl.Http;

using var client = new HttpClient(new CurlHttpHandler());
using var response = await client.GetAsync("https://curl.se/");
response.EnsureSuccessStatusCode();

Console.WriteLine($"HTTP/{response.Version} {(int)response.StatusCode}");
```

The example makes a single call. In a service or desktop application, keep the client alive across calls. See the [runnable sample](https://github.com/Deltaworks-AG/Deltaworks.LibCurl/tree/main/samples/HelloCurl).

| Package | When to use it |
| --- | --- |
| [Deltaworks.LibCurl.Http](https://www.nuget.org/packages/Deltaworks.LibCurl.Http) | You use `HttpClient` and want an asynchronous HTTPS handler with connection pooling and cancellation. |
| [Deltaworks.LibCurl.Native](https://www.nuget.org/packages/Deltaworks.LibCurl.Native) | You already have a libcurl binding and need the Windows DLLs and redistribution notices. |

## What happens when QUIC is blocked?

On a new direct connection, libcurl can [race QUIC and TCP](https://curl.se/libcurl/c/CURLOPT_HTTP_VERSION.html). The winning connection carries the request. A later request may reuse an existing connection, so the negotiated version can vary. Inspect `response.Version` to see which protocol served the request.

If an established connection breaks, the current request can still fail. The handler does not automatically retry failed application requests. A missing response does not tell you whether the server processed a write.

## Configure the handler

Set options before sending the first request. Use a cancellation token or `HttpClient.Timeout` for an overall deadline.

| Option | Default | Behavior |
| --- | --- | --- |
| `EnableHttp3` | `true` | Set to `false` to negotiate HTTP/2 or HTTP/1.1 over TCP. |
| `Proxy` | `HttpClient.DefaultProxy` | HTTP and HTTPS proxies use TCP. Set to `null` for direct connections. |
| `CaFile` | `null` | Uses the Windows trust store by default. Supply an absolute PEM file path for a private CA. |
| `IdleTimeout` | Infinite | Limits time without header or body progress. |
| `MaxRequestBodyBytes` and `MaxResponseBodyBytes` | 128 MiB each | Limits total request bytes and decoded response bytes, including streamed transfers. |

### Stream uploads and downloads

`StreamContent` and `MultipartContent` (including `MultipartFormDataContent`) upload incrementally by default. For custom `HttpContent`, set `request.Options.Set(CurlHttpHandler.StreamRequest, true)`. Set it to `false` to buffer an upload before sending. Keep the upload source open until the request completes.

Responses are buffered by default. For incremental reads, opt in and use `ResponseHeadersRead`. Dispose the response even if you stop reading early. Pass a cancellation token when reading, since the client timeout ends at the headers in this mode.

```csharp
using var request = new HttpRequestMessage(HttpMethod.Get, url);
request.Options.Set(CurlHttpHandler.RequestIdleTimeout, TimeSpan.FromMinutes(2));
request.Options.Set(CurlHttpHandler.StreamResponse, true);
using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
response.EnsureSuccessStatusCode();
await response.Content.CopyToAsync(destination, cancellationToken);
```

The idle override applies only to this request. Set it to `Timeout.InfiniteTimeSpan` to disable idle detection. A slow reader can pause the download without holding up unrelated transfers. A stream can fail after the headers arrive, so finish reading before treating a download as complete. Increase the byte limits explicitly for transfers above 128 MiB.

### Compatibility and limits

- The handler supports asynchronous HTTPS requests.
- For non-exact requests the handler controls protocol negotiation. Exact requests support HTTP/1.1 and direct HTTP/3.
- Plain HTTP, credentials in URLs, synchronous sends, automatic redirects, cookie storage, client certificates and proxy authentication are unsupported.
- The bundled LibreSSL build verifies the peer certificate and hostname. Inspect `CurlHttpHandler.NativeVersion` for the loaded library and its features. Avoid combining packages that supply different copies of `libcurl.dll`.

## Build and test

Use a QUIC-capable Windows host, PowerShell 7.2+, the latest stable .NET SDK (11 or newer) and the ASP.NET Core runtimes for .NET 10 and the current SDK.

```powershell
./build/Test-Packages.ps1
dotnet run --project samples/HelloCurl -- https://curl.se/
```

The build targets .NET 10 and the current stable SDK's framework. CI tests both on Windows x64 and ARM64 using the same NuGet files. Tests cover HTTP/3, silently dropped UDP, HTTP/2, HTTP/1.1, cancellation and connection reuse. The loopback test certificate is scoped to the test client.

## Distribution and updates

Deltaworks AG independently packages unmodified binaries from the [curl project's Windows builds](https://curl.se/windows/). The build verifies the downloaded archives and DLLs against [pinned SHA-256 hashes](https://github.com/Deltaworks-AG/Deltaworks.LibCurl/blob/main/build/upstream.json). A daily check opens a pull request for new Windows builds. Merging the update triggers tests on both architectures followed by [publication to NuGet and GitHub](https://github.com/Deltaworks-AG/Deltaworks.LibCurl/blob/main/CONTRIBUTING.md#publishing).

Deltaworks code is [MIT licensed](https://github.com/Deltaworks-AG/Deltaworks.LibCurl/blob/main/LICENSE). Native components retain their own licenses. Include the generated [redistribution notices](https://github.com/Deltaworks-AG/Deltaworks.LibCurl/tree/main/src/Native) with your application.
