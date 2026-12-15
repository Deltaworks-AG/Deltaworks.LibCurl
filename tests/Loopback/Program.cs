using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Deltaworks.LibCurl.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;

if (!OperatingSystem.IsWindows() || !QuicListener.IsSupported)
    throw new PlatformNotSupportedException("Tests require Kestrel with QUIC on Windows.");
Console.WriteLine($"{RuntimeInformation.ProcessArchitecture} {CurlHttpHandler.NativeVersion}");
Check(File.Exists(Path.Join(AppContext.BaseDirectory, "licenses", "Deltaworks.LibCurl.Native", "LICENSES.txt")), "license propagation");

using var key = RSA.Create(2048);
var csr = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var san = new SubjectAlternativeNameBuilder();
san.AddIpAddress(IPAddress.Loopback);
csr.CertificateExtensions.Add(san.Build());
csr.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
using var leaf = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
using var cert = X509CertificateLoader.LoadPkcs12(leaf.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
var pem = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
try
{
    await File.WriteAllTextAsync(pem, cert.ExportCertificatePem());
    await Run(HttpProtocols.Http1AndHttp2AndHttp3, HttpVersion.Version30);
    await Run(HttpProtocols.Http1AndHttp2, HttpVersion.Version20);
    await Run(HttpProtocols.Http1AndHttp2, HttpVersion.Version20, dropUdp: true);
    await Run(HttpProtocols.Http1, HttpVersion.Version11);
}
finally
{
    File.Delete(pem);
}

static void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException($"Failed: {label}");
}

async Task Run(HttpProtocols protocols, Version expected, bool dropUdp = false)
{
    using var portHolder = new TcpListener(IPAddress.Loopback, 0);
    portHolder.Start();
    int port = ((IPEndPoint)portHolder.LocalEndpoint).Port;
    using var sink = dropUdp ? new UdpClient(new IPEndPoint(IPAddress.Loopback, port)) : null;
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port, listen =>
    {
        listen.Protocols = protocols;
        listen.UseHttps(cert);
    }));
    await using var app = builder.Build();
    var hits = new ConcurrentDictionary<string, int>();
    var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var uploadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var transfer = RandomNumberGenerator.GetBytes(8 * 1024 * 1024);
    app.Run(async ctx =>
    {
        var path = ctx.Request.Path.Value!;
        var id = path + ctx.Request.QueryString;
        hits.AddOrUpdate(id, 1, (_, n) => n + 1);
        ctx.Response.Headers["X-Connection"] = ctx.Connection.Id;
        ctx.Response.Headers["X-Protocol"] = ctx.Request.Protocol;
        ctx.Response.Headers["X-Method"] = ctx.Request.Method;
        ctx.Response.ContentType = "application/octet-stream";
        if (path is "/cancel" or "/stall")
        {
            if (path == "/cancel") received.TrySetResult();
            await Task.Delay(5000, ctx.RequestAborted);
            return;
        }
        if (path == "/slow-save")
        {
            await ctx.Request.Body.CopyToAsync(Stream.Null);
            await Task.Delay(1800, ctx.RequestAborted);
            return;
        }
        if (path == "/multipart")
        {
            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            await using var file = form.Files["file"]!.OpenReadStream();
            await ctx.Response.Body.WriteAsync(await SHA256.HashDataAsync(file));
            return;
        }
        if (path is "/upload" or "/abort-upload")
        {
            var firstByte = new byte[1];
            await ctx.Request.Body.ReadExactlyAsync(firstByte);
            if (path == "/abort-upload") { ctx.Abort(); return; }
            uploadStarted.TrySetResult();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(firstByte);
            var buffer = new byte[65536];
            while (await ctx.Request.Body.ReadAsync(buffer) is int count && count != 0)
                hash.AppendData(buffer, 0, count);
            await ctx.Response.Body.WriteAsync(hash.GetHashAndReset());
            return;
        }
        if (path is "/stream" or "/interrupt" or "/abandon")
        {
            ctx.Response.ContentLength = transfer.Length;
            await ctx.Response.Body.WriteAsync(transfer.AsMemory(0, 1024));
            await ctx.Response.Body.FlushAsync();
            if (path == "/interrupt") { ctx.Abort(); return; }
            if (path == "/stream") await releaseBody.Task.WaitAsync(ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(transfer.AsMemory(1024), ctx.RequestAborted);
            return;
        }
        if (path == "/status") ctx.Response.StatusCode = 503;
        if (path == "/gzip")
        {
            ctx.Response.Headers.ContentEncoding = "gzip";
            await using var zip = new GZipStream(ctx.Response.Body, CompressionLevel.Fastest);
            await zip.WriteAsync("Zürich — 東京"u8.ToArray());
            return;
        }
        if (path == "/binary" && (ctx.Request.Headers.Authorization != "Bearer test" ||
            ctx.Request.Headers.UserAgent != "Test/1.0")) ctx.Response.StatusCode = 400;
        await ctx.Request.Body.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    });

    portHolder.Stop();
    await app.StartAsync();
    var origin = new Uri($"https://127.0.0.1:{port}/");
    HttpClient Create(bool h3 = true, int max = 1024 * 1024, int idle = -1) =>
        new(new CurlHttpHandler
        {
            CaFile = pem, Proxy = null, EnableHttp3 = h3, MaxResponseBodyBytes = max,
            IdleTimeout = TimeSpan.FromMilliseconds(idle),
        }) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(8) };
    using var client = Create();
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Test/1.0");
    client.DefaultRequestHeaders.Authorization = new("Bearer", "test");

    byte[] payload = [65, 0, 255, 66];
    using var body = new ByteArrayContent(payload);
    using var first = await client.PostAsync("binary", body);
    Check(first.IsSuccessStatusCode && first.Version == expected, "negotiation");
    Check(first.Headers.GetValues("X-Protocol").Single() == $"HTTP/{(expected.Major == 1 ? "1.1" : expected.Major.ToString())}", "server protocol");
    Check((await first.Content.ReadAsByteArrayAsync()).SequenceEqual(payload), "binary roundtrip");
    Check(first.Content.Headers.ContentType?.MediaType == "application/octet-stream", "content type");
    using var second = await client.GetAsync("gzip");
    Check(await second.Content.ReadAsStringAsync() == "Zürich — 東京", "gzip");
    Check(second.Headers.GetValues("X-Connection").Single() == first.Headers.GetValues("X-Connection").Single(), "connection reuse");
    if (dropUdp) Check(sink!.Available > 0, "observed QUIC attempt");
    using var status = await client.GetAsync("status");
    Check(status.StatusCode == HttpStatusCode.ServiceUnavailable, "HTTP error response");

    using var streaming = Create(max: transfer.Length);
    var digest = SHA256.HashData(transfer);
    using var multipart = new MultipartFormDataContent();
    multipart.Add(new StreamContent(new MemoryStream(transfer)), "file", "test.bin");
    using var uploaded = await streaming.PostAsync("multipart", multipart);
    Check(uploaded.Version == expected && (await uploaded.Content.ReadAsByteArrayAsync()).SequenceEqual(digest), "multipart content");

    // The source refuses to send its second block until Kestrel confirms the first one.
    using var source = new GatedContent(transfer, uploadStarted.Task);
    using var upload = new HttpRequestMessage(HttpMethod.Put, "upload") { Content = source };
    upload.Options.Set(CurlHttpHandler.StreamRequest, true);
    using var sent = await streaming.SendAsync(upload);
    Check((await sent.Content.ReadAsByteArrayAsync()).SequenceEqual(digest), "incremental upload");

    using var get = new HttpRequestMessage(HttpMethod.Get, "stream");
    get.Options.Set(CurlHttpHandler.StreamResponse, true);
    using var live = await streaming.SendAsync(get, HttpCompletionOption.ResponseHeadersRead);
    Check(live.Version == expected && live.IsSuccessStatusCode, "stream headers");
    await using var stream = await live.Content.ReadAsStreamAsync();
    var prefix = new byte[1024];
    await stream.ReadExactlyAsync(prefix).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    releaseBody.TrySetResult();
    await Task.Delay(100);
    using var parallel = await streaming.GetAsync("parallel");
    Check(parallel.IsSuccessStatusCode, "slow reader does not block pump");
    using var sinkBody = new MemoryStream();
    sinkBody.Write(prefix);
    await stream.CopyToAsync(sinkBody).WaitAsync(TimeSpan.FromSeconds(10));
    Check(transfer.SequenceEqual(sinkBody.ToArray()), "streamed response integrity");
    using var abandon = new HttpRequestMessage(HttpMethod.Get, "abandon");
    abandon.Options.Set(CurlHttpHandler.StreamResponse, true);
    (await streaming.SendAsync(abandon, HttpCompletionOption.ResponseHeadersRead)).Dispose();

    if (expected == HttpVersion.Version30)
    {
        using var untrusted = new HttpClient(new CurlHttpHandler { Proxy = null });
        await Fails(() => untrusted.GetAsync(new Uri(origin, "untrusted")), "(60)");
        using var tcp = Create(h3: false);
        using var tcpResponse = await tcp.GetAsync("tcp");
        Check(tcpResponse.Version == HttpVersion.Version20, "explicit TCP");
        using var small = Create(max: 2);
        await Fails(() => small.GetAsync("gzip?limited"), "too large");
        using var shortIdle = Create(idle: 500);
        await Fails(() => shortIdle.GetAsync("stall"), "(28)");
        using var save = new HttpRequestMessage(HttpMethod.Post, "slow-save") { Content = new StringContent("{}") };
        save.Options.Set(CurlHttpHandler.RequestIdleTimeout, TimeSpan.FromSeconds(5));
        using var slow = await shortIdle.SendAsync(save);
        Check(slow.IsSuccessStatusCode, "per-request idle override");
        using var interrupted = new HttpRequestMessage(HttpMethod.Get, "interrupt");
        interrupted.Options.Set(CurlHttpHandler.StreamResponse, true);
        await Fails(() => streaming.SendAsync(interrupted), "libcurl");
        await Fails(() => streaming.PostAsync("abort-upload", new StreamContent(new MemoryStream(transfer))), "libcurl");
        using var after = await streaming.GetAsync("after-abort");
        Check(after.IsSuccessStatusCode, "pump survived interrupted transfers");

        using var cts = new CancellationTokenSource();
        using var empty = new ByteArrayContent([]);
        var canceled = client.PostAsync("cancel", empty, cts.Token);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var batch = Task.WhenAll(Enumerable.Range(0, 64).Select(async i =>
        {
            using var item = new ByteArrayContent(BitConverter.GetBytes(i));
            using var response = await client.PutAsync($"batch/{i}", item);
            Check(response.Headers.GetValues("X-Method").Single() == "PUT", "method");
            Check(BitConverter.ToInt32(await response.Content.ReadAsByteArrayAsync()) == i, "concurrent transfer");
        }));
        cts.Cancel();
        try { await canceled; throw new InvalidOperationException("Expected cancellation"); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        await batch;
        Check(!hits.ContainsKey("/untrusted") && hits["/cancel"] == 1, "trust and cancellation");
    }

    Check(hits.Values.All(n => n == 1), "no duplicate requests");
    Console.WriteLine($"PASS {protocols} dropUdp={dropUdp} HTTP/{expected}, {hits.Count} unique requests");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    await app.StopAsync(stop.Token);
}

static async Task Fails(Func<Task<HttpResponseMessage>> call, string expected)
{
    try { using var response = await call(); }
    catch (HttpRequestException ex) when (ex.ToString().Contains(expected, StringComparison.OrdinalIgnoreCase)) { return; }
    throw new InvalidOperationException($"Expected transport failure containing {expected}");
}

sealed class GatedContent(byte[] bytes, Task ready) : HttpContent
{
    protected override bool TryComputeLength(out long length) { length = 0; return false; }
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await stream.WriteAsync(bytes.AsMemory(0, 65536));
        await ready.WaitAsync(TimeSpan.FromSeconds(4));
        await stream.WriteAsync(bytes.AsMemory(65536));
    }
}
