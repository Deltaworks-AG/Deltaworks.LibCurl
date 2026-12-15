using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static Deltaworks.LibCurl.Http.CurlNative;

namespace Deltaworks.LibCurl.Http
{
    // The multi worker exclusively owns the easy handle and all native callbacks.
    internal sealed class CurlTransfer : IDisposable
    {
        private readonly HttpRequestMessage request;
        private readonly CurlHttpHandler options;
        private const int PauseReceive = 1, PauseSend = 4;
        private const nuint Pause = 0x10000001, Abort = 0x10000000;
        private readonly TimeSpan idle;
        private readonly WriteCallback read;
        private readonly WriteCallback write;
        private readonly TransferStream? download;
        private TransferStream? upload;
        private CancellationTokenSource? producer;
        private int paused;
        private long sentBytes;
        private long receivedBytes;
        internal bool Abandoned => this.download?.Closed == true;
        private readonly WriteCallback header;
        private readonly MemoryStream body = new();
        private readonly HttpResponseMessage response = new();
        private IntPtr headers;
        private long lastProgress;
        private long uploaded;
        private int uploadLength;
        private Exception? callbackError;

        internal CurlTransfer(HttpRequestMessage request, CancellationToken token, CurlHttpHandler options, TimeSpan idle)
        {
            this.request = request;
            this.options = options;
            this.Token = token;
            this.idle = idle;
            this.read = this.ReadBody;
            if (request.Options.TryGetValue(CurlHttpHandler.StreamResponse, out bool streaming) && streaming)
            {
                this.download = new TransferStream(false, options.Wake);
                this.response.Content = new StreamContent(this.download);
            }
            this.write = this.WriteBody;
            this.header = this.ReadHeader;
        }

        internal CancellationToken Token { get; }
        internal TaskCompletionSource<HttpResponseMessage> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IntPtr Easy { get; private set; }

        internal void Setup(byte[]? payload)
        {
            var uri = this.request.RequestUri!;
            if (uri.Scheme != Uri.UriSchemeHttps) throw new HttpRequestException("Expected HTTPS.");
            this.Easy = curl_easy_init();
            if (this.Easy == IntPtr.Zero) throw new HttpRequestException("Cannot allocate libcurl request.");
            Check(Set(this.Easy, Option.Url, uri.AbsoluteUri));
            Uri? proxy = null;
            if (this.options.Proxy is { } settings && !settings.IsBypassed(uri))
            {
                proxy = settings.GetProxy(uri);
                if (proxy == uri) proxy = null;
                if (proxy != null && (proxy.Scheme is not ("http" or "https") || proxy.UserInfo.Length != 0))
                    throw new NotSupportedException("Only HTTP(S) proxies without credentials are supported.");
            }
            // Resolve the proxy once via .NET. Avoid libcurl reapplying environment overrides.
            Check(Set(this.Easy, Option.Proxy, proxy?.AbsoluteUri ?? string.Empty));
            if (proxy != null)
            {
                Check(Set(this.Easy, Option.NoProxy, string.Empty));
                Check(Set(this.Easy, Option.ProxySslOptions, 16));
            }
            var version = this.options.EnableHttp3 && proxy == null ? 30 : 4; // CURL_HTTP_VERSION_3 or 2TLS
            if (this.request.VersionPolicy == HttpVersionPolicy.RequestVersionExact)
            {
                version = this.request.Version.Major switch
                {
                    3 when version == 30 => 31, // CURL_HTTP_VERSION_3ONLY
                    1 when this.request.Version == HttpVersion.Version11 => 2,
                    _ => throw new NotSupportedException("Exact version requires direct HTTP/3 or HTTP/1.1."),
                };
            }
            Check(Set(this.Easy, Option.HttpVersion, version));
            if (this.options.CaFile is { } caFile)
                Check(Set(this.Easy, Option.CaInfo, caFile));
            else
                Check(Set(this.Easy, Option.SslOptions, 16)); // CURLSSLOPT_NATIVE_CA

            this.lastProgress = Environment.TickCount64;
            Check(Set(this.Easy, Option.AcceptEncoding, string.Empty));
            Check(Set(this.Easy, Option.WriteFunction, Marshal.GetFunctionPointerForDelegate(this.write)));
            Check(Set(this.Easy, Option.HeaderFunction, Marshal.GetFunctionPointerForDelegate(this.header)));
            if (payload != null)
            {
                this.uploadLength = payload.Length;
                Check(Set(this.Easy, Option.PostFieldSize, payload.Length));
                Check(Set(this.Easy, Option.CopyPostFields, payload.Length == 0 ? new byte[1] : payload));
            }
            else if (this.request.Content is { } content)
            {
                this.upload = new TransferStream(true, this.options.Wake);
                this.uploadLength = checked((int)(content.Headers.ContentLength ?? -1));
                Check(Set(this.Easy, Option.Upload, 1));
                Check(Set(this.Easy, Option.InFileSizeLarge, (long)this.uploadLength));
                Check(Set(this.Easy, Option.ReadFunction, Marshal.GetFunctionPointerForDelegate(this.read)));
                this.producer = CancellationTokenSource.CreateLinkedTokenSource(this.Token);
                var token = this.producer.Token;
                _ = Task.Run(() => ProduceAsync(content, this.upload, token));
            }
            Check(Set(this.Easy, Option.SuppressConnectHeaders, 1));
            if (this.request.Method == HttpMethod.Head) Check(Set(this.Easy, Option.NoBody, 1));
            Check(Set(this.Easy, Option.CustomRequest, this.request.Method.Method));
            this.AddHeaders(this.request.Headers);
            if (this.request.Content != null) this.AddHeaders(this.request.Content.Headers);
            // Suppress libcurl's implicit Expect handshake and form encoding for JSON APIs.
            this.Append("Expect:");
            if (this.request.Content?.Headers.ContentType == null) this.Append("Content-Type:");
            Check(Set(this.Easy, Option.HttpHeader, this.headers));
        }

        // libcurl low-speed detection averages over time. Check actual progress so a
        // blackholed connection is bounded even immediately after a successful upload.
        internal bool IsStalled()
        {
            if (this.idle == Timeout.InfiniteTimeSpan || (this.paused & PauseReceive) != 0) return false;
            if (this.uploaded < this.uploadLength && GetSize(this.Easy, SizeUpload, out long sent) == 0 && sent > this.uploaded)
            {
                this.uploaded = sent;
                this.lastProgress = Environment.TickCount64;
            }
            return Environment.TickCount64 - this.lastProgress >= this.idle.TotalMilliseconds;
        }

        private static async Task ProduceAsync(HttpContent content, TransferStream target, CancellationToken token)
        {
            try
            {
                await content.CopyToAsync(target, token).ConfigureAwait(false);
                target.Complete();
            }
            catch (Exception error) { target.Complete(error); }
        }

        internal int Resume()
        {
            if (this.paused == 0) return 0;
            var previous = this.paused;
            if (this.upload?.CanSend == true) this.paused &= ~PauseSend;
            if (this.download?.CanReceive == true) this.paused &= ~PauseReceive;
            if (previous == this.paused) return 0;
            if ((previous & PauseReceive) != 0) this.lastProgress = Environment.TickCount64;
            return curl_easy_pause(this.Easy, this.paused);
        }

        private nuint ReadBody(IntPtr data, nuint size, nuint count, IntPtr user)
        {
            try
            {
                int length = this.upload!.TrySend(data, checked((int)(size * count)));
                if (length < 0)
                {
                    this.paused |= PauseSend;
                    return Pause;
                }
                this.sentBytes += length;
                if (this.sentBytes > this.options.MaxRequestBodyBytes) throw new IOException("Request body too large.");
                if (this.uploadLength >= 0 && (this.sentBytes > this.uploadLength || (length == 0 && this.sentBytes != this.uploadLength)))
                    throw new IOException("Upload does not match Content-Length.");
                this.lastProgress = Environment.TickCount64;
                return (nuint)length;
            }
            catch (Exception error)
            {
                this.callbackError = error;
                return Abort;
            }
        }

        internal void Fail(Exception error)
        {
            if (this.Token.IsCancellationRequested) this.Completion.TrySetCanceled(this.Token);
            else this.Completion.TrySetException(error);
            this.download?.Complete(error);
        }

        internal void Complete(int code)
        {
            this.Token.ThrowIfCancellationRequested();
            if (this.callbackError != null) throw new HttpRequestException("libcurl transfer failed.", this.callbackError);
            Check(code);
            if (this.download != null)
            {
                if (!this.Completion.Task.IsCompleted) throw new HttpRequestException("Missing HTTP response headers.");
                this.download.Complete();
                return;
            }
            Check(curl_easy_getinfo(this.Easy, Info.ResponseCode, out int status));
            Check(curl_easy_getinfo(this.Easy, Info.HttpVersion, out int version));
            this.response.RequestMessage = this.request;
            this.response.StatusCode = (HttpStatusCode)status;
            this.response.Version = version switch
            {
                30 => HttpVersion.Version30,
                3 => HttpVersion.Version20,
                1 => HttpVersion.Version10,
                _ => HttpVersion.Version11,
            };
            var content = new ByteArrayContent(this.body.GetBuffer(), 0, checked((int)this.body.Length));
            foreach (var field in this.response.Content.Headers.NonValidated)
                content.Headers.TryAddWithoutValidation(field.Key, field.Value);
            this.response.Content.Dispose();
            this.response.Content = content;
            this.Completion.TrySetResult(this.response);
        }

        public void Dispose()
        {
            if (this.Easy != IntPtr.Zero) curl_easy_cleanup(this.Easy);
            if (this.headers != IntPtr.Zero) curl_slist_free_all(this.headers);
            if (this.producer != null)
            {
                this.upload!.Dispose();
                _ = StopProducerAsync(this.producer);
            }
            this.body.Dispose();
            if (!this.Completion.Task.IsCompletedSuccessfully) this.response.Dispose();
        }

        private static async Task StopProducerAsync(CancellationTokenSource source)
        {
            try { await source.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { /* A content cancellation callback failed after completion. */ }
            finally { source.Dispose(); }
        }

        private void AddHeaders(HttpHeaders fields)
        {
            foreach (var field in fields.NonValidated)
            {
                if (field.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || field.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)
                    || field.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                    || field.Key.Equals("Expect", StringComparison.OrdinalIgnoreCase)) continue;
                string value = field.Value.ToString();
                this.Append(value.Length == 0 ? field.Key + ";" : field.Key + ": " + value);
            }
        }

        private void Append(string line)
        {
            if (line.AsSpan().ContainsAny('\r', '\n', '\0')) throw new HttpRequestException("Invalid header.");
            var list = curl_slist_append(this.headers, line);
            if (list == IntPtr.Zero) throw new HttpRequestException("Cannot allocate libcurl headers.");
            this.headers = list;
        }

        // Never let managed exceptions unwind through native frames.
        private nuint WriteBody(IntPtr data, nuint size, nuint count, IntPtr user)
        {
            try
            {
                this.lastProgress = Environment.TickCount64;
                int length = checked((int)(size * count));
                if (this.download != null)
                {
                    if (length == 0) return 0;
                    if (this.receivedBytes + length > this.options.MaxResponseBodyBytes)
                        throw new IOException("Response body too large.");
                    if (!this.download.TryReceive(data, length))
                    {
                        this.paused |= PauseReceive;
                        return Pause;
                    }
                    this.receivedBytes += length;
                    return (nuint)length;
                }
                int offset = checked((int)this.body.Length);
                if (length > this.options.MaxResponseBodyBytes - offset) throw new IOException("Response body too large.");
                this.body.SetLength(checked(offset + length));
                Marshal.Copy(data, this.body.GetBuffer(), offset, length);
                return (nuint)length;
            }
            catch (Exception error)
            {
                this.callbackError = error;
                return 0;
            }
        }

        private nuint ReadHeader(IntPtr data, nuint size, nuint count, IntPtr user)
        {
            try
            {
                this.lastProgress = Environment.TickCount64;
                int length = checked((int)(size * count));
                if (this.Completion.Task.IsCompleted) return (nuint)length; // trailers
                string line = Marshal.PtrToStringUTF8(data, length)!;
                if (line.StartsWith("HTTP/", StringComparison.Ordinal))
                {
                    if (this.download != null)
                    {
                        int space = line.IndexOf(' ');
                        this.response.StatusCode = (HttpStatusCode)int.Parse(line.AsSpan(space + 1, 3), System.Globalization.CultureInfo.InvariantCulture);
                        this.response.Version = line[5..space] switch
                        {
                            "3" => HttpVersion.Version30, "2" => HttpVersion.Version20,
                            "1.0" => HttpVersion.Version10, _ => HttpVersion.Version11,
                        };
                    }
                    // Discard interim 1xx headers.
                    this.response.Headers.Clear();
                    this.response.Content.Headers.Clear();
                }
                else if (this.download != null && line == "\r\n" && (int)this.response.StatusCode >= 200)
                {
                    this.response.RequestMessage = this.request;
                    this.Completion.TrySetResult(this.response);
                }
                else if (line.IndexOf(':') is int split && split > 0)
                {
                    string name = line[..split];
                    string value = line[(split + 1)..].Trim();
                    // libcurl has already decoded the transfer and content encodings.
                    if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                        && !name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)
                        && !name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                        && !this.response.Headers.TryAddWithoutValidation(name, value))
                        this.response.Content.Headers.TryAddWithoutValidation(name, value);
                }
                return (nuint)length;
            }
            catch (Exception error)
            {
                this.callbackError = error;
                return 0;
            }
        }
    }
}
