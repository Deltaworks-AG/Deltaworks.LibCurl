using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static Deltaworks.LibCurl.Http.CurlNative;

namespace Deltaworks.LibCurl.Http
{
    /// <summary>Asynchronous handler for buffered HTTPS calls using a shared libcurl connection pool.</summary>
    /// <remarks>Reuse an instance across requests. Dispose it with its owning HttpClient.</remarks>
    public sealed class CurlHttpHandler : HttpMessageHandler
    {
        private readonly IntPtr multi = CreateMulti();
        private readonly object gate = new();
        private readonly Queue<(CurlTransfer Transfer, byte[]? Payload)> pending = new();
        private readonly Dictionary<IntPtr, CurlTransfer> active = new();
        private bool running;
        private bool disposed;

        /// <summary>Gets the version string reported by the loaded native library.</summary>
        public static string NativeVersion => VersionString;

        /// <summary>Race QUIC against TCP for direct connections. Disable to negotiate HTTP/2 or HTTP/1.1.</summary>
        public bool EnableHttp3 { get; init; } = true;

        /// <summary>Proxy used for HTTPS requests. Set to null to connect directly. Proxy credentials are unsupported.</summary>
        public IWebProxy? Proxy { get; init; } = HttpClient.DefaultProxy;

        /// <summary>Optional absolute PEM trust file path. Defaults to the Windows certificate store.</summary>
        public string? CaFile { get; init; }

        /// <summary>Maximum interval without transfer progress. Defaults to infinite. HttpClient.Timeout still applies.</summary>
        public TimeSpan IdleTimeout { get; init; } = Timeout.InfiniteTimeSpan;

        /// <summary>Maximum decoded response size in bytes. Defaults to 128 MiB.</summary>
        public int MaxResponseBodyBytes { get; init; } = 128 * 1024 * 1024;

        /// <summary>Maximum buffered request size in bytes. Defaults to 128 MiB.</summary>
        public int MaxRequestBodyBytes { get; init; } = 128 * 1024 * 1024;

        /// <inheritdoc/>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = request.RequestUri;
            if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
                throw new NotSupportedException("Expected an absolute HTTPS URI without credentials.");
            if (this.IdleTimeout != Timeout.InfiniteTimeSpan && this.IdleTimeout <= TimeSpan.Zero)
                throw new InvalidOperationException("IdleTimeout must be positive or infinite.");
            if (this.MaxRequestBodyBytes < 0 || this.MaxResponseBodyBytes < 0)
                throw new InvalidOperationException("Body size limits must be nonnegative.");
            if (this.CaFile != null && !System.IO.Path.IsPathFullyQualified(this.CaFile))
                throw new InvalidOperationException("CaFile must be an absolute path.");
            if (request.Headers.ProxyAuthorization != null)
                throw new NotSupportedException("Proxy authentication is unsupported.");

            byte[]? payload = null;
            if (request.Content is { } content)
            {
                await content.LoadIntoBufferAsync(this.MaxRequestBodyBytes, cancellationToken).ConfigureAwait(false);
                payload = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                if (payload.Length > this.MaxRequestBodyBytes) throw new HttpRequestException("Request body too large.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            var transfer = new CurlTransfer(request, cancellationToken, this);
            lock (this.gate)
            {
                ObjectDisposedException.ThrowIf(this.disposed, this);
                this.pending.Enqueue((transfer, payload));
                if (this.running)
                {
                    Monitor.Pulse(this.gate);
                    curl_multi_wakeup(this.multi);
                }
                else
                {
                    this.running = true;
                    _ = Task.Factory.StartNew(this.Pump, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
            }

            using var registration = cancellationToken.Register(this.Wake);
            return await transfer.Completion.Task.ConfigureAwait(false);
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            lock (this.gate)
            {
                if (!this.disposed)
                {
                    this.disposed = true;
                    Monitor.Pulse(this.gate);
                    if (this.running) curl_multi_wakeup(this.multi);
                    else curl_multi_cleanup(this.multi);
                }
            }
            base.Dispose(disposing);
        }

        private void Wake()
        {
            lock (this.gate)
            {
                if (!this.disposed && this.running) curl_multi_wakeup(this.multi);
            }
        }

        private void Pump()
        {
            try
            {
                while (true)
                {
                    lock (this.gate)
                    {
                        ObjectDisposedException.ThrowIf(this.disposed, this);
                        if (this.pending.Count == 0 && this.active.Count == 0)
                        {
                            // Reuse the pump across a burst of short requests.
                            if (Monitor.Wait(this.gate, TimeSpan.FromSeconds(15))) continue;
                            if (this.disposed || this.pending.Count != 0) continue;
                            this.running = false;
                            return;
                        }
                    }

                    this.StartPending();
                    // One worker owns all easy handles. Only wakeup may run concurrently.
                    foreach (var transfer in this.active.Values)
                    {
                        if (transfer.Token.IsCancellationRequested) this.Finish(transfer, 0);
                        else if (transfer.IsStalled()) this.Finish(transfer, 28); // CURLE_OPERATION_TIMEDOUT
                    }

                    CheckMulti(curl_multi_perform(this.multi, out _));
                    IntPtr pointer;
                    while ((pointer = curl_multi_info_read(this.multi, out _)) != IntPtr.Zero)
                    {
                        var message = Marshal.PtrToStructure<Message>(pointer);
                        if (message.Type == 1) this.Finish(this.active[message.Easy], message.Result);
                    }

                    if (this.active.Count != 0)
                        CheckMulti(curl_multi_poll(this.multi, IntPtr.Zero, 0, 1000, out _));
                }
            }
            catch (Exception error)
            {
                lock (this.gate)
                {
                    foreach (var transfer in this.active.Values)
                    {
                        curl_multi_remove_handle(this.multi, transfer.Easy);
                        Fail(transfer, error);
                    }
                    this.active.Clear();
                    while (this.pending.TryDequeue(out var item)) Fail(item.Transfer, error);
                    this.running = false;
                    if (this.disposed) curl_multi_cleanup(this.multi);
                }
            }
        }

        private void StartPending()
        {
            while (true)
            {
                (CurlTransfer Transfer, byte[]? Payload) item;
                lock (this.gate)
                {
                    if (!this.pending.TryDequeue(out item)) return;
                }

                var transfer = item.Transfer;
                try
                {
                    transfer.Token.ThrowIfCancellationRequested();
                    transfer.Setup(item.Payload);
                    transfer.Token.ThrowIfCancellationRequested();
                    CheckMulti(curl_multi_add_handle(this.multi, transfer.Easy));
                    this.active.Add(transfer.Easy, transfer);
                }
                catch (Exception error)
                {
                    Fail(transfer, error);
                }
            }
        }

        private void Finish(CurlTransfer transfer, int result)
        {
            CheckMulti(curl_multi_remove_handle(this.multi, transfer.Easy));
            this.active.Remove(transfer.Easy);
            try
            {
                if (transfer.Token.IsCancellationRequested) transfer.Completion.TrySetCanceled(transfer.Token);
                else transfer.Completion.TrySetResult(transfer.Result(result));
            }
            catch (Exception error)
            {
                transfer.Completion.TrySetException(error);
            }
            finally
            {
                transfer.Dispose();
            }
        }

        private static void Fail(CurlTransfer transfer, Exception error)
        {
            if (transfer.Token.IsCancellationRequested) transfer.Completion.TrySetCanceled(transfer.Token);
            else transfer.Completion.TrySetException(error);
            transfer.Dispose();
        }

        private static void CheckMulti(int code)
        {
            if (code != 0) throw new HttpRequestException($"libcurl multi error {code}.");
        }
    }
}
