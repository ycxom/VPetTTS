global using System.Text;
global using Vpet.Plugin.CustomTTS.Core;
global using Vpet.Plugin.CustomTTS.Core.Providers;
global using Vpet.Plugin.CustomTTS.Utils;
using System.Net;
using System.Reflection;
using Newtonsoft.Json.Linq;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
}

const BindingFlags hidden = BindingFlags.NonPublic;
var transport = typeof(SecureCommunicationTransport);
var wrapper = transport.GetNestedType("ChunkedAeadHttpContent", hidden)!;
long? WrappedLength(HttpContent source)
{
    using var content = (HttpContent)Activator.CreateInstance(wrapper, hidden | BindingFlags.Instance, null, [source, null], null)!;
    return content.Headers.ContentLength;
}
var buffer = new byte[65536];
foreach (var size in new[] { 0, 1, 65535, 65536, 65537, 131072, 200000 })
{
    using var stream = new ShortReads(size);
    long wireSize = 21;
    int read;
    while ((read = await SecureCommunicationTransport.ReadRequestChunkAsync(stream, buffer, true, default)) > 0)
        wireSize += read + 21;
    Check(wireSize == WrappedLength(new ByteArrayContent(new byte[size])), $"length {size}");
}
Check(WrappedLength(null!) == 21, "empty body");
using var unknown = new ShortReads(900);
Check(await SecureCommunicationTransport.ReadRequestChunkAsync(unknown, buffer, false, default) == 73, "streaming short read");
Check(WrappedLength(new StreamContent(unknown)) == null, "unknown length");
var tooLarge = new ByteArrayContent([]);
tooLarge.Headers.ContentLength = long.MaxValue;
Check(WrappedLength(tooLarge) == null, "length overflow");

var manager = new TTSManager(new Setting());
FreeServiceHealthCheck.ReportOutcome(FreeConfigManager.Url, true, "ready");
async Task ExpectFailure(string expected)
{
    try { await manager.GenerateAudioAsync("secret text"); }
    catch (Exception ex) when (ex.Message.Contains(expected))
    {
        Check(!ex.Message.Contains("secret"), "redaction");
        return;
    }
    throw new Exception($"Missing error: {expected}");
}
foreach (var version in new[] { null, "secret-version", "2" })
{
    AuthenticatedServiceTransport.Send = async () =>
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            RequestMessage = new(HttpMethod.Post, "https://user:secret@example.test/secret?token=secret"),
            Content = new StringContent("secret", Encoding.UTF8, "text/html")
        };
        if (version != null) response.Headers.Add("X-VPet-Transport", version);
        var validate = transport.GetMethod("UnprotectResponseAsync", hidden | BindingFlags.Static)!;
        await (Task<bool>)validate.Invoke(null, [response, null, CancellationToken.None])!;
        throw new Exception("unauthenticated response accepted");
    };
    await ExpectFailure(version == "2" ? "missing its nonce" : "host=example.test, HTTP 502, type=text/html, X-VPet-Transport=" + (version == null ? "missing" : "mismatch"));
}
AuthenticatedServiceTransport.Send = () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("secret") });
await ExpectFailure("HTTP 403");
AuthenticatedServiceTransport.Send = () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
await ExpectFailure("返回空音频");
AuthenticatedServiceTransport.Send = () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) });
Check((await manager.GenerateAudioAsync("secret text")) is [1, 2], "immediate recovery");
AuthenticatedServiceTransport.Send = () => throw new HttpRequestException(HttpRequestError.ConnectionError, "offline");
await ExpectFailure("offline");
await ExpectFailure("无法连接到服务");
Console.WriteLine("PASS: framed lengths, short reads, validation, redaction, Free error propagation, recovery and offline cache");

sealed class ShortReads(int size) : MemoryStream(new byte[size])
{
    public override bool CanSeek => false;
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        => base.ReadAsync(buffer[..Math.Min(73, buffer.Length)], token);
}

// Stand-ins for desktop configuration, unrelated providers and the network. No native DLL or deployment.
public class Setting { public string Provider = "Free"; public Setting? Free; public string? TextLanguage; }
public abstract class TTSCoreBase(Setting settings)
{
    protected Setting Settings { get; } = settings;
    public abstract string Name { get; }
    public abstract string GetAudioFormat();
    public abstract Task<byte[]> GenerateAudioAsync(string text);
    protected virtual void LogMessage(string message) => TTSLogger.Log(message);
    protected IWebProxy? GetProxy() => null;
    protected HttpClient CreateHttpClient() => new();
    protected void OnAudioGenerated(byte[] data) { }
    protected void OnAudioGenerationError(string error) { }
}
class OpenAITTSCore(Setting settings) : TTSCoreBase(settings)
{
    public override string Name => "unused";
    public override string GetAudioFormat() => throw new NotSupportedException();
    public override Task<byte[]> GenerateAudioAsync(string text) => throw new NotSupportedException();
}
class GPTSoVITSTTSCore(Setting settings) : OpenAITTSCore(settings);
class URLTTSCore(Setting settings) : OpenAITTSCore(settings);
class DIYTTSCore(Setting settings) : OpenAITTSCore(settings);
static class TTSLogger
{
    public static void Log(string message) { if (message.Contains("secret")) throw new Exception("secret in log"); }
}
static class FreeConfigManager
{
    public const string Url = "https://example.test/tts";
    static string Encode(string value) => Convert.ToHexString(Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(value))));
    public static JObject GetTTSConfig() => new() { ["API_URL"] = Encode(Url), ["API_KEY"] = Encode("secret") };
    public static Task RequestDownload() => throw new NotSupportedException();
}
static class AuthenticatedServiceTransport
{
    public static Func<Task<HttpResponseMessage>> Send = null!;
    public static bool IsAvailable => true;
    public static string StatusMessage => "ready";
    public static void NotifyUnavailableOnce(string name) { }
    public static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request) => Send();
}
static class HttpHandlerPool
{
    public static HttpClient CreateClient(Func<HttpClientHandler> handler, TimeSpan timeout) => throw new Exception("unexpected probe");
}
