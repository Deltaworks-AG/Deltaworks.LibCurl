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
    // Only buffered REST requests reach this adapter. The pool owns the easy handle
    // from setup through removal, including the lifetime of both native callbacks.
    internal sealed class CurlTransfer : IDisposable
    {
        private readonly HttpRequestMessage request;
        private readonly CurlHttpHandler options;
        private readonly WriteCallback write;
        private readonly WriteCallback header;
        private readonly MemoryStream body = new();
        private readonly HttpResponseMessage response = new();
        private IntPtr headers;
        private long lastProgress;
        private long uploaded;
        private int uploadLength;
        private Exception? callbackError;

        internal CurlTransfer(HttpRequestMessage request, CancellationToken token, CurlHttpHandler options)
        {
            this.request = request;
            this.options = options;
            this.Token = token;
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
            if (this.options.IdleTimeout == Timeout.InfiniteTimeSpan) return false;
            if (this.uploaded < this.uploadLength && GetSize(this.Easy, SizeUpload, out long sent) == 0 && sent > this.uploaded)
            {
                this.uploaded = sent;
                this.lastProgress = Environment.TickCount64;
            }
            return Environment.TickCount64 - this.lastProgress >= this.options.IdleTimeout.TotalMilliseconds;
        }

        internal HttpResponseMessage Result(int code)
        {
            if (this.callbackError != null) throw new HttpRequestException("Reading libcurl response failed.", this.callbackError);
            Check(code);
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
            return this.response;
        }

        public void Dispose()
        {
            if (this.Easy != IntPtr.Zero) curl_easy_cleanup(this.Easy);
            if (this.headers != IntPtr.Zero) curl_slist_free_all(this.headers);
            this.body.Dispose();
            if (!this.Completion.Task.IsCompletedSuccessfully) this.response.Dispose();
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
                string line = Marshal.PtrToStringUTF8(data, length)!;
                if (line.StartsWith("HTTP/", StringComparison.Ordinal))
                {
                    // Discard interim 1xx headers.
                    this.response.Headers.Clear();
                    this.response.Content.Headers.Clear();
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
