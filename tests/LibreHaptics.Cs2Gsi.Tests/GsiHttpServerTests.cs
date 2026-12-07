using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace LibreHaptics.Cs2Gsi.Tests;

public sealed class GsiHttpServerTests
{
    [Fact]
    public void NonLoopbackAddress_IsRejectedByDefault_AndAllowedExplicitly()
    {
        Assert.Throws<InvalidOperationException>(() =>
            GsiHttpServer.ResolveAndValidateBindAddress("0.0.0.0", allowNonLoopback: false));

        IPAddress allowed = GsiHttpServer.ResolveAndValidateBindAddress("0.0.0.0", allowNonLoopback: true);
        Assert.Equal(IPAddress.Any, allowed);

        IPAddress loopback = GsiHttpServer.ResolveAndValidateBindAddress("localhost", allowNonLoopback: false);
        Assert.Equal(IPAddress.Loopback, loopback);
    }

    [Fact]
    public async Task Server_EnforcesPostOnly_AuthToken_BodyLimit_AndChunkedEncoding()
    {
        int acceptedCount = 0;
        const string secret = "TEST_UNIT_TOKEN_987";

        await using var server = new GsiHttpServer(
            new GsiHttpServerOptions
            {
                BindHost = "127.0.0.1",
                Port = 0,
                RequireAuthToken = true,
                ExpectedAuthToken = secret,
                MaxBodyBytes = 1024
            },
            _ => Interlocked.Increment(ref acceptedCount));

        server.Start();
        using var cts = new CancellationTokenSource();
        Task runTask = server.RunAsync(cts.Token);

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(server.BoundUrl) };

            // 1. Non-POST -> 405 Method Not Allowed
            using var getResp = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.MethodNotAllowed, getResp.StatusCode);

            // 2. Missing auth token -> 401 Unauthorized
            using var noAuthResp = await http.PostAsync("/", new StringContent("""{"round":{"phase":"live"}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, noAuthResp.StatusCode);

            // 3. Wrong auth token -> 403 Forbidden
            using var wrongAuthResp = await http.PostAsync("/", new StringContent("""{"auth":{"token":"WRONG"}}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, wrongAuthResp.StatusCode);

            // 4. Malformed JSON -> 400 Bad Request
            using var badJsonResp = await http.PostAsync("/", new StringContent("{not valid json", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, badJsonResp.StatusCode);

            // 5. Oversized Content-Length -> 413 Payload Too Large
            string rawOversized = $"POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 2048\r\n\r\n";
            string oversizedStatus = await SendRawHttpAndReadStatusLineAsync(server.BoundPort, rawOversized);
            Assert.Contains("413", oversizedStatus);

            // 6. Valid chunked POST -> 200 OK
            string chunkPayload = """{"auth":{"token":"TEST_UNIT_TOKEN_987"}}""";
            string rawChunked =
                "POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\n\r\n" +
                $"{chunkPayload.Length:X}\r\n{chunkPayload}\r\n0\r\n\r\n";
            string chunkedStatus = await SendRawHttpAndReadStatusLineAsync(server.BoundPort, rawChunked);
            Assert.Contains("200", chunkedStatus);

            // 7. Standard valid POST -> 200 OK
            using var validResp = await http.PostAsync("/", new StringContent(chunkPayload, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);

            Assert.Equal(2, Volatile.Read(ref acceptedCount));
        }
        finally
        {
            cts.Cancel();
            await runTask;
        }
    }

    private static async Task<string> SendRawHttpAndReadStatusLineAsync(int port, string rawRequest)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using NetworkStream stream = tcp.GetStream();
        byte[] bytes = Encoding.ASCII.GetBytes(rawRequest);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();

        using var reader = new StreamReader(stream, Encoding.ASCII);
        return await reader.ReadLineAsync() ?? string.Empty;
    }
}
