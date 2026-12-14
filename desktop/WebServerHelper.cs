using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AeroVerseDesktop;

/// <summary>
/// 局域网 HTTP 服务端（原生 TcpListener，普通用户也能监听，无需管理员/URL ACL）。
/// GET / 返回上传页，POST /upload 接收照片字节并交给 MtpHelper 保存 + 生成缩略图。
/// </summary>
public static class WebServerHelper
{
    private const int PortStart = 8080;
    private const int PortEnd = 8090;
    private const int MaxUploadBytes = 50 * 1024 * 1024; // 单次上传上限 50MB，防大请求撑爆内存
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private static readonly object Sync = new();
    private static TcpListener? _listener;
    private static TcpListener? _lanListener;
    private static CancellationTokenSource? _cts;

    public static int Port { get; private set; } = -1;
    public static int LanPort { get; private set; } = -1;
    public static string LocalIp { get; private set; } = "127.0.0.1";
    public static bool FellBack { get; private set; }
    public static bool IsRunning { get; private set; }
    public static string ErrorMessage { get; private set; } = "";
    public static string BaseUrl => IsRunning ? $"http://127.0.0.1:{Port}" : "";
    /// <summary>本次运行的随机穿透访问令牌，仅扫码携带 ?t=... 的手机可通过公网隧道上传。</summary>
    public static string SessionToken { get; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>实时返回当前服务地址（默认本机回环，供桌面端内部请求使用）。</summary>
    public static string GetFreshBaseUrl()
    {
        if (!IsRunning) return "";
        return $"http://127.0.0.1:{Port}";
    }

    /// <summary>照片上传完成时触发；参数是给前端 PostWebMessageAsJson 用的 JSON。</summary>
    public static event Action<string>? PhotoReceived;

    /// <summary>
    /// 启动本机回环监听（127.0.0.1）：
    /// 绝不会在全新 Windows 机器上触发「Windows 安全中心防火墙警报」或 UAC 提权弹窗，
    /// 同时 100% 支持桌面端高速本地导入、缓存列表读取与跨网 HTTPS 穿透。
    /// </summary>
    public static void StartListenerOnly()
    {
        lock (Sync)
        {
            if (IsRunning) return;
            StopLocked();
            ErrorMessage = "";
            LocalIp = "127.0.0.1";
            FellBack = false;
            Port = -1;
            LanPort = -1;
            _listener = null;
            _lanListener = null;

            string? lastError = null;
            for (int port = PortStart; port <= PortEnd; port++)
            {
                try
                {
                    var listener = new TcpListener(IPAddress.Loopback, port);
                    listener.Start();
                    _listener = listener;
                    Port = port;
                    FellBack = port != PortStart;
                    break;
                }
                catch (SocketException ex)
                {
                    lastError = ex.Message;
                }
            }

            if (_listener == null)
            {
                // 8080~8090 全部被占用时，回退让系统分配任意可用回环端口，确保任意环境下都能正常启动
                try
                {
                    var fallbackListener = new TcpListener(IPAddress.Loopback, 0);
                    fallbackListener.Start();
                    _listener = fallbackListener;
                    Port = ((IPEndPoint)fallbackListener.LocalEndpoint).Port;
                    FellBack = true;
                }
                catch (SocketException ex)
                {
                    lastError = ex.Message;
                }
            }

            if (_listener == null)
            {
                ErrorMessage = $"端口 {PortStart}~{PortEnd} 及系统随机端口均不可用（{lastError ?? "未知原因"}）";
                return;
            }

            _cts = new CancellationTokenSource();
            IsRunning = true;

            TcpListener listenerRef = _listener;
            CancellationToken ct = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listenerRef, ct));
        }
    }

    /// <summary>
    /// 仅在用户主动切换到「局域网直连」Tab 时按需开启局域网监听（绝不触发 UAC 提权）。
    /// </summary>
    public static void EnsureLanListenerStarted()
    {
        lock (Sync)
        {
            if (!IsRunning || _lanListener != null || _cts == null) return;

            for (int port = PortStart; port <= PortEnd; port++)
            {
                if (port == Port) continue;
                try
                {
                    var lan = new TcpListener(IPAddress.Any, port);
                    lan.Start();
                    _lanListener = lan;
                    LanPort = port;
                    CancellationToken ct = _cts.Token;
                    _ = Task.Run(() => AcceptLoopAsync(lan, ct));
                    return;
                }
                catch (SocketException)
                {
                }
            }
        }
    }

    public static void Stop()
    {
        lock (Sync)
        {
            StopLocked();
        }
    }

    private static void StopLocked()
    {
        IsRunning = false;
        Port = -1;
        LanPort = -1;
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _lanListener?.Stop(); } catch { }
        _listener = null;
        _lanListener = null;
        _cts = null;
    }

    private static async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = HandleClientAsync(client);
        }
    }

    private static async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        using (var timeoutCts = new CancellationTokenSource(RequestTimeout))
        {
            CancellationToken ct = timeoutCts.Token;
            try
            {
                client.NoDelay = true; // 禁用 Nagle 算法，消除小响应 40~200ms 延迟
                client.ReceiveBufferSize = 256 * 1024;
                client.SendBufferSize = 256 * 1024;
                using var stream = client.GetStream();

                (string header, byte[] leftover) = await ReadHeadersAsync(stream, ct).ConfigureAwait(false);
                if (header.Length == 0) return;

                string[] lines = header.Split("\r\n");
                if (lines.Length < 1) return;

                string[] requestParts = lines[0].Split(' ');
                if (requestParts.Length < 2) return;

                string method = requestParts[0].ToUpperInvariant();
                string pathAndQuery = requestParts[1];
                string path = pathAndQuery;
                string query = "";
                int q = pathAndQuery.IndexOf('?');
                if (q >= 0)
                {
                    path = pathAndQuery.Substring(0, q);
                    query = pathAndQuery.Substring(q + 1);
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (line.Length == 0) continue;
                    int c = line.IndexOf(':');
                    if (c > 0) headers[line.Substring(0, c).Trim()] = line.Substring(c + 1).Trim();
                }

                bool proxied = IsProxiedRequest(headers);
                string token = GetQueryParam(query, "t");

                if (method == "GET" && path == "/favicon.ico")
                {
                    await WriteResponseAsync(stream, 204, "text/plain; charset=utf-8", Array.Empty<byte>(), ct).ConfigureAwait(false);
                }
                else if (method == "HEAD" && (path == "/" || path == "/index.html" || path == "/upload"))
                {
                    await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Array.Empty<byte>(), ct).ConfigureAwait(false);
                }
                else if (method == "GET" && (path == "/" || path == "/index.html" || path == "/upload"))
                {
                    if (proxied && !string.Equals(token, SessionToken, StringComparison.Ordinal))
                    {
                        await WriteResponseAsync(stream, 403, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Forbidden: 请重新扫描桌面端二维码"), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(BuildUploadPage(proxied ? token : null, proxied)), ct).ConfigureAwait(false);
                    }
                }
                else if (method == "GET" && path == "/list")
                {
                    if (proxied)
                    {
                        await WriteResponseAsync(stream, 403, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Forbidden"), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(BuildPhotoListJson()), ct).ConfigureAwait(false);
                    }
                }
                else if (method == "POST" && path == "/upload")
                {
                    if (proxied && !string.Equals(token, SessionToken, StringComparison.Ordinal))
                    {
                        await WriteJsonAsync(stream, 403, "二维码已失效，请重新扫码", ct: ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await HandleUploadAsync(stream, headers, query, leftover, ct).ConfigureAwait(false);
                    }
                }
                else if (method == "OPTIONS")
                {
                    await WriteResponseAsync(stream, 204, "text/plain; charset=utf-8", Array.Empty<byte>(), ct).ConfigureAwait(false);
                }
                else
                {
                    await WriteResponseAsync(stream, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"), ct).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>读取到 "\\r\\n\\r\\n" 为止的请求头，并返回读到的多余字节（body 开头）。</summary>
    private static async Task<(string Header, byte[] Leftover)> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();

        while (true)
        {
            int n = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
            if (n <= 0) break;

            ms.Write(buffer, 0, n);
            byte[] data = ms.ToArray();

            int idx = FindDoubleCrlf(data);
            if (idx >= 0)
            {
                byte[] leftover = new byte[data.Length - (idx + 4)];
                Array.Copy(data, idx + 4, leftover, 0, leftover.Length);
                return (Encoding.ASCII.GetString(data, 0, idx), leftover);
            }

            if (data.Length > 64 * 1024) break;
        }

        return ("", Array.Empty<byte>());
    }

    private static int FindDoubleCrlf(byte[] data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10) return i;
        }
        return -1;
    }

    private static async Task HandleUploadAsync(NetworkStream stream, Dictionary<string, string> headers, string query, byte[] bodyStart, CancellationToken ct)
    {
        // 1) 一次性把整个请求体读完整：优先按 Content-Length 精确读取；若浏览器用了 chunked 则按块读。
        //    同时强制校验单次上传上限，防止超大请求撑爆内存。
        (byte[]? body, bool tooLarge) = await ReadRequestBodyAsync(stream, headers, bodyStart, ct).ConfigureAwait(false);
        if (tooLarge)
        {
            await WriteJsonAsync(stream, 413, "文件过大（单张上限 50MB）", ct: ct).ConfigureAwait(false);
            return;
        }
        if (body == null || body.Length == 0)
        {
            await WriteJsonAsync(stream, 400, "空内容", ct: ct).ConfigureAwait(false);
            return;
        }

        // 2) 直接在原始字节上解析 multipart/form-data，避免 Latin1 字符串转换导致的数倍内存拷贝与二进制截断。
        string? fileName = null;
        byte[] fileBytes = body;

        string? boundary = ExtractBoundary(headers);
        if (!string.IsNullOrEmpty(boundary))
        {
            ParseMultipart(body, boundary, out fileName, out byte[]? parsedBytes);
            if (parsedBytes == null || parsedBytes.Length == 0)
            {
                await WriteJsonAsync(stream, 400, "没有找到图片数据", ct: ct).ConfigureAwait(false);
                return;
            }
            fileBytes = parsedBytes;
        }

        // 3) 兜底文件名：优先 multipart 里的 filename，其次查询参数 / 自定义头，最后按时间生成
        string finalName = string.IsNullOrEmpty(fileName) ? GetFileName(headers, query) : fileName!;

        // 4) 保存原图 + 生成同 ID 缩略图（直接返回配对结果，消除并发上传的竞态条件）
        var imported = await MtpHelper.ImportPhotoAsync(finalName, fileBytes).ConfigureAwait(false);
        if (imported == null)
        {
            await WriteJsonAsync(stream, 500, "图片处理失败", ct: ct).ConfigureAwait(false);
            return;
        }

        // 5) 给客户端返回明确的 200 + {"status":"ok"}
        await WriteJsonAsync(stream, 200, null, imported.Value.Thumb, imported.Value.Original, ct).ConfigureAwait(false);

        // 本地批量导入走高速回环通道时会携带 silent=1，避免刷屏触发上百次 WebMessage
        bool silent = string.Equals(GetQueryParam(query, "silent"), "1", StringComparison.Ordinal);
        if (!silent)
        {
            RaisePhotoReceived();
        }
    }

    /// <summary>
    /// 读取完整请求体。有 Content-Length 时直接预分配单块精确数组（零扩容、零二次拷贝）；
    /// chunked 则把 bodyStart 与网络流拼接后按块读。超过 MaxUploadBytes 时立刻中止并标记 tooLarge=true。
    /// </summary>
    private static async Task<(byte[]? Body, bool TooLarge)> ReadRequestBodyAsync(
        NetworkStream stream,
        Dictionary<string, string> headers,
        byte[] bodyStart,
        CancellationToken ct)
    {
        bool chunked = headers.TryGetValue("Transfer-Encoding", out string? te) &&
                       te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;

        if (chunked)
        {
            return await ReadChunkedBodyAsync(stream, bodyStart, ct).ConfigureAwait(false);
        }

        long contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? cl))
        {
            if (!long.TryParse(cl, out long parsed) || parsed < 0)
            {
                return (Array.Empty<byte>(), false);
            }
            if (parsed > MaxUploadBytes)
            {
                return (null, true);
            }
            contentLength = parsed;
        }

        if (bodyStart.Length > MaxUploadBytes)
        {
            return (null, true);
        }

        if (contentLength <= 0)
        {
            return (bodyStart, false);
        }

        int len = (int)contentLength;
        byte[] result = new byte[len];
        int filled = Math.Min(bodyStart.Length, len);
        if (filled > 0)
        {
            Buffer.BlockCopy(bodyStart, 0, result, 0, filled);
        }

        while (filled < len)
        {
            int n = await stream.ReadAsync(result, filled, len - filled, ct).ConfigureAwait(false);
            if (n <= 0) break;
            filled += n;
        }

        if (filled == len)
        {
            return (result, false);
        }

        byte[] truncated = new byte[filled];
        Buffer.BlockCopy(result, 0, truncated, 0, filled);
        return (truncated, false);
    }

    /// <summary>按 chunked 分块读到底（先消费 ReadHeadersAsync 多读进来的 bodyStart，再读网络流）。</summary>
    private static async Task<(byte[]? Body, bool TooLarge)> ReadChunkedBodyAsync(
        NetworkStream stream,
        byte[] bodyStart,
        CancellationToken ct)
    {
        var reader = new PrefixedReader(stream, bodyStart);
        using var ms = new MemoryStream();

        while (true)
        {
            string? line = await reader.ReadAsciiLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (line.Length == 0) continue;

            int semi = line.IndexOf(';');
            string hex = (semi >= 0 ? line.Substring(0, semi) : line).Trim();
            if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int size) || size < 0)
            {
                break;
            }

            if (size == 0)
            {
                break;
            }

            if (ms.Length + size > MaxUploadBytes)
            {
                return (null, true);
            }

            byte[] chunk = new byte[size];
            int got = await reader.ReadExactAsync(chunk, 0, size, ct).ConfigureAwait(false);
            if (got < size) break;
            ms.Write(chunk, 0, got);

            // 每个数据块后面的 CRLF
            byte[] crlf = new byte[2];
            await reader.ReadExactAsync(crlf, 0, 2, ct).ConfigureAwait(false);
        }

        return (ms.ToArray(), false);
    }

    /// <summary>将 ReadHeadersAsync 预读的 leftover 字节与后续 NetworkStream 无缝拼接供 chunked 读取。</summary>
    private sealed class PrefixedReader
    {
        private readonly NetworkStream _stream;
        private readonly byte[] _prefix;
        private int _offset;

        public PrefixedReader(NetworkStream stream, byte[] prefix)
        {
            _stream = stream;
            _prefix = prefix;
        }

        public async Task<int> ReadExactAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int total = 0;
            if (_offset < _prefix.Length)
            {
                int fromPrefix = Math.Min(count, _prefix.Length - _offset);
                Array.Copy(_prefix, _offset, buffer, offset, fromPrefix);
                _offset += fromPrefix;
                total += fromPrefix;
            }

            while (total < count)
            {
                int n = await _stream.ReadAsync(buffer, offset + total, count - total, ct).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        public async Task<string?> ReadAsciiLineAsync(CancellationToken ct)
        {
            var sb = new StringBuilder();
            var one = new byte[1];
            bool gotAny = false;
            while (true)
            {
                int n = await ReadExactAsync(one, 0, 1, ct).ConfigureAwait(false);
                if (n <= 0) return gotAny ? sb.ToString() : null;
                gotAny = true;
                if (one[0] == (byte)'\n') break;
                if (one[0] == (byte)'\r') continue;
                sb.Append((char)one[0]);
                if (sb.Length > 1024) break;
            }
            return sb.ToString();
        }
    }

    /// <summary>从 Content-Type 里抠出 multipart 的 boundary。</summary>
    private static string? ExtractBoundary(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Content-Type", out string? ct)) return null;

        const string key = "boundary=";
        int i = ct.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;

        string b = ct.Substring(i + key.Length).Trim();
        if (b.StartsWith("\"", StringComparison.Ordinal)) b = b.Trim('"');
        int semi = b.IndexOf(';');
        if (semi >= 0) b = b.Substring(0, semi).Trim();
        return b;
    }

    /// <summary>
    /// 直接在已读入内存的 byte[] 上按边界解析 multipart/form-data：
    /// 避免整包转 UTF-16 字符串的内存开销，并按 RFC 2046 只去掉边界前的单个 CRLF，绝不误删图片末尾字节。
    /// </summary>
    private static void ParseMultipart(byte[] body, string boundary, out string? fileName, out byte[]? fileBytes)
    {
        fileName = null;
        fileBytes = null;

        ReadOnlySpan<byte> span = body;
        byte[] delim = Encoding.ASCII.GetBytes("--" + boundary);
        ReadOnlySpan<byte> headerSep = "\r\n\r\n"u8;

        int from = 0;
        while (from < span.Length)
        {
            int relStart = span.Slice(from).IndexOf(delim);
            if (relStart < 0) break;
            int partStart = from + relStart;
            int after = partStart + delim.Length;

            // 结束边界：--boundary--
            if (after + 1 < span.Length && span[after] == (byte)'-' && span[after + 1] == (byte)'-')
            {
                break;
            }

            if (after + 1 < span.Length && span[after] == (byte)'\r' && span[after + 1] == (byte)'\n')
            {
                int headStart = after + 2;
                int relHeadEnd = span.Slice(headStart).IndexOf(headerSep);
                if (relHeadEnd < 0) break;
                int headEnd = headStart + relHeadEnd;

                string partHeaders = Encoding.UTF8.GetString(body, headStart, headEnd - headStart);
                int contentStart = headEnd + 4;

                int relNext = span.Slice(contentStart).IndexOf(delim);
                int next = relNext >= 0 ? contentStart + relNext : -1;
                int contentEnd = next >= 0 ? next : span.Length;

                // 按 RFC 2046 只去掉紧贴边界前的单个 CRLF（或 LF），不破坏二进制末尾本身自带的 0x0D/0x0A
                if (contentEnd - 2 >= contentStart && span[contentEnd - 2] == (byte)'\r' && span[contentEnd - 1] == (byte)'\n')
                {
                    contentEnd -= 2;
                }
                else if (contentEnd - 1 >= contentStart && span[contentEnd - 1] == (byte)'\n')
                {
                    contentEnd -= 1;
                }

                if (contentEnd > contentStart)
                {
                    string? fn = ExtractFilename(partHeaders);
                    if (fn != null)
                    {
                        fileName = fn;
                        fileBytes = new byte[contentEnd - contentStart];
                        Buffer.BlockCopy(body, contentStart, fileBytes, 0, fileBytes.Length);
                    }
                }

                if (next < 0) break;
                from = next;
            }
            else
            {
                from = after;
            }
        }
    }

    /// <summary>从某个 part 的头部里解析 filename（支持带引号 / 不带引号两种写法）。</summary>
    private static string? ExtractFilename(string partHeaders)
    {
        const string key = "filename=";
        int i = partHeaders.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;

        string rest = partHeaders.Substring(i + key.Length).TrimStart();
        if (rest.StartsWith("\"", StringComparison.Ordinal))
        {
            int j = rest.IndexOf('"', 1);
            return j < 0 ? rest.Substring(1) : rest.Substring(1, j - 1);
        }

        int semi = rest.IndexOf(';');
        return (semi >= 0 ? rest.Substring(0, semi) : rest).Trim();
    }

    private static string GetFileName(Dictionary<string, string> headers, string query)
    {
        if (!string.IsNullOrEmpty(query))
        {
            foreach (string pair in query.Split('&'))
            {
                string[] kv = pair.Split('=');
                if (kv.Length == 2 && kv[0] == "name" && kv[1].Length > 0) return Uri.UnescapeDataString(kv[1]);
            }
        }

        if (headers.TryGetValue("X-File-Name", out string? hf) && !string.IsNullOrEmpty(hf)) return Uri.UnescapeDataString(hf);

        return $"photo_{DateTime.Now:yyyyMMdd_HHmmss}.jpg";
    }

    private static void RaisePhotoReceived()
    {
        // 手机每上传完一张照片且缩略图已写入 D:\AeroVerse_Cache 后，就通知前端：
        // 前端收到后自行调用 /list 全量重建 3D 照片宇宙。
        string json = "{\"type\":\"photo-uploaded\",\"count\":1}";
        try { PhotoReceived?.Invoke(json); } catch { }
    }

    private static string JsonEscape(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    /// <summary>
    /// 读取本地缓存目录里的全部缩略图与原图，优先按同 ID（文件名主干）精确配对，
    /// 兼容历史遗留的不同 GUID 缓存文件，按写入时间排序后拼成 JSON 列表。
    /// 返回格式：{"photos":[{"thumb":"thumbs/xxx.jpg","original":"originals/xxx.ext"}, ...]}
    /// </summary>
    private static string BuildPhotoListJson()
    {
        try
        {
            MtpHelper.EnsureDirectories();

            var thumbFiles = Directory.GetFiles(MtpHelper.ThumbsDir)
                .OrderBy(f => File.GetLastWriteTimeUtc(f))
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var originalFiles = Directory.GetFiles(MtpHelper.OriginalsDir)
                .OrderBy(f => File.GetLastWriteTimeUtc(f))
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 1) 建立原图 ID -> 相对路径 索引，优先做同 ID 精确配对
            var originalById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string orig in originalFiles)
            {
                string id = Path.GetFileNameWithoutExtension(orig);
                originalById[id] = "originals/" + Path.GetFileName(orig);
            }

            var matchedOriginals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var legacyThumbs = new List<string>();
            var pairs = new List<(string Thumb, string Original)>(thumbFiles.Count);

            foreach (string thumb in thumbFiles)
            {
                string id = Path.GetFileNameWithoutExtension(thumb);
                string thumbRel = "thumbs/" + Path.GetFileName(thumb);
                if (originalById.TryGetValue(id, out string? origRel))
                {
                    pairs.Add((thumbRel, origRel));
                    matchedOriginals.Add(origRel);
                }
                else
                {
                    legacyThumbs.Add(thumbRel);
                }
            }

            // 2) 兼容升级前遗留的不同 GUID 文件：仅对未匹配的旧文件按时间顺序兜底配对
            if (legacyThumbs.Count > 0)
            {
                var legacyOriginals = originalFiles
                    .Select(f => "originals/" + Path.GetFileName(f))
                    .Where(rel => !matchedOriginals.Contains(rel))
                    .ToList();

                int legacyCount = Math.Min(legacyThumbs.Count, legacyOriginals.Count);
                for (int i = 0; i < legacyCount; i++)
                {
                    pairs.Add((legacyThumbs[i], legacyOriginals[i]));
                }
            }

            var items = new List<string>(pairs.Count);
            foreach (var (thumb, original) in pairs)
            {
                items.Add("{\"thumb\":\"" + JsonEscape(thumb) + "\",\"original\":\"" + JsonEscape(original) + "\"}");
            }

            return "{\"photos\":[" + string.Join(",", items) + "]}";
        }
        catch
        {
            return "{\"photos\":[]}";
        }
    }

    private static async Task WriteJsonAsync(
        NetworkStream stream,
        int status,
        string? error,
        string? thumb = null,
        string? original = null,
        CancellationToken ct = default)
    {
        string body = error != null
            ? $"{{\"status\":\"error\",\"error\":\"{JsonEscape(error)}\"}}"
            : $"{{\"status\":\"ok\",\"thumb\":\"{JsonEscape(thumb ?? "")}\",\"original\":\"{JsonEscape(original ?? "")}\"}}";

        await WriteResponseAsync(stream, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(body), ct).ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int status,
        string contentType,
        byte[] body,
        CancellationToken ct = default)
    {
        string reason = status switch
        {
            200 => "OK",
            204 => "No Content",
            400 => "Bad Request",
            403 => "Forbidden",
            404 => "Not Found",
            413 => "Payload Too Large",
            500 => "Internal Server Error",
            _ => "OK",
        };

        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status} {reason}\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
        sb.Append("Access-Control-Allow-Headers: Content-Type, X-File-Name\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("\r\n");

        byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(head, 0, head.Length, ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, 0, body.Length, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static bool IsProxiedRequest(Dictionary<string, string> headers)
    {
        return headers.ContainsKey("CF-Connecting-IP") || headers.ContainsKey("X-Forwarded-For");
    }

    private static string GetQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return "";
        foreach (string pair in query.Split('&'))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            string k = pair.Substring(0, eq);
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair.Substring(eq + 1));
            }
        }
        return "";
    }

    public sealed record LanCandidate(string Name, string Ip, string Url, int Rank);

    /// <summary>列出所有可用的局域网物理网卡候选（按推荐优先级排序），供二维码弹窗下拉切换。</summary>
    public static List<LanCandidate> GetLanCandidates()
    {
        var list = new List<LanCandidate>();
        int port = LanPort > 0 ? LanPort : (Port > 0 ? Port : PortStart);

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                // 跳过 VPN / Clash / 代理 TUN / 虚拟网卡，避免拿到假 IP
                string desc = (ni.Description ?? "") + " " + (ni.Name ?? "");
                if (LooksLikeVirtualAdapter(desc)) continue;

                bool isPhysical = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                    || ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet;
                bool hasGateway = ni.GetIPProperties().GatewayAddresses
                    .Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));

                foreach (UnicastIPAddressInformation addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = addr.Address.ToString();
                    if (ip == "127.0.0.1") continue;
                    if (IsFakeOrLinkLocalIPv4(ip)) continue;

                    bool is192 = ip.StartsWith("192.168.", StringComparison.Ordinal);
                    bool isPrivate = IsPrivateIPv4(ip);

                    int rank;
                    if (isPhysical && is192 && hasGateway) rank = 0;
                    else if (isPhysical && isPrivate && hasGateway) rank = 1;
                    else if (is192 && hasGateway) rank = 2;
                    else if (isPrivate && hasGateway) rank = 3;
                    else if (isPhysical && isPrivate) rank = 4;
                    else if (isPrivate) rank = 5;
                    else rank = 6;

                    string displayName = string.IsNullOrWhiteSpace(ni.Name) ? (ni.Description ?? "网络") : ni.Name;
                    list.Add(new LanCandidate(displayName, ip, $"http://{ip}:{port}", rank));
                }
            }
        }
        catch
        {
        }

        return list
            .GroupBy(c => c.Ip, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(x => x.Rank).First())
            .OrderBy(c => c.Rank)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>把可用局域网网卡列表序列化为 JSON，供前端二维码弹窗展示与切换。</summary>
    public static string GetLanCandidatesJson()
    {
        if (!IsRunning) return "[]";
        var candidates = GetLanCandidates();
        var items = new List<string>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            string rec = i == 0 ? "true" : "false";
            items.Add(
                $"{{\"name\":\"{JsonEscape(c.Name)}\",\"ip\":\"{JsonEscape(c.Ip)}\",\"url\":\"{JsonEscape(c.Url)}\",\"recommended\":{rec}}}");
        }
        return "[" + string.Join(",", items) + "]";
    }

    /// <summary>跳过 Clash Fake-IP (198.18.0.0/15) 与 APIPA 无效地址 (169.254.0.0/16)。</summary>
    private static bool IsFakeOrLinkLocalIPv4(string ip)
    {
        if (ip.StartsWith("169.254.", StringComparison.Ordinal)) return true;
        if (ip.StartsWith("198.18.", StringComparison.Ordinal) || ip.StartsWith("198.19.", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>识别常见的 VPN / 代理 TUN / 虚拟 / 隧道网卡名称，避免误选成局域网 IP。</summary>
    private static bool LooksLikeVirtualAdapter(string description)
    {
        string d = description.ToLowerInvariant();
        string[] keys =
        {
            "vpn", "radmin", "wintun", "tap", "tun", "virtual", "hyper-v",
            "vmware", "virtualbox", "loopback", "wsl", "zerotier",
            "tailscale", "bluetooth", "pseudo", "hamachi",
            "openvpn", "nordlynx", "pritunl", "wireguard", "wg", "tunnel",
            "docker", "veth", "br-", "utun", "ppp", "l2tp", "sstp",
            "host-only", "nat", "warp", "cloudflare", "proton",
            "clash", "flclash", "mihomo", "sing-box", "singbox", "v2ray",
            "nekoray", "vgate", "fakedns", "surge", "shadowsocks",
            "teredo", "isatap", "meta",
        };

        foreach (string k in keys)
        {
            if (d.Contains(k)) return true;
        }
        return false;
    }

    /// <summary>判断是否为 RFC1918 私有局域网地址（192.168/16、10/8、172.16/12）。</summary>
    private static bool IsPrivateIPv4(string ip)
    {
        if (ip.StartsWith("10.", StringComparison.Ordinal)) return true;
        if (ip.StartsWith("192.168.", StringComparison.Ordinal)) return true;

        if (ip.StartsWith("172.", StringComparison.Ordinal))
        {
            string[] parts = ip.Split('.');
            if (parts.Length >= 2 && int.TryParse(parts[1], out int second))
            {
                return second >= 16 && second <= 31;
            }
        }

        return false;
    }

    private static string BuildUploadPage(string? token = null, bool isTunnel = false)
    {
        string tokenQuery = string.IsNullOrEmpty(token)
            ? ""
            : "t=" + Uri.EscapeDataString(token);
        string modeBadge = isTunnel ? "加密跨网通道" : "局域网极速直连";

        string html = """
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0, maximum-scale=1.0, user-scalable=no, viewport-fit=cover" />
            <title>AeroVerse · 手机传图</title>
            <style>
              :root {
                color-scheme: dark;
                --bg-1: #020307;
                --bg-2: #0a0f1d;
                --glass: rgba(22, 26, 38, 0.68);
                --glass-border: rgba(255, 255, 255, 0.13);
                --accent: #0a84ff;
                --accent-hover: #2b95ff;
                --ok: #30d158;
                --err: #ff453a;
                --text: rgba(248, 250, 255, 0.94);
                --muted: rgba(226, 234, 250, 0.6);
              }
              * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
              body {
                margin: 0;
                min-height: 100vh;
                padding: max(22px, env(safe-area-inset-top)) 16px max(28px, env(safe-area-inset-bottom));
                font-family: -apple-system, BlinkMacSystemFont, "SF Pro Display", "SF Pro Text", "PingFang SC", system-ui, sans-serif;
                color: var(--text);
                background:
                  radial-gradient(ellipse at 50% 0%, rgba(30, 58, 110, 0.34) 0%, transparent 60%),
                  linear-gradient(180deg, var(--bg-2) 0%, var(--bg-1) 100%);
                background-attachment: fixed;
                -webkit-font-smoothing: antialiased;
              }
              .wrap { max-width: 460px; margin: 0 auto; }
              .header {
                display: flex;
                align-items: center;
                justify-content: space-between;
                margin-bottom: 18px;
              }
              .brand { display: flex; align-items: center; gap: 11px; }
              .logo {
                width: 38px;
                height: 38px;
                border-radius: 12px;
                background: rgba(255, 255, 255, 0.08);
                border: 1px solid rgba(255, 255, 255, 0.16);
                box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.22);
                display: grid;
                place-items: center;
                color: #eef5ff;
              }
              .logo svg { width: 20px; height: 20px; }
              .brand-title { font-size: 19px; font-weight: 600; letter-spacing: 0.2px; margin: 0; }
              .brand-sub { font-size: 12px; color: var(--muted); margin: 2px 0 0; }
              .badge {
                display: inline-flex;
                align-items: center;
                gap: 5px;
                font-size: 11.5px;
                font-weight: 500;
                padding: 5px 10px;
                border-radius: 999px;
                color: #8ce99a;
                background: rgba(48, 209, 88, 0.14);
                border: 1px solid rgba(48, 209, 88, 0.28);
                white-space: nowrap;
              }
              .badge-dot {
                width: 6px;
                height: 6px;
                border-radius: 50%;
                background: var(--ok);
              }
              .panel {
                background: var(--glass);
                border: 1px solid var(--glass-border);
                border-radius: 26px;
                padding: 18px;
                backdrop-filter: blur(28px) saturate(180%);
                -webkit-backdrop-filter: blur(28px) saturate(180%);
                box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.16), 0 20px 56px rgba(0, 0, 0, 0.52);
              }
              .dropzone {
                display: flex;
                flex-direction: column;
                align-items: center;
                justify-content: center;
                gap: 8px;
                padding: 28px 16px;
                border-radius: 18px;
                border: 1px dashed rgba(255, 255, 255, 0.22);
                background: rgba(255, 255, 255, 0.04);
                cursor: pointer;
                transition: transform 0.16s ease, background 0.2s ease, border-color 0.2s ease;
                text-align: center;
              }
              .dropzone:active { transform: scale(0.985); background: rgba(255, 255, 255, 0.08); }
              .dropzone-icon {
                width: 48px;
                height: 48px;
                border-radius: 14px;
                background: rgba(255, 255, 255, 0.08);
                border: 1px solid rgba(255, 255, 255, 0.14);
                display: grid;
                place-items: center;
                color: var(--text);
              }
              .dropzone-icon svg { width: 22px; height: 22px; }
              .dropzone-title { font-size: 15.5px; font-weight: 600; }
              .dropzone-hint { font-size: 12px; color: var(--muted); }
              #files { display: none; }
              .summary {
                display: none;
                align-items: center;
                justify-content: space-between;
                margin-top: 16px;
                font-size: 13px;
                color: var(--muted);
              }
              .summary.show { display: flex; }
              .summary strong { color: var(--text); }
              .mode-row {
                display: flex;
                align-items: center;
                justify-content: space-between;
                gap: 10px;
                margin-top: 14px;
                padding: 11px 14px;
                border-radius: 14px;
                background: rgba(255, 255, 255, 0.05);
                border: 1px solid rgba(255, 255, 255, 0.08);
                font-size: 13px;
              }
              .mode-row label {
                display: flex;
                align-items: center;
                gap: 8px;
                cursor: pointer;
                color: var(--text);
                font-weight: 500;
              }
              .mode-row input[type="checkbox"] {
                width: 17px;
                height: 17px;
                accent-color: var(--accent);
                margin: 0;
              }
              .mode-desc { color: var(--muted); font-size: 11.5px; }
              .link-btn {
                border: 0;
                background: transparent;
                color: #5ac8fa;
                font-size: 13px;
                font-weight: 500;
                padding: 4px 6px;
                cursor: pointer;
              }
              .grid {
                display: grid;
                grid-template-columns: repeat(4, 1fr);
                gap: 8px;
                margin-top: 12px;
                max-height: 290px;
                overflow-y: auto;
              }
              .thumb {
                position: relative;
                aspect-ratio: 1 / 1;
                border-radius: 12px;
                overflow: hidden;
                background: rgba(255, 255, 255, 0.05);
                border: 1px solid rgba(255, 255, 255, 0.1);
              }
              .thumb img { width: 100%; height: 100%; object-fit: cover; display: block; }
              .thumb-remove {
                position: absolute;
                top: 4px;
                right: 4px;
                width: 20px;
                height: 20px;
                border: 0;
                border-radius: 50%;
                background: rgba(0, 0, 0, 0.65);
                color: #fff;
                font-size: 12px;
                line-height: 20px;
                text-align: center;
                padding: 0;
                cursor: pointer;
              }
              .thumb-state {
                position: absolute;
                inset: 0;
                display: flex;
                align-items: center;
                justify-content: center;
                font-size: 11px;
                font-weight: 600;
                background: rgba(4, 7, 15, 0.56);
                opacity: 0;
                transition: opacity 0.2s ease;
                pointer-events: none;
              }
              .thumb.uploading .thumb-state { opacity: 1; color: #dbeafe; }
              .thumb.done .thumb-state { opacity: 1; background: rgba(48, 209, 88, 0.32); color: #ffffff; font-size: 18px; }
              .thumb.error .thumb-state { opacity: 1; background: rgba(255, 69, 58, 0.45); color: #ffffff; }
              .progress-wrap { display: none; margin-top: 16px; }
              .progress-wrap.show { display: block; }
              .progress-meta {
                display: flex;
                justify-content: space-between;
                font-size: 12px;
                color: var(--muted);
                font-variant-numeric: tabular-nums;
                margin-bottom: 6px;
              }
              .progress-track {
                height: 6px;
                border-radius: 999px;
                background: rgba(255, 255, 255, 0.12);
                overflow: hidden;
              }
              .progress-bar {
                height: 100%;
                width: 0%;
                border-radius: 999px;
                background: linear-gradient(90deg, #a1a1aa, #f5f5f7);
                transition: width 0.2s ease;
              }
              .actions { display: flex; gap: 10px; margin-top: 18px; }
              .btn {
                flex: 1;
                height: 44px;
                padding: 0 16px;
                border: 1px solid transparent;
                border-radius: 12px;
                font-size: 14.5px;
                font-weight: 600;
                cursor: pointer;
                transform: translateY(-2px);
                transition: transform 0.25s cubic-bezier(0.3, 0.7, 0.4, 1.5), box-shadow 0.25s cubic-bezier(0.3, 0.7, 0.4, 1.5), opacity 0.2s ease, background 0.2s ease;
              }
              .btn:disabled { opacity: 0.38; cursor: not-allowed; transform: none; }
              .btn-primary {
                background: #f4f4f5;
                color: #09090b;
                box-shadow: 0 4px 0 #8a8a93, 0 6px 14px rgba(0, 0, 0, 0.45), inset 0 1px 0 #ffffff;
              }
              .btn-primary:active:not(:disabled) {
                transform: translateY(1px);
                box-shadow: 0 1px 0 #8a8a93, 0 2px 4px rgba(0, 0, 0, 0.4);
                transition-duration: 0.034s;
              }
              .btn-secondary {
                flex: 0 0 auto;
                background: #2c2c32;
                color: #f5f5f7;
                border-color: rgba(255, 255, 255, 0.14);
                box-shadow: 0 4px 0 #16161b, 0 6px 14px rgba(0, 0, 0, 0.45), inset 0 1px 0 rgba(255, 255, 255, 0.1);
              }
              .btn-secondary:active:not(:disabled) {
                transform: translateY(1px);
                box-shadow: 0 1px 0 #16161b, 0 2px 4px rgba(0, 0, 0, 0.4);
                transition-duration: 0.034s;
              }
              .banner {
                display: none;
                margin-top: 14px;
                padding: 12px 14px;
                border-radius: 14px;
                font-size: 13px;
                line-height: 1.5;
              }
              .banner.show { display: block; }
              .banner.ok {
                background: rgba(48, 209, 88, 0.14);
                border: 1px solid rgba(48, 209, 88, 0.3);
                color: #bbf7d0;
              }
              .banner.err {
                background: rgba(255, 69, 58, 0.16);
                border: 1px solid rgba(255, 69, 58, 0.34);
                color: #fecaca;
              }
              .foot {
                margin-top: 14px;
                text-align: center;
                font-size: 11.5px;
                color: rgba(226, 234, 250, 0.42);
              }
            </style>
            </head>
            <body>
              <div class="wrap">
                <div class="header">
                  <div class="brand">
                    <div class="logo" aria-hidden="true">
                      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M3.6 9h16.8"/><path d="M3.6 15h16.8"/><path d="M12 3a14 14 0 0 0 0 18"/><path d="M12 3a14 14 0 0 1 0 18"/></svg>
                    </div>
                    <div>
                      <h1 class="brand-title">AeroVerse</h1>
                      <p class="brand-sub">传至电脑 3D 照片宇宙</p>
                    </div>
                  </div>
                  <span class="badge"><span class="badge-dot"></span>__MODE_BADGE__</span>
                </div>

                <div class="panel">
                  <label for="files" class="dropzone" id="dropzone">
                    <div class="dropzone-icon" aria-hidden="true">
                      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="3" width="18" height="18" rx="4"/><circle cx="8.5" cy="8.5" r="1.5"/><path d="M21 15l-5-5L5 21"/></svg>
                    </div>
                    <div class="dropzone-title">从相册选择照片</div>
                    <div class="dropzone-hint">支持 JPG / PNG / WebP · 批量多选并发直传</div>
                  </label>
                  <input id="files" type="file" multiple accept="image/*" />

                  <div class="mode-row">
                    <label for="hd-mode">
                      <input id="hd-mode" type="checkbox" checked />
                      <span>极速高清模式</span>
                    </label>
                    <span class="mode-desc" id="mode-desc">2048px 高清 · 快 10~30 倍</span>
                  </div>

                  <div class="summary" id="summary">
                    <span>已选 <strong id="count-text">0</strong> 张 · <span id="size-text">0 MB</span></span>
                    <button type="button" class="link-btn" id="clear-btn">清空列表</button>
                  </div>

                  <div class="grid" id="grid"></div>

                  <div class="progress-wrap" id="progress-wrap">
                    <div class="progress-meta">
                      <span id="progress-label">准备上传…</span>
                      <span id="speed-label"></span>
                    </div>
                    <div class="progress-track"><div class="progress-bar" id="progress-bar"></div></div>
                  </div>

                  <div class="actions">
                    <button type="button" class="btn btn-primary" id="upload-btn" disabled>开始上传</button>
                    <button type="button" class="btn btn-secondary" id="retry-btn" style="display:none;">重试失败</button>
                  </div>

                  <div class="banner" id="banner"></div>
                </div>

                <div class="foot">上传完成后照片会自动飞入电脑端 3D 星空场景</div>
              </div>

              <script>
                (function () {
                  var TOKEN_QUERY = '__TOKEN_QUERY__';
                  var IS_TUNNEL = __IS_TUNNEL__;
                  var CONCURRENCY = IS_TUNNEL ? 3 : 6;
                  var REQUEST_TIMEOUT_MS = 20000;
                  var HD_MAX_EDGE = 2048;
                  var HD_QUALITY = 0.88;

                  var input = document.getElementById('files');
                  var hdToggle = document.getElementById('hd-mode');
                  var modeDesc = document.getElementById('mode-desc');
                  var grid = document.getElementById('grid');
                  var summary = document.getElementById('summary');
                  var countText = document.getElementById('count-text');
                  var sizeText = document.getElementById('size-text');
                  var clearBtn = document.getElementById('clear-btn');
                  var uploadBtn = document.getElementById('upload-btn');
                  var retryBtn = document.getElementById('retry-btn');
                  var progressWrap = document.getElementById('progress-wrap');
                  var progressLabel = document.getElementById('progress-label');
                  var speedLabel = document.getElementById('speed-label');
                  var progressBar = document.getElementById('progress-bar');
                  var banner = document.getElementById('banner');

                  var items = []; // { file, url, state: 'pending'|'uploading'|'done'|'error', el }
                  var isUploading = false;

                  hdToggle.addEventListener('change', function () {
                    modeDesc.textContent = hdToggle.checked
                      ? '2048px 高清 · 快 10~30 倍'
                      : '无损原图直传 · 体积较大';
                  });

                  function formatMB(bytes) {
                    return (bytes / (1024 * 1024)).toFixed(bytes >= 10 * 1024 * 1024 ? 1 : 2) + ' MB';
                  }

                  function showBanner(text, type) {
                    if (!text) {
                      banner.className = 'banner';
                      banner.textContent = '';
                      return;
                    }
                    banner.className = 'banner show ' + type;
                    banner.textContent = text;
                  }

                  function updateSummary() {
                    var totalSize = 0;
                    var pendingOrErr = 0;
                    var errCount = 0;
                    for (var i = 0; i < items.length; i++) {
                      totalSize += items[i].file.size;
                      if (items[i].state === 'pending' || items[i].state === 'error') pendingOrErr++;
                      if (items[i].state === 'error') errCount++;
                    }
                    countText.textContent = String(items.length);
                    sizeText.textContent = formatMB(totalSize);
                    summary.classList.toggle('show', items.length > 0);
                    uploadBtn.disabled = isUploading || pendingOrErr === 0;
                    retryBtn.style.display = (!isUploading && errCount > 0) ? 'inline-block' : 'none';
                  }

                  function renderItem(item) {
                    var div = document.createElement('div');
                    div.className = 'thumb';

                    var img = document.createElement('img');
                    img.src = item.url;
                    img.loading = 'lazy';
                    div.appendChild(img);

                    var stateEl = document.createElement('div');
                    stateEl.className = 'thumb-state';
                    div.appendChild(stateEl);

                    var rm = document.createElement('button');
                    rm.type = 'button';
                    rm.className = 'thumb-remove';
                    rm.textContent = '×';
                    rm.addEventListener('click', function () {
                      if (isUploading) return;
                      var idx = items.indexOf(item);
                      if (idx >= 0) {
                        URL.revokeObjectURL(item.url);
                        items.splice(idx, 1);
                        div.remove();
                        updateSummary();
                      }
                    });
                    div.appendChild(rm);

                    item.el = div;
                    item.stateEl = stateEl;
                    item.rmBtn = rm;
                    grid.appendChild(div);
                  }

                  function setItemState(item, state, labelText) {
                    item.state = state;
                    item.el.className = 'thumb ' + state;
                    if (state === 'uploading') item.stateEl.textContent = labelText || '传输中';
                    else if (state === 'done') item.stateEl.textContent = '✓';
                    else if (state === 'error') item.stateEl.textContent = '失败';
                    else item.stateEl.textContent = '';
                    item.rmBtn.style.display = (state === 'uploading' || state === 'done') ? 'none' : 'block';
                  }

                  input.addEventListener('change', function () {
                    var files = input.files;
                    if (!files || files.length === 0) return;
                    showBanner('', '');
                    for (var i = 0; i < files.length; i++) {
                      var f = files[i];
                      var item = { file: f, url: URL.createObjectURL(f), state: 'pending', el: null, stateEl: null, rmBtn: null };
                      items.push(item);
                      renderItem(item);
                    }
                    input.value = '';
                    updateSummary();
                  });

                  clearBtn.addEventListener('click', function () {
                    if (isUploading) return;
                    for (var i = 0; i < items.length; i++) URL.revokeObjectURL(items[i].url);
                    items = [];
                    grid.innerHTML = '';
                    progressWrap.classList.remove('show');
                    showBanner('', '');
                    updateSummary();
                  });

                  // 极速高清模式：手机端硬件加速压缩到 2048px 高清 JPG（单张 ~250-400KB，画质几乎无损，传输快 10~30 倍）
                  async function preparePayload(file) {
                    if (!hdToggle.checked || file.size <= 350 * 1024) {
                      return { blob: file, name: file.name || 'photo.jpg' };
                    }
                    try {
                      var bmp = null;
                      var w = 0, h = 0;
                      if (typeof createImageBitmap === 'function') {
                        bmp = await createImageBitmap(file);
                        w = bmp.width;
                        h = bmp.height;
                      } else {
                        var img = await new Promise(function (resolve, reject) {
                          var el = new Image();
                          var u = URL.createObjectURL(file);
                          el.onload = function () { URL.revokeObjectURL(u); resolve(el); };
                          el.onerror = function (e) { URL.revokeObjectURL(u); reject(e); };
                          el.src = u;
                        });
                        bmp = img;
                        w = img.naturalWidth || img.width;
                        h = img.naturalHeight || img.height;
                      }

                      if (!w || !h) {
                        if (bmp && typeof bmp.close === 'function') bmp.close();
                        return { blob: file, name: file.name || 'photo.jpg' };
                      }

                      var scale = Math.min(1, HD_MAX_EDGE / Math.max(w, h));
                      var tw = Math.max(1, Math.round(w * scale));
                      var th = Math.max(1, Math.round(h * scale));

                      var canvas = document.createElement('canvas');
                      canvas.width = tw;
                      canvas.height = th;
                      var ctx = canvas.getContext('2d');
                      ctx.drawImage(bmp, 0, 0, tw, th);
                      if (bmp && typeof bmp.close === 'function') bmp.close();

                      var blob = await new Promise(function (resolve) {
                        canvas.toBlob(resolve, 'image/jpeg', HD_QUALITY);
                      });
                      canvas.width = 0;
                      canvas.height = 0;

                      if (blob && blob.size > 0 && blob.size < file.size) {
                        var baseName = (file.name || 'photo').replace(/\.[^.]+$/, '') + '.jpg';
                        return { blob: blob, name: baseName };
                      }
                    } catch (e) {
                    }
                    return { blob: file, name: file.name || 'photo.jpg' };
                  }

                  async function fetchWithTimeout(url, blob, timeoutMs) {
                    var controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
                    var timer = controller ? setTimeout(function () { controller.abort(); }, timeoutMs) : null;
                    try {
                      var res = await fetch(url, {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/octet-stream' },
                        body: blob,
                        signal: controller ? controller.signal : undefined
                      });
                      var data = null;
                      try { data = await res.json(); } catch (e) { data = null; }
                      return !!(res.ok && data && data.status === 'ok');
                    } catch (e) {
                      return false;
                    } finally {
                      if (timer) clearTimeout(timer);
                    }
                  }

                  async function uploadSingle(item) {
                    var payload = await preparePayload(item.file);
                    var q = 'name=' + encodeURIComponent(payload.name);
                    if (TOKEN_QUERY) q += '&' + TOKEN_QUERY;
                    var url = '/upload?' + q;

                    // 强制单次 20 秒超时 + 最多重试 2 次，绝不卡死队列
                    for (var attempt = 0; attempt < 3; attempt++) {
                      if (attempt > 0) {
                        setItemState(item, 'uploading', '重试 ' + attempt);
                        await new Promise(function (r) { setTimeout(r, 600 * attempt); });
                      }
                      var ok = await fetchWithTimeout(url, payload.blob, REQUEST_TIMEOUT_MS);
                      if (ok) {
                        return { ok: true, sentBytes: payload.blob.size };
                      }
                    }
                    return { ok: false, sentBytes: 0 };
                  }

                  async function runQueue(targetStates) {
                    var queue = [];
                    for (var i = 0; i < items.length; i++) {
                      if (targetStates.indexOf(items[i].state) >= 0) queue.push(items[i]);
                    }
                    if (queue.length === 0) return;

                    isUploading = true;
                    hdToggle.disabled = true;
                    showBanner('', '');
                    progressWrap.classList.add('show');
                    updateSummary();

                    var total = queue.length;
                    var doneCount = 0;
                    var okCount = 0;
                    var uploadedBytes = 0;
                    var startTime = performance.now();
                    var cursor = 0;

                    function refreshProgress() {
                      var pct = total > 0 ? Math.round((doneCount / total) * 100) : 0;
                      progressBar.style.width = pct + '%';
                      progressLabel.textContent = '已完成 ' + doneCount + ' / ' + total + ' 张';
                      var sec = Math.max(0.1, (performance.now() - startTime) / 1000);
                      var mbps = (uploadedBytes / (1024 * 1024)) / sec;
                      speedLabel.textContent = mbps.toFixed(2) + ' MB/s';
                    }

                    refreshProgress();

                    async function worker() {
                      while (true) {
                        var idx = cursor++;
                        if (idx >= queue.length) return;
                        var item = queue[idx];
                        setItemState(item, 'uploading', '传输中');
                        var res = await uploadSingle(item);
                        doneCount++;
                        if (res.ok) {
                          okCount++;
                          uploadedBytes += res.sentBytes;
                          setItemState(item, 'done');
                        } else {
                          setItemState(item, 'error');
                        }
                        refreshProgress();
                      }
                    }

                    var workerCount = Math.min(CONCURRENCY, queue.length);
                    var workers = [];
                    for (var w = 0; w < workerCount; w++) workers.push(worker());
                    await Promise.all(workers);

                    isUploading = false;
                    hdToggle.disabled = false;
                    updateSummary();

                    if (okCount === total) {
                      showBanner('✨ ' + okCount + ' 张照片已全部极速送达电脑 3D 照片宇宙！', 'ok');
                    } else {
                      showBanner('已完成 ' + okCount + '/' + total + ' 张，有 ' + (total - okCount) + ' 张失败，可点击「重试失败」补传。', 'err');
                    }
                  }

                  uploadBtn.addEventListener('click', function () {
                    runQueue(['pending', 'error']);
                  });

                  retryBtn.addEventListener('click', function () {
                    runQueue(['error']);
                  });
                })();
              </script>
            </body>
            </html>
            """;

        return html
            .Replace("__TOKEN_QUERY__", tokenQuery, StringComparison.Ordinal)
            .Replace("__MODE_BADGE__", modeBadge, StringComparison.Ordinal)
            .Replace("__IS_TUNNEL__", isTunnel ? "true" : "false", StringComparison.Ordinal);
    }
}