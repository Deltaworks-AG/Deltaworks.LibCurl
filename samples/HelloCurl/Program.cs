using Deltaworks.LibCurl.Http;

Console.WriteLine(CurlHttpHandler.NativeVersion);
using var client = new HttpClient(new CurlHttpHandler { EnableHttp3 = true });
if (args.Length > 0)
{
    using var response = await client.GetAsync(args[0]);
    Console.WriteLine($"HTTP/{response.Version} {(int)response.StatusCode} {response.StatusCode}");
}
