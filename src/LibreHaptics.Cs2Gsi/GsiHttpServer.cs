using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LibreHaptics.Cs2Gsi;

/// <summary>
/// Configuration options for <see cref="GsiHttpServer"/>.
/// </summary>
public sealed class GsiHttpServerOptions
{
    public const int DefaultMaxBodyBytes = 256 * 1024; // 256 KB
    public const int DefaultMaxHeaderBytes = 16 * 1024; // 16 KB
    public const int DefaultReadTimeoutMs = 5000;
    public const int DefaultMaxConcurrentConnections = 8;

    public string BindHost { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 3000;
    public bool AllowNonLoopback { get; init; }
    public bool RequireAuthToken { get; init; } = true;
    public string ExpectedAuthToken { get; init; } = Cs2Config.DefaultAuthToken;
    public int MaxBodyBytes { get; init; } = DefaultMaxBodyBytes;
    public int MaxHeaderBytes { get; init; } = DefaultMaxHeaderBytes;
    public int ReadTimeoutMs { get; init; } = DefaultReadTimeoutMs;
    public int MaxConcurrentConnections { get; init; } = DefaultMaxConcurrentConnections;
}

/// <summary>
/// Lightweight, zero-dependency HTTP/1.1 loopback server for Valve Counter-Strike 2 Game State Integration.
/// Uses <see cref="TcpListener"/> directly so it never requires Windows Administrator rights or HTTP URL ACLs.
/// Enforces POST-only requests, bounded header and body sizes, loopback binding by default, and constant-time auth token validation.
/// </summary>
public sealed class GsiHttpServer : IAsyncDisposable
{
    private readonly GsiHttpServerOptions _options;
    private readonly Action<JsonElement> _onValidPayload;
    private readonly Action<string>? _logWarning;
    private readonly byte[] _expectedTokenSha256;
    private readonly object _handlerLock = new();
    private readonly SemaphoreSlim _connectionSlots;

    private TcpListener? _listener;
    private int _boundPort;
    private IPAddress _boundAddress = IPAddress.Loopback;

    public IPAddress BoundAddress => _boundAddress;
    public int BoundPort => _boundPort;
    public string BoundUrl => _boundAddress.AddressFamily == AddressFamily.InterNetworkV6
        ? $"http://[{_boundAddress}]:{_boundPort}/"
        : $"http://{_boundAddress}:{_boundPort}/";

    public GsiHttpServer(
        GsiHttpServerOptions options,
        Action<JsonElement> onValidPayload,
        Action<string>? logWarning = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _onValidPayload = onValidPayload ?? throw new ArgumentNullException(nameof(onValidPayload));
        _logWarning = logWarning;

        if (_options.Port is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "GSI port must be in range 0..65535.");

        if (_options.MaxBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxBodyBytes must be positive.");

        if (_options.RequireAuthToken && string.IsNullOrWhiteSpace(_options.ExpectedAuthToken))
            throw new ArgumentException("An authentication token is required unless authentication is explicitly disabled.", nameof(options));

        _expectedTokenSha256 = SHA256.HashData(Encoding.UTF8.GetBytes(_options.ExpectedAuthToken ?? string.Empty));
        _connectionSlots = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentConnections));
    }

    public static IPAddress ResolveAndValidateBindAddress(string host, bool allowNonLoopback)
    {
        if (string.IsNullOrWhiteSpace(host))
            return IPAddress.Loopback;

        string trimmed = host.Trim();
        IPAddress ip;

        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            ip = IPAddress.Loopback;
        }
        else if (!IPAddress.TryParse(trimmed, out IPAddress? parsed))
        {
            throw new ArgumentException($"Invalid bind host '{host}'. Use '127.0.0.1', 'localhost', or a valid IP address.", nameof(host));
        }
        else
        {
            ip = parsed;
        }

        if (!IPAddress.IsLoopback(ip) && !allowNonLoopback)
        {
            throw new InvalidOperationException(
                $"Refusing to bind GSI HTTP server to non-loopback address '{ip}'. " +
                "Pass --allow-non-loopback (or set allowNonLoopback: true) to allow external interfaces.");
        }

        return ip;
    }

    public void Start()
    {
        if (_listener != null)
            return;

        _boundAddress = ResolveAndValidateBindAddress(_options.BindHost, _options.AllowNonLoopback);
        _listener = new TcpListener(_boundAddress, _options.Port);
        _listener.Start();
        _boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (_listener == null)
        {
            Start();
        }

        var inFlight = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }

                await _connectionSlots.WaitAsync(ct).ConfigureAwait(false);
                Task task = HandleClientWithSlotReleaseAsync(client, ct);
                lock (inFlight)
                {
                    inFlight.RemoveAll(static t => t.IsCompleted);
                    inFlight.Add(task);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        finally
        {
            StopListener();
            Task[] remaining;
            lock (inFlight)
            {
                remaining = inFlight.ToArray();
            }

            if (remaining.Length > 0)
            {
                try
                {
                    await Task.WhenAny(Task.WhenAll(remaining), Task.Delay(1000)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    private async Task HandleClientWithSlotReleaseAsync(TcpClient client, CancellationToken serverCt)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                await HandleClientAsync(client, serverCt).ConfigureAwait(false);
            }
        }
        catch
        {
            // Isolate individual client socket errors
        }
        finally
        {
            _connectionSlots.Release();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        reqCts.CancelAfter(_options.ReadTimeoutMs);
        CancellationToken ct = reqCts.Token;

        using NetworkStream stream = client.GetStream();
        var reader = new BufferedStreamReader(stream, _options.MaxHeaderBytes);

        HttpHeaderParseResult headerResult = await ReadHeadersAsync(reader, ct).ConfigureAwait(false);
        if (headerResult.ErrorStatusCode != 0)
        {
            await SendResponseAsync(stream, headerResult.ErrorStatusCode, headerResult.ErrorReason, null, ct).ConfigureAwait(false);
            return;
        }

        if (!string.Equals(headerResult.Method, "POST", StringComparison.Ordinal))
        {
            await SendResponseAsync(stream, 405, "Method Not Allowed", "Allow: POST\r\n", ct).ConfigureAwait(false);
            return;
        }

        if (headerResult.ExpectContinue)
        {
            byte[] cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(cont, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        if (headerResult.ContentLength > _options.MaxBodyBytes)
        {
            await SendResponseAsync(stream, 413, "Payload Too Large", null, ct).ConfigureAwait(false);
            return;
        }

        BodyReadResult bodyResult;
        if (headerResult.IsChunked)
        {
            bodyResult = await ReadChunkedBodyAsync(reader, _options.MaxBodyBytes, ct).ConfigureAwait(false);
        }
        else if (headerResult.HasContentLength)
        {
            bodyResult = await ReadFixedBodyAsync(reader, (int)headerResult.ContentLength, ct).ConfigureAwait(false);
        }
        else
        {
            await SendResponseAsync(stream, 411, "Length Required", null, ct).ConfigureAwait(false);
            return;
        }

        if (bodyResult.ErrorStatusCode != 0)
        {
            await SendResponseAsync(stream, bodyResult.ErrorStatusCode, bodyResult.ErrorReason, null, ct).ConfigureAwait(false);
            return;
        }

        if (bodyResult.Body.Length == 0)
        {
            await SendResponseAsync(stream, 400, "Bad Request", null, ct).ConfigureAwait(false);
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bodyResult.Body);
        }
        catch (JsonException ex)
        {
            _logWarning?.Invoke($"Rejected malformed GSI JSON payload: {ex.Message}");
            await SendResponseAsync(stream, 400, "Bad Request", null, ct).ConfigureAwait(false);
            return;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                await SendResponseAsync(stream, 400, "Bad Request", null, ct).ConfigureAwait(false);
                return;
            }

            if (_options.RequireAuthToken)
            {
                AuthCheckResult auth = ValidateAuthToken(doc.RootElement);
                if (auth == AuthCheckResult.Missing)
                {
                    await SendResponseAsync(stream, 401, "Unauthorized", null, ct).ConfigureAwait(false);
                    return;
                }

                if (auth == AuthCheckResult.Invalid)
                {
                    await SendResponseAsync(stream, 403, "Forbidden", null, ct).ConfigureAwait(false);
                    return;
                }
            }

            try
            {
                lock (_handlerLock)
                {
                    _onValidPayload(doc.RootElement);
                }
            }
            catch (Exception ex)
            {
                _logWarning?.Invoke($"Error processing GSI state: {ex.Message}");
                await SendResponseAsync(stream, 500, "Internal Server Error", null, ct).ConfigureAwait(false);
                return;
            }
        }

        await SendResponseAsync(stream, 200, "OK", null, ct).ConfigureAwait(false);
    }

    private AuthCheckResult ValidateAuthToken(JsonElement root)
    {
        if (!root.TryGetProperty("auth", out JsonElement authObj) ||
            authObj.ValueKind != JsonValueKind.Object ||
            !authObj.TryGetProperty("token", out JsonElement tokenProp) ||
            tokenProp.ValueKind != JsonValueKind.String)
        {
            return AuthCheckResult.Missing;
        }

        string? provided = tokenProp.GetString();
        if (string.IsNullOrEmpty(provided))
            return AuthCheckResult.Missing;

        byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        return CryptographicOperations.FixedTimeEquals(providedHash, _expectedTokenSha256)
            ? AuthCheckResult.Valid
            : AuthCheckResult.Invalid;
    }

    private async Task<HttpHeaderParseResult> ReadHeadersAsync(BufferedStreamReader reader, CancellationToken ct)
    {
        int totalHeaderBytes = 0;

        string? requestLine = await reader.ReadLineAsync(_options.MaxHeaderBytes, ct).ConfigureAwait(false);
        if (requestLine == null)
            return HttpHeaderParseResult.Error(400, "Bad Request");

        totalHeaderBytes += requestLine.Length + 2;
        if (totalHeaderBytes > _options.MaxHeaderBytes)
            return HttpHeaderParseResult.Error(431, "Request Header Fields Too Large");

        string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            return HttpHeaderParseResult.Error(400, "Bad Request");

        string method = parts[0];
        bool hasContentLength = false;
        long contentLength = 0;
        bool isChunked = false;
        bool expectContinue = false;

        while (true)
        {
            int remaining = _options.MaxHeaderBytes - totalHeaderBytes;
            if (remaining <= 0)
                return HttpHeaderParseResult.Error(431, "Request Header Fields Too Large");

            string? line = await reader.ReadLineAsync(remaining, ct).ConfigureAwait(false);
            if (line == null)
                return HttpHeaderParseResult.Error(400, "Bad Request");

            totalHeaderBytes += line.Length + 2;
            if (line.Length == 0)
                break;

            int colon = line.IndexOf(':');
            if (colon <= 0)
                return HttpHeaderParseResult.Error(400, "Bad Request");

            string name = line.Substring(0, colon).Trim();
            string value = line.Substring(colon + 1).Trim();

            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long parsedLen) || parsedLen < 0)
                    return HttpHeaderParseResult.Error(400, "Bad Request");

                if (hasContentLength && contentLength != parsedLen)
                    return HttpHeaderParseResult.Error(400, "Bad Request");

                hasContentLength = true;
                contentLength = parsedLen;
            }
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    isChunked = true;
            }
            else if (name.Equals("Expect", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
                    expectContinue = true;
            }
        }

        return new HttpHeaderParseResult(method, hasContentLength, contentLength, isChunked, expectContinue, 0, string.Empty);
    }

    private static async Task<BodyReadResult> ReadFixedBodyAsync(BufferedStreamReader reader, int contentLength, CancellationToken ct)
    {
        if (contentLength == 0)
            return BodyReadResult.Ok(Array.Empty<byte>());

        byte[] buffer = new byte[contentLength];
        int offset = 0;
        while (offset < contentLength)
        {
            int read = await reader.ReadBytesAsync(buffer.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (read <= 0)
                return BodyReadResult.Error(400, "Bad Request");
            offset += read;
        }

        return BodyReadResult.Ok(buffer);
    }

    private static async Task<BodyReadResult> ReadChunkedBodyAsync(BufferedStreamReader reader, int maxBodyBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] chunkScratch = new byte[4096];

        while (true)
        {
            string? sizeLine = await reader.ReadLineAsync(128, ct).ConfigureAwait(false);
            if (sizeLine == null)
                return BodyReadResult.Error(400, "Bad Request");

            int semi = sizeLine.IndexOf(';');
            string hexSize = (semi >= 0 ? sizeLine.Substring(0, semi) : sizeLine).Trim();
            if (!int.TryParse(hexSize, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int chunkSize) || chunkSize < 0)
                return BodyReadResult.Error(400, "Bad Request");

            if (chunkSize == 0)
            {
                // Consume trailing headers until blank line
                while (true)
                {
                    string? trailer = await reader.ReadLineAsync(1024, ct).ConfigureAwait(false);
                    if (trailer == null || trailer.Length == 0)
                        break;
                }
                break;
            }

            if (ms.Length + chunkSize > maxBodyBytes)
                return BodyReadResult.Error(413, "Payload Too Large");

            int remaining = chunkSize;
            while (remaining > 0)
            {
                int toRead = Math.Min(remaining, chunkScratch.Length);
                int read = await reader.ReadBytesAsync(chunkScratch.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read <= 0)
                    return BodyReadResult.Error(400, "Bad Request");

                ms.Write(chunkScratch, 0, read);
                remaining -= read;
            }

            string? crlf = await reader.ReadLineAsync(4, ct).ConfigureAwait(false);
            if (crlf == null || crlf.Length != 0)
                return BodyReadResult.Error(400, "Bad Request");
        }

        return BodyReadResult.Ok(ms.ToArray());
    }

    private static async Task SendResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string? extraHeaders,
        CancellationToken ct)
    {
        string response = $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n{extraHeaders ?? string.Empty}Content-Length: 0\r\nConnection: close\r\n\r\n";
        byte[] bytes = Encoding.ASCII.GetBytes(response);
        try
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            try { stream.Socket.Shutdown(SocketShutdown.Send); } catch { }
        }
        catch
        {
        }
    }

    private void StopListener()
    {
        var listener = Interlocked.Exchange(ref _listener, null);
        try { listener?.Stop(); } catch { }
    }

    public ValueTask DisposeAsync()
    {
        StopListener();
        _connectionSlots.Dispose();
        return ValueTask.CompletedTask;
    }

    private enum AuthCheckResult
    {
        Valid = 0,
        Missing = 1,
        Invalid = 2
    }

    private readonly record struct HttpHeaderParseResult(
        string Method,
        bool HasContentLength,
        long ContentLength,
        bool IsChunked,
        bool ExpectContinue,
        int ErrorStatusCode,
        string ErrorReason)
    {
        public static HttpHeaderParseResult Error(int code, string reason) =>
            new(string.Empty, false, 0, false, false, code, reason);
    }

    private readonly record struct BodyReadResult(byte[] Body, int ErrorStatusCode, string ErrorReason)
    {
        public static BodyReadResult Ok(byte[] body) => new(body, 0, string.Empty);
        public static BodyReadResult Error(int code, string reason) => new(Array.Empty<byte>(), code, reason);
    }

    /// <summary>
    /// Minimal buffered byte reader that separates HTTP CRLF header lines from binary/UTF-8 body bytes cleanly.
    /// </summary>
    private sealed class BufferedStreamReader
    {
        private readonly Stream _stream;
        private readonly byte[] _buffer;
        private int _pos;
        private int _len;

        public BufferedStreamReader(Stream stream, int bufferCapacity)
        {
            _stream = stream;
            _buffer = new byte[Math.Clamp(bufferCapacity, 1024, 8192)];
        }

        public async Task<string?> ReadLineAsync(int maxLength, CancellationToken ct)
        {
            var sb = new StringBuilder(64);
            while (true)
            {
                if (_pos >= _len)
                {
                    _len = await _stream.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                    _pos = 0;
                    if (_len == 0)
                        return sb.Length > 0 ? sb.ToString().TrimEnd('\r') : null;
                }

                byte b = _buffer[_pos++];
                if (b == (byte)'\n')
                {
                    if (sb.Length > 0 && sb[^1] == '\r')
                        sb.Length--;
                    return sb.ToString();
                }

                if (sb.Length >= maxLength)
                    return null;

                sb.Append((char)b);
            }
        }

        public async Task<int> ReadBytesAsync(Memory<byte> dest, CancellationToken ct)
        {
            int available = _len - _pos;
            if (available > 0)
            {
                int copy = Math.Min(available, dest.Length);
                _buffer.AsSpan(_pos, copy).CopyTo(dest.Span);
                _pos += copy;
                return copy;
            }

            return await _stream.ReadAsync(dest, ct).ConfigureAwait(false);
        }
    }
}
