using System;
using System.Net.Http;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace Deltaworks.LibCurl.Http
{
    // Windows x64/ARM64 ABI. C long is 32 bits, size_t and pointers are 64 bits.
    internal static class CurlNative
    {
        private const string Library = "libcurl.dll";
        private static readonly Lazy<string> Version = new(Initialize);

        internal enum Option
        {
            NoBody = 44, PostFieldSize = 60, HttpVersion = 84, SslOptions = 216, ProxySslOptions = 261,
            Url = 10002, Proxy = 10004, NoProxy = 10177, HttpHeader = 10023, CustomRequest = 10036,
            CaInfo = 10065, AcceptEncoding = 10102, CopyPostFields = 10165,
            Upload = 46, InFileSizeLarge = 30115, ReadFunction = 20012, SuppressConnectHeaders = 265,
            WriteFunction = 20011, HeaderFunction = 20079,
        }

        internal const int SizeUpload = 0x600007; // CURLINFO_SIZE_UPLOAD_T
        internal enum Info { ResponseCode = 0x200002, HttpVersion = 0x20002e }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Message
        {
            internal int Type;
            internal IntPtr Easy;
            internal int Result;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate nuint WriteCallback(IntPtr data, nuint size, nuint count, IntPtr user);

        [DllImport(Library)] private static extern IntPtr curl_version();

        private static string Initialize()
        {
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
                throw new PlatformNotSupportedException("Deltaworks.LibCurl supports Windows x64 and ARM64.");

            // Shared by all handlers. Never tear down global state underneath another native consumer.
            if (curl_global_init(3) != 0) throw new PlatformNotSupportedException("libcurl initialization failed.");
            return Marshal.PtrToStringUTF8(curl_version())!;
        }

        internal static string VersionString => Version.Value;

        internal static IntPtr CreateMulti()
        {
            _ = Version.Value;
            var multi = curl_multi_init();
            return multi != IntPtr.Zero ? multi : throw new PlatformNotSupportedException("Cannot create libcurl pool.");
        }

        internal static void Check(int code)
        {
            if (code != 0) throw new HttpRequestException($"libcurl ({code}): {Marshal.PtrToStringUTF8(curl_easy_strerror(code))}");
        }

        [DllImport(Library)] private static extern int curl_global_init(int flags);
        [DllImport(Library)] private static extern IntPtr curl_easy_strerror(int code);
        [DllImport(Library)] internal static extern IntPtr curl_easy_init();
        [DllImport(Library)] internal static extern int curl_easy_pause(IntPtr easy, int mask);
        [DllImport(Library, EntryPoint = "curl_easy_setopt")] internal static extern int Set(IntPtr easy, Option option, long value);
        [DllImport(Library)] internal static extern void curl_easy_cleanup(IntPtr easy);
        [DllImport(Library, EntryPoint = "curl_easy_getinfo")] internal static extern int GetSize(IntPtr easy, int info, out long bytes);
        [DllImport(Library)] internal static extern int curl_easy_getinfo(IntPtr easy, Info info, out int value);
        [DllImport(Library, EntryPoint = "curl_easy_setopt")] internal static extern int Set(IntPtr easy, Option option, int value);
        [DllImport(Library, EntryPoint = "curl_easy_setopt")] internal static extern int Set(IntPtr easy, Option option, IntPtr value);
        [DllImport(Library, EntryPoint = "curl_easy_setopt")] internal static extern int Set(IntPtr easy, Option option, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
        [DllImport(Library, EntryPoint = "curl_easy_setopt")] internal static extern int Set(IntPtr easy, Option option, byte[] value);
        [DllImport(Library)] internal static extern IntPtr curl_slist_append(IntPtr list, [MarshalAs(UnmanagedType.LPUTF8Str)] string header);
        [DllImport(Library)] internal static extern void curl_slist_free_all(IntPtr list);
        [DllImport(Library)] private static extern IntPtr curl_multi_init();
        [DllImport(Library)] internal static extern int curl_multi_add_handle(IntPtr multi, IntPtr easy);
        [DllImport(Library)] internal static extern int curl_multi_remove_handle(IntPtr multi, IntPtr easy);
        [DllImport(Library)] internal static extern int curl_multi_perform(IntPtr multi, out int running);
        [DllImport(Library)] internal static extern int curl_multi_poll(IntPtr multi, IntPtr fds, uint count, int milliseconds, out int ready);
        [DllImport(Library)] internal static extern int curl_multi_wakeup(IntPtr multi);
        [DllImport(Library)] internal static extern IntPtr curl_multi_info_read(IntPtr multi, out int remaining);
        [DllImport(Library)] internal static extern int curl_multi_cleanup(IntPtr multi);
    }
}
