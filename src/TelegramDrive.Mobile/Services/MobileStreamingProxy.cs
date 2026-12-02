using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Loopback HTTP/1.1 streaming proxy on 127.0.0.1 supporting HTTP 206 Partial Content for Android media playback.
/// Streams directly from locally pinned files when available, or decrypts 256 KB slices on demand.
/// </summary>
public sealed class MobileStreamingProxy : IAsyncDisposable
{
    private const int StreamSliceSize = 256 * 1024;

    private readonly IDriveRepository _repository;
    private readonly IDriveService _driveService;
    private readonly ILogger<MobileStreamingProxy> _logger;
    private readonly IOfflinePinService? _offlinePinService;
    private readonly int _configuredPort;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public bool IsRunning => _listener is not null;

    public int Port { get; private set; }

    public string AuthToken { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public MobileStreamingProxy(
        IDriveRepository repository,
        IDriveService driveService,
        ILogger<MobileStreamingProxy> logger,
        IOfflinePinService? offlinePinService = null,
        int port = 0)
    {
        _repository = repository;
        _driveService = driveService;
        _logger = logger;
        _offlinePinService = offlinePinService;
        _configuredPort = port;
    }

    public string BuildStreamUrl(Guid nodeId) =>
        $"http://127.0.0.1:{Port}/stream/{nodeId}?token={AuthToken}";

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_listener is not null)
            {
                return;
            }

            _listener = new TcpListener(IPAddress.Loopback, _configuredPort);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token), _cts.Token);
            _logger.LogInformation("Mobile streaming proxy listening on http://127.0.0.1:{Port}/", Port);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_listener is null)
            {
                return;
            }

            try
            {
                _cts?.Cancel();
                _listener.Stop();
                if (_acceptLoop is not null)
                {
                    await _acceptLoop.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
            finally
            {
                _listener = null;
                _cts?.Dispose();
                _cts = null;
                _acceptLoop = null;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                client?.Dispose();
                break;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                client?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                client?.Dispose();
                _logger.LogWarning(ex, "Accept error in mobile streaming proxy.");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (NetworkStream stream = client.GetStream())
        {
            try
            {
                HttpRequestInfo? req = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                if (req is null)
                {
                    return;
                }

                if (req.Method is not ("GET" or "HEAD"))
                {
                    await WriteErrorResponseAsync(stream, 405, "Method Not Allowed", ct).ConfigureAwait(false);
                    return;
                }

                if (!TryParseStreamTarget(req.Target, out Guid nodeId, out string? token))
                {
                    await WriteErrorResponseAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
                    return;
                }

                if (!CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(token ?? string.Empty),
                        Encoding.UTF8.GetBytes(AuthToken)))
                {
                    await WriteErrorResponseAsync(stream, 401, "Unauthorized", ct).ConfigureAwait(false);
                    return;
                }

                DriveNode? node = await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false);
                if (node is null || node.IsFolder)
                {
                    await WriteErrorResponseAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
                    return;
                }

                string? localFilePath = await TryResolvePinnedFilePathAsync(node.Id, ct).ConfigureAwait(false);
                long totalSize = localFilePath is not null
                    ? new FileInfo(localFilePath).Length
                    : node.Size;

                bool hasRange = req.Headers.TryGetValue("Range", out string? rangeHeader);
                long start = 0;
                long end = totalSize > 0 ? totalSize - 1 : -1;

                if (hasRange)
                {
                    if (totalSize == 0 || !TryParseByteRange(rangeHeader!, totalSize, out start, out end))
                    {
                        await WriteHeaderAsync(
                            stream,
                            "HTTP/1.1 416 Range Not Satisfiable",
                            new Dictionary<string, string>
                            {
                                ["Content-Range"] = $"bytes */{totalSize}",
                                ["Content-Length"] = "0",
                                ["Connection"] = "close"
                            },
                            ct).ConfigureAwait(false);
                        return;
                    }
                }

                long contentLength = totalSize == 0 ? 0 : end - start + 1;
                string statusLine = hasRange ? "HTTP/1.1 206 Partial Content" : "HTTP/1.1 200 OK";
                var responseHeaders = new Dictionary<string, string>
                {
                    ["Accept-Ranges"] = "bytes",
                    ["Content-Type"] = MediaFileClassifier.GetMimeType(node.Name),
                    ["Content-Length"] = contentLength.ToString(CultureInfo.InvariantCulture),
                    ["Connection"] = "close"
                };

                if (hasRange)
                {
                    responseHeaders["Content-Range"] = $"bytes {start}-{end}/{totalSize}";
                }

                await WriteHeaderAsync(stream, statusLine, responseHeaders, ct).ConfigureAwait(false);

                if (req.Method == "HEAD" || contentLength == 0)
                {
                    return;
                }

                if (localFilePath is not null)
                {
                    bool streamedLocally = await TryStreamLocalFileRangeAsync(
                        stream,
                        localFilePath,
                        start,
                        contentLength,
                        ct).ConfigureAwait(false);

                    if (streamedLocally)
                    {
                        return;
                    }
                }

                await StreamRangeBodyAsync(stream, node.Id, start, contentLength, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
                // Normal when media player seeks and closes previous range socket.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error serving mobile stream request.");
            }
        }
    }

    private async Task<string?> TryResolvePinnedFilePathAsync(Guid nodeId, CancellationToken ct)
    {
        if (_offlinePinService is null)
        {
            return null;
        }

        try
        {
            string? path = await _offlinePinService.TryGetLocalFilePathAsync(nodeId, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return path;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Offline pin lookup failed for node {NodeId}; falling back to remote stream.", nodeId);
        }

        return null;
    }

    private async Task<bool> TryStreamLocalFileRangeAsync(
        Stream responseStream,
        string localFilePath,
        long start,
        long length,
        CancellationToken ct)
    {
        FileStream fileStream;
        try
        {
            fileStream = new FileStream(
                localFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: StreamSliceSize,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            // Unpinned concurrently before first byte was written; fall back to remote streaming.
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        await using (fileStream.ConfigureAwait(false))
        {
            fileStream.Seek(start, SeekOrigin.Begin);

            long remaining = length;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamSliceSize);
            try
            {
                while (remaining > 0 && !ct.IsCancellationRequested)
                {
                    int toRead = (int)Math.Min(StreamSliceSize, remaining);
                    int read = await fileStream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await responseStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    remaining -= read;
                }

                await responseStream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        return true;
    }

    private async Task StreamRangeBodyAsync(
        Stream responseStream,
        Guid nodeId,
        long start,
        long length,
        CancellationToken ct)
    {
        long remaining = length;
        long offset = start;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamSliceSize);
        try
        {
            while (remaining > 0 && !ct.IsCancellationRequested)
            {
                int toRead = (int)Math.Min(StreamSliceSize, remaining);
                int read = await _driveService
                    .ReadRangeAsync(nodeId, offset, buffer.AsMemory(0, toRead), TransferPriority.Streaming, ct)
                    .ConfigureAwait(false);

                if (read <= 0)
                {
                    break;
                }

                await responseStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                offset += read;
                remaining -= read;
            }

            await responseStream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<HttpRequestInfo?> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        var headerBytes = new MemoryStream();
        byte[] single = new byte[1];
        int matchState = 0;

        while (headerBytes.Length < 16384)
        {
            int n = await stream.ReadAsync(single, ct).ConfigureAwait(false);
            if (n == 0)
            {
                return null;
            }

            byte b = single[0];
            headerBytes.WriteByte(b);

            matchState = (matchState, b) switch
            {
                (0, (byte)'\r') => 1,
                (1, (byte)'\n') => 2,
                (2, (byte)'\r') => 3,
                (3, (byte)'\n') => 4,
                (_, (byte)'\r') => 1,
                _ => 0
            };

            if (matchState == 4)
            {
                break;
            }
        }

        string raw = Encoding.ASCII.GetString(headerBytes.ToArray());
        string[] lines = raw.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        string[] requestLine = lines[0].Split(' ', 3);
        if (requestLine.Length < 2)
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                string key = lines[i][..colon].Trim();
                string val = lines[i][(colon + 1)..].Trim();
                headers[key] = val;
            }
        }

        return new HttpRequestInfo(requestLine[0].ToUpperInvariant(), requestLine[1], headers);
    }

    private static bool TryParseStreamTarget(string target, out Guid nodeId, out string? token)
    {
        nodeId = Guid.Empty;
        token = null;

        int qIdx = target.IndexOf('?');
        string path = qIdx >= 0 ? target[..qIdx] : target;
        string query = qIdx >= 0 ? target[(qIdx + 1)..] : string.Empty;

        const string prefix = "/stream/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string idPart = path[prefix.Length..].Trim('/');
        if (!Guid.TryParse(idPart, out nodeId))
        {
            return false;
        }

        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0 && string.Equals(pair[..eq], "token", StringComparison.OrdinalIgnoreCase))
            {
                token = Uri.UnescapeDataString(pair[(eq + 1)..]);
                break;
            }
        }

        return true;
    }

    internal static bool TryParseByteRange(string headerValue, long totalSize, out long start, out long end)
    {
        start = 0;
        end = totalSize - 1;

        if (!headerValue.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string spec = headerValue["bytes=".Length..].Trim();
        if (spec.Contains(','))
        {
            spec = spec.Split(',')[0].Trim();
        }

        int dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }

        string startPart = spec[..dash].Trim();
        string endPart = spec[(dash + 1)..].Trim();

        if (string.IsNullOrEmpty(startPart))
        {
            if (!long.TryParse(endPart, NumberStyles.None, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0)
            {
                return false;
            }

            start = Math.Max(0, totalSize - suffix);
            end = totalSize - 1;
            return true;
        }

        if (!long.TryParse(startPart, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start >= totalSize)
        {
            return false;
        }

        if (string.IsNullOrEmpty(endPart))
        {
            end = totalSize - 1;
            return true;
        }

        if (!long.TryParse(endPart, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end < start)
        {
            return false;
        }

        if (end >= totalSize)
        {
            end = totalSize - 1;
        }

        return true;
    }

    private static async Task WriteErrorResponseAsync(Stream stream, int code, string reason, CancellationToken ct)
    {
        await WriteHeaderAsync(
            stream,
            $"HTTP/1.1 {code} {reason}",
            new Dictionary<string, string>
            {
                ["Content-Length"] = "0",
                ["Connection"] = "close"
            },
            ct).ConfigureAwait(false);
    }

    private static async Task WriteHeaderAsync(
        Stream stream,
        string statusLine,
        Dictionary<string, string> headers,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append(statusLine).Append("\r\n");
        foreach (KeyValuePair<string, string> kv in headers)
        {
            sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        }
        sb.Append("\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }

    private sealed record HttpRequestInfo(string Method, string Target, Dictionary<string, string> Headers);
}
