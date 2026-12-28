using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cloud;

/// <summary>Where the map upload server listens.</summary>
public sealed record CloudUploadOptions
{
    public IPAddress Bind { get; init; } = IPAddress.Any;

    /// <summary>HTTPS port for uploads. 0 picks a free port. Dreame-local uses 8443.</summary>
    public int Port { get; init; } = 8443;

    /// <summary>Plain HTTP port, where uploads work too. 0 picks a free port. Dreame-local uses 19980.</summary>
    public int HttpPort { get; init; } = 19980;

    /// <summary>Where upload URLs point: a LAN address or a host name. Empty means the URLs use the address the robot connected to.</summary>
    public string Host { get; init; } = "";

    /// <summary>http or https. The robot checks the certificate the same way as for the broker.</summary>
    public string Scheme { get; init; } = "http";

    /// <summary>Connections at the same time; the rest are turned away.</summary>
    public int MaxConnections { get; init; } = 8;

    /// <summary>The largest upload taken, in bytes. Map files are tens of kilobytes.</summary>
    public long MaxUpload { get; init; } = 64L * 1024 * 1024;

    /// <summary>How long one connection may take to send a whole upload.</summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The most the uploads folder may grow to, in bytes. Oldest files go first.</summary>
    public long MaxTotal { get; init; } = 512L * 1024 * 1024;
}

/// <summary>
/// Receives what a cloud robot uploads: map files and logs, on the presigned
/// URLs the stand-in answers with. The robot probes each URL with GET, HEAD or
/// OPTIONS first and gives up on a 405, so every method is answered.
///
/// Uploads are stored under <c>&lt;data dir&gt;/uploads/&lt;path&gt;</c>, in the
/// <c>ali_dreame/&lt;uid&gt;/&lt;did&gt;/&lt;index&gt;</c> layout Dreame-local uses. Inferred
/// from Dreame-local's recordings; whether the robot ever uploads to a
/// plain-HTTP URL has not been checked here.
/// </summary>
internal sealed class CloudUploadServer : IAsyncDisposable
{
    private readonly CloudUploadOptions _options;
    private readonly CloudCertificate _certificate;
    private readonly string _root;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _tasks = [];
    private readonly SemaphoreSlim _slots;
    private Socket? _secure;
    private Socket? _plain;

    public CloudUploadServer(CloudUploadOptions options, CloudCertificate certificate, string dataDir, ILogger log)
    {
        _options = options;
        _certificate = certificate;
        _root = Path.Combine(dataDir, "uploads");
        _log = log;
        _slots = new SemaphoreSlim(options.MaxConnections);
    }

    public int Port { get; private set; }

    public int HttpPort { get; private set; }

    /// <summary>
    /// What upload URLs are built from, for a robot that connected to
    /// <paramref name="local"/>. Empty when the listener for the scheme is off.
    /// </summary>
    public string BaseFor(IPAddress local)
    {
        var https = _options.Scheme.Trim().Equals("https", StringComparison.OrdinalIgnoreCase);
        var port = https ? Port : HttpPort;
        if (port <= 0)
        {
            return "";
        }

        var host = string.IsNullOrWhiteSpace(_options.Host) ? local.ToString() : _options.Host;
        return $"{(https ? "https" : "http")}://{host}:{port}";
    }

    /// <summary>
    /// Starts each listener independently; a port of 0 picks a free port and a
    /// negative port disables that listener. A failure closes what already
    /// started and rethrows, so a half-started server never leaks.
    /// </summary>
    public void Start()
    {
        try
        {
            if (_options.Port >= 0)
            {
                _secure = Listen(_options.Port);
                Port = ((IPEndPoint)_secure.LocalEndPoint!).Port;
                _tasks.Add(AcceptAsync(_secure, secure: true));
            }

            if (_options.HttpPort >= 0)
            {
                _plain = Listen(_options.HttpPort);
                HttpPort = ((IPEndPoint)_plain.LocalEndPoint!).Port;
                _tasks.Add(AcceptAsync(_plain, secure: false));
            }
        }
        catch
        {
            _secure?.Dispose();
            _plain?.Dispose();
            _secure = null;
            _plain = null;
            Port = HttpPort = 0;
            throw;
        }

        _log.LogInformation("Cloud stand-in: upload server on {Secure} (HTTPS) and {Plain} (HTTP)", Port, HttpPort);
    }

    private Socket Listen(int port)
    {
        var listener = new Socket(_options.Bind.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(_options.Bind, port));
        listener.Listen(16);
        return listener;
    }

    private async Task AcceptAsync(Socket listener, bool secure)
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // One bad accept must not stop the server for good: URLs are
                // still handed out, so wait a moment and try again.
                if (_stop.IsCancellationRequested)
                {
                    return;
                }

                _log.LogDebug("Upload accept failed: {Message}; retrying", ex.Message);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            if (!await _slots.WaitAsync(0, _stop.Token).ConfigureAwait(false))
            {
                _log.LogDebug("Upload server is busy; a connection was turned away");
                client.Dispose();
                continue;
            }

            _ = HandleAsync(client, secure);
        }
    }

    private async Task HandleAsync(Socket client, bool secure)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(_options.ReadTimeout);
            Stream stream;
            if (secure)
            {
                var ssl = new SslStream(new NetworkStream(client, ownsSocket: true), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = _certificate.Context,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        ClientCertificateRequired = false,
                    }, limit.Token).ConfigureAwait(false);
                stream = ssl;
            }
            else
            {
                stream = new NetworkStream(client, ownsSocket: true);
            }

            await using var _ = stream;

            var request = await ReadRequestAsync(stream, limit.Token).ConfigureAwait(false);
            if (request is null)
            {
                return;
            }

            if (request.Method is "PUT" or "POST")
            {
                if (!request.HasLength)
                {
                    // Chunked bodies are not decoded; ask for a length instead of
                    // answering 200 and storing nothing.
                    await WriteResponseAsync(stream, 411, "length required").ConfigureAwait(false);
                    return;
                }

                if (request.ContentLength == 0)
                {
                    await WriteResponseAsync(stream, 200, "ok").ConfigureAwait(false);
                    return;
                }

                if (request.ContentLength > _options.MaxUpload)
                {
                    await WriteResponseAsync(stream, 413, "too large").ConfigureAwait(false);
                    return;
                }

                if (await StoreAsync(request, stream, request.Leftover, limit.Token).ConfigureAwait(false))
                {
                    _log.LogInformation("Upload saved: {Path} ({Bytes} bytes)", request.Path, request.ContentLength);
                    await WriteResponseAsync(stream, 200, "ok").ConfigureAwait(false);
                }
                else
                {
                    await WriteResponseAsync(stream, 400, "incomplete").ConfigureAwait(false);
                }

                return;
            }

            await WriteResponseAsync(stream, 200, "ok").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException)
        {
            _log.LogDebug("Upload connection ended: {Message}", ex.Message);
        }
        finally
        {
            _slots.Release();
            client.Dispose();
        }
    }

    private sealed record Request(string Method, string Path, long ContentLength, byte[] Leftover, bool HasLength);

    private static async Task<Request?> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var read = 0;
        while (read < buffer.Length)
        {
            var got = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (got == 0)
            {
                return null;
            }

            read += got;
            var text = Encoding.ASCII.GetString(buffer, 0, read);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        var text2 = Encoding.ASCII.GetString(buffer, 0, read);
        var headEnd = text2.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headEnd < 0)
        {
            return null;
        }

        var head = text2[..headEnd];
        var leftover = buffer.AsSpan(headEnd + 4, read - (headEnd + 4)).ToArray();
        var line = head.Split("\r\n", StringSplitOptions.None)[0].Split(' ');
        if (line.Length < 2)
        {
            return null;
        }

        var length = 0L;
        var hasLength = false;
        foreach (var header in head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(header.AsSpan("Content-Length:".Length).Trim(), out var value))
            {
                length = value;
                hasLength = true;
            }
        }

        return new Request(line[0], line[1], length, leftover, hasLength);
    }

    private async Task<bool> StoreAsync(Request request, Stream stream, byte[] leftover, CancellationToken cancellationToken)
    {
        var name = request.Path.Split('?')[0].TrimStart('/').Replace("..", "_", StringComparison.Ordinal);
        if (name.Length == 0 || name == "__selftest")
        {
            return false;
        }

        var target = Path.GetFullPath(Path.Combine(_root, name));
        if (!target.StartsWith(Path.GetFullPath(_root) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".part";
        var complete = false;
        try
        {
            await using var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None);
            var remaining = request.ContentLength;
            if (leftover.Length > 0)
            {
                var take = Math.Min(leftover.Length, (int)remaining);
                await file.WriteAsync(leftover.AsMemory(0, take)).ConfigureAwait(false);
                remaining -= take;
            }

            var buffer = new byte[65536];
            while (remaining > 0)
            {
                var got = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                if (got == 0)
                {
                    break;
                }

                await file.WriteAsync(buffer.AsMemory(0, got)).ConfigureAwait(false);
                remaining -= got;
            }

            complete = remaining == 0;
        }
        finally
        {
            if (!complete && File.Exists(temporary))
            {
                // The connection closed early, or the timeout hit: remove the
                // fragment, and keep the last good file.
                File.Delete(temporary);
            }
        }

        if (!complete)
        {
            return false;
        }

        File.Move(temporary, target, overwrite: true);
        Prune();
        return true;
    }

    /// <summary>Keeps the uploads folder under <see cref="CloudUploadOptions.MaxTotal"/>, oldest first.</summary>
    private void Prune()
    {
        try
        {
            var files = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .Where(info => info.Exists)
                .OrderBy(info => info.LastWriteTimeUtc)
                .ToList();
            var total = files.Sum(info => info.Length);
            foreach (var file in files)
            {
                if (total <= _options.MaxTotal)
                {
                    return;
                }

                total -= file.Length;
                file.Delete();
                _log.LogDebug("Upload pruned: {Path}", file.FullName);
            }
        }
        catch (IOException ex)
        {
            _log.LogDebug("Upload pruning failed: {Message}", ex.Message);
        }
    }

    private static async Task WriteResponseAsync(Stream stream, int status, string body)
    {
        var bytes = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\n" +
            "Allow: PUT, POST, GET, HEAD, OPTIONS\r\nConnection: close\r\n\r\n" + body);
        await stream.WriteAsync(bytes).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _secure?.Dispose();
        _plain?.Dispose();
        try
        {
            await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        _stop.Dispose();
        _slots.Dispose();
    }
}
