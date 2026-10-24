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

    private static readonly object Sync = new();
    private static TcpListener? _listener;
    private static CancellationTokenSource? _cts;

    public static int Port { get; private set; } = -1;
    public static string LocalIp { get; private set; } = "127.0.0.1";
    public static bool FellBack { get; private set; }
    public static bool IsRunning { get; private set; }
    public static string ErrorMessage { get; private set; } = "";
    public static string BaseUrl => IsRunning ? $"http://{LocalIp}:{Port}" : "";

    /// <summary>照片上传完成时触发；参数是给前端 PostWebMessageAsJson 用的 JSON。</summary>
    public static event Action<string>? PhotoReceived;

    /// <summary>防火墙入站规则名（检测与添加使用同一个名字，前后一致）。</summary>
    private const string FirewallRuleName = "AeroVerse";

    /// <summary>防火墙入站规则的最终状态（App 启动时由 EnsureFirewallRule 写入）。</summary>
    public static FirewallRuleStatus FirewallStatus { get; private set; } = FirewallRuleStatus.Unknown;

    /// <summary>防火墙入站规则检测/添加的最终状态。</summary>
    public enum FirewallRuleStatus
    {
        Unknown,  // 尚未检测
        Allowed,  // 原本已存在放行规则
        Added,    // 本次通过管理员提权成功添加
        Denied,   // 用户在 UAC 弹窗上点了「否」拒绝提权
        Failed,   // 其他原因导致添加失败
    }

    /// <summary>
    /// 只做检测（不弹 UAC）：系统中是否已存在「针对当前程序」的防火墙入站规则。
    /// </summary>
    public static bool FirewallRuleExists()
    {
        try
        {
            string exePath = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrEmpty(exePath))
            {
                return false;
            }

            string output = RunHiddenCommand(
                $"netsh advfirewall firewall show rule name=\"{FirewallRuleName}\"");

            // 输出里必须同时出现规则名与当前程序路径，才算已放行（避免旧路径同名规则被误判为已放行）
            return output.Contains(FirewallRuleName, StringComparison.OrdinalIgnoreCase)
                && output.Contains(exePath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 检测 + （若缺失）以管理员身份提权添加防火墙入站规则。
    /// 结果写入 <see cref="FirewallStatus"/> 并返回；本方法绝不让异常外抛。
    /// </summary>
    public static FirewallRuleStatus EnsureFirewallRule()
    {
        try
        {
            if (FirewallRuleExists())
            {
                FirewallStatus = FirewallRuleStatus.Allowed;
            }
            else
            {
                FirewallStatus = AddFirewallRule();
            }
        }
        catch (Exception ex)
        {
            // 用户在 UAC 弹窗点了「否」会抛 Win32Exception(1223)，其余异常一律按「添加失败」处理
            FirewallStatus = ex is System.ComponentModel.Win32Exception win32
                && win32.NativeErrorCode == 1223
                ? FirewallRuleStatus.Denied
                : FirewallRuleStatus.Failed;
        }

        return FirewallStatus;
    }

    /// <summary>
    /// 通过 Process.Start(Verb="runas") 弹出 UAC 提权，执行 netsh 添加入站规则。
    /// </summary>
    private static FirewallRuleStatus AddFirewallRule()
    {
        string exePath = Environment.ProcessPath ?? string.Empty;
        if (string.IsNullOrEmpty(exePath))
        {
            return FirewallRuleStatus.Failed;
        }

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            // 用 cmd /c 包装，保证带引号的 exe 路径能被正确解析
            Arguments = $"/c netsh advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow program=\"{exePath}\" enable=yes",
            Verb = "runas",           // 以管理员身份运行，触发 UAC 弹窗
            UseShellExecute = true,   // Verb 生效必须开启 ShellExecute
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        using var process = Process.Start(psi);
        if (process == null)
        {
            return FirewallRuleStatus.Failed;
        }

        process.WaitForExit();
        return process.ExitCode == 0 ? FirewallRuleStatus.Added : FirewallRuleStatus.Failed;
    }

    /// <summary>
    /// 静默执行一条命令（无窗口），返回标准输出 + 标准错误拼在一起的文本。
    /// </summary>
    private static string RunHiddenCommand(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process == null)
            {
                return string.Empty;
            }

            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return stdout + "\n" + stderr;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static void Start()
    {
        lock (Sync)
        {
            if (IsRunning) return;

            // 启动 TcpListener 之前，先确保防火墙入站规则已放行当前程序；
            // 否则手机连不上（多数 Windows 防火墙会拦截非 loopback 的入站监听）。
            EnsureFirewallRule();

            Stop();
            ErrorMessage = "";
            LocalIp = FindLocalIp();
            FellBack = false;
            Port = -1;
            _listener = null;

            string? lastError = null;
            for (int port = PortStart; port <= PortEnd; port++)
            {
                try
                {
                    var listener = new TcpListener(IPAddress.Any, port);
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
                ErrorMessage = $"端口 {PortStart}~{PortEnd} 都被占用（{lastError ?? "未知原因"}）";
                return;
            }

            _cts = new CancellationTokenSource();
            IsRunning = true;

            TcpListener listenerRef = _listener;
            CancellationToken ct = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listenerRef, ct));
        }
    }

    public static void Stop()
    {
        IsRunning = false;
        Port = -1;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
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
        {
            try
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 15000;
                using var stream = client.GetStream();

                (string header, byte[] leftover) = await ReadHeadersAsync(stream).ConfigureAwait(false);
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

                if (method == "GET" && (path == "/" || path == "/index.html" || path == "/upload"))
                {
                    await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(BuildUploadPage())).ConfigureAwait(false);
                }
                else if (method == "GET" && path == "/list")
                {
                    await WriteResponseAsync(stream, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(BuildPhotoListJson())).ConfigureAwait(false);
                }
                else if (method == "POST" && path == "/upload")
                {
                    await HandleUploadAsync(stream, headers, query, leftover).ConfigureAwait(false);
                }
                else if (method == "OPTIONS")
                {
                    await WriteResponseAsync(stream, 204, "text/plain; charset=utf-8", Array.Empty<byte>()).ConfigureAwait(false);
                }
                else
                {
                    await WriteResponseAsync(stream, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found")).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>读取到 "\\r\\n\\r\\n" 为止的请求头，并返回读到的多余字节（body 开头）。</summary>
    private static async Task<(string Header, byte[] Leftover)> ReadHeadersAsync(NetworkStream stream)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();

        while (true)
        {
            int n = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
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

    private static async Task HandleUploadAsync(NetworkStream stream, Dictionary<string, string> headers, string query, byte[] bodyStart)
    {
        // 1) 一次性把整个请求体读完整：优先按 Content-Length 精确读取；若浏览器用了 chunked 则按块读。
        //    关键原则：绝不“一直 Read 直到流关闭”，否则手机端会一直等、转圈没反应。
        byte[] body = await ReadRequestBodyAsync(stream, headers, bodyStart).ConfigureAwait(false);
        if (body.Length == 0)
        {
            await WriteJsonAsync(stream, 400, "空内容").ConfigureAwait(false);
            return;
        }

        // 2) 解析 multipart/form-data：先把数据完整读进内存，再在内存里找边界，全程不再碰网络流，自然没有死循环。
        string? fileName = null;
        byte[] fileBytes = body;

        string? boundary = ExtractBoundary(headers);
        if (!string.IsNullOrEmpty(boundary))
        {
            ParseMultipart(body, boundary, out fileName, out byte[]? parsedBytes);
            if (parsedBytes == null || parsedBytes.Length == 0)
            {
                await WriteJsonAsync(stream, 400, "没有找到图片数据").ConfigureAwait(false);
                return;
            }
            fileBytes = parsedBytes;
        }

        // 3) 兜底文件名：优先 multipart 里的 filename，其次查询参数 / 自定义头，最后按时间生成
        string finalName = string.IsNullOrEmpty(fileName) ? GetFileName(headers, query) : fileName!;

        // 4) 保存原图 + 生成缩略图
        string? thumb = await MtpHelper.ImportDroppedPhotoAsync(finalName, fileBytes).ConfigureAwait(false);
        if (thumb == null)
        {
            await WriteJsonAsync(stream, 500, "图片处理失败").ConfigureAwait(false);
            return;
        }

        // 5) 给手机端返回明确的 200 + {"status":"ok"}，前端据此弹出“上传成功”
        string original = MtpHelper.GetLastOriginal() ?? "";
        await WriteJsonAsync(stream, 200, null, thumb, original).ConfigureAwait(false);
        RaisePhotoReceived();
    }

    /// <summary>
    /// 读取完整请求体。有 Content-Length 就精确读那么多；chunked 则按块读。
    /// 两者都没有时返回已经读到的初始字节。绝不做“读到 0 为止”的裸循环。
    /// </summary>
    private static async Task<byte[]> ReadRequestBodyAsync(NetworkStream stream, Dictionary<string, string> headers, byte[] bodyStart)
    {
        using var body = new MemoryStream();
        if (bodyStart.Length > 0) body.Write(bodyStart, 0, bodyStart.Length);

        bool chunked = headers.TryGetValue("Transfer-Encoding", out string? te) &&
                       te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? cl) && int.TryParse(cl, out int parsed))
        {
            contentLength = parsed;
        }

        if (chunked)
        {
            byte[] rest = await ReadChunkedBodyAsync(stream).ConfigureAwait(false);
            if (rest.Length > 0) body.Write(rest, 0, rest.Length);
        }
        else
        {
            int remaining = contentLength - (int)body.Length;
            if (remaining > 0)
            {
                byte[] buf = new byte[Math.Min(remaining, 64 * 1024)];
                int total = 0;
                while (total < remaining)
                {
                    int toRead = Math.Min(buf.Length, remaining - total);
                    int n = await stream.ReadAsync(buf, 0, toRead).ConfigureAwait(false);
                    if (n <= 0) break;
                    body.Write(buf, 0, n);
                    total += n;
                }
            }
        }

        return body.ToArray();
    }

    /// <summary>按 chunked 分块读到底。“0 长度块”是明确的结束标志，绝不会无限读取。</summary>
    private static async Task<byte[]> ReadChunkedBodyAsync(NetworkStream stream)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            string line = await ReadAsciiLineAsync(stream).ConfigureAwait(false);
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

            byte[] chunk = new byte[size];
            int got = await ReadExactAsync(stream, chunk, 0, size).ConfigureAwait(false);
            if (got < size) break;
            ms.Write(chunk, 0, got);

            // 每个数据块后面的 CRLF
            byte[] crlf = new byte[2];
            await ReadExactAsync(stream, crlf, 0, 2).ConfigureAwait(false);
        }

        return ms.ToArray();
    }

    /// <summary>精确读取 count 个字节；连接提前关闭时返回实际读到的字节数。</summary>
    private static async Task<int> ReadExactAsync(NetworkStream stream, byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = await stream.ReadAsync(buffer, offset + total, count - total).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>读一行（返回不带结尾换行符的内容）。</summary>
    private static async Task<string> ReadAsciiLineAsync(NetworkStream stream)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);
            if (n <= 0) break;
            if (one[0] == (byte)'\n') break;
            if (one[0] == (byte)'\r') continue;
            sb.Append((char)one[0]);
        }
        return sb.ToString();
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
    /// 在“已完整读入内存”的字节里解析 multipart。用 Latin1 保证二进制字节无损 round-trip，
    /// 靠 --boundary 定位，取出 filename 和文件内容。全程只在内存里执行，不碰网络流。
    /// </summary>
    private static void ParseMultipart(byte[] body, string boundary, out string? fileName, out byte[]? fileBytes)
    {
        fileName = null;
        fileBytes = null;

        string text = Encoding.Latin1.GetString(body);
        string delim = "--" + boundary;

        int from = 0;
        while (true)
        {
            int partStart = text.IndexOf(delim, from, StringComparison.Ordinal);
            if (partStart < 0) break;

            int after = partStart + delim.Length;

            // 结束边界：--boundary--
            if (after + 1 < text.Length && text[after] == '-' && text[after + 1] == '-')
            {
                break;
            }

            if (after + 1 < text.Length && text[after] == '\r' && text[after + 1] == '\n')
            {
                int headStart = after + 2;
                int headEnd = text.IndexOf("\r\n\r\n", headStart, StringComparison.Ordinal);
                if (headEnd < 0) break;

                string partHeaders = text.Substring(headStart, headEnd - headStart);
                int contentStart = headEnd + 4;
                int next = text.IndexOf(delim, contentStart, StringComparison.Ordinal);
                int contentEnd = next >= 0 ? next : text.Length;

                // 去掉边界前的换行符
                while (contentEnd > contentStart && (text[contentEnd - 1] == '\r' || text[contentEnd - 1] == '\n'))
                {
                    contentEnd--;
                }

                if (contentEnd > contentStart)
                {
                    string? fn = ExtractFilename(partHeaders);
                    if (fn != null)
                    {
                        fileName = fn;
                        fileBytes = Encoding.Latin1.GetBytes(text.Substring(contentStart, contentEnd - contentStart));
                    }
                }

                if (next < 0) break;
                from = next + delim.Length;
            }
            else
            {
                from = after; // 结构异常时往前走，避免死循环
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
    /// 读取 D:\AeroVerse_Cache 里的全部缩略图与原图，按写入时间排序后拼成 JSON 列表，
    /// 供前端收到「新照片」通知后全量重建 3D 照片宇宙。
    /// 返回格式：{"photos":[{"thumb":"thumbs/xxx.jpg","original":"originals/yyy.jpg"}, ...]}
    /// </summary>
    private static string BuildPhotoListJson()
    {
        try
        {
            MtpHelper.EnsureDirectories();

            var thumbs = Directory.GetFiles(MtpHelper.ThumbsDir)
                .OrderBy(f => File.GetLastWriteTimeUtc(f))
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(f => "thumbs/" + Path.GetFileName(f))
                .ToList();

            var originals = Directory.GetFiles(MtpHelper.OriginalsDir)
                .OrderBy(f => File.GetLastWriteTimeUtc(f))
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(f => "originals/" + Path.GetFileName(f))
                .ToList();

            int count = Math.Min(thumbs.Count, originals.Count);
            var items = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                items.Add("{\"thumb\":\"" + JsonEscape(thumbs[i]) + "\",\"original\":\"" + JsonEscape(originals[i]) + "\"}");
            }

            return "{\"photos\":[" + string.Join(",", items) + "]}";
        }
        catch
        {
            return "{\"photos\":[]}";
        }
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int status, string? error, string? thumb = null, string? original = null)
    {
        string body = error != null
            ? $"{{\"status\":\"error\",\"error\":\"{JsonEscape(error)}\"}}"
            : $"{{\"status\":\"ok\",\"thumb\":\"{thumb ?? ""}\",\"original\":\"{original ?? ""}\"}}";

        await WriteResponseAsync(stream, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(body)).ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string contentType, byte[] body)
    {
        string reason = status switch
        {
            200 => "OK",
            204 => "No Content",
            400 => "Bad Request",
            404 => "Not Found",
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
        await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>找到电脑用于局域网的真实 IPv4：跳过 VPN / 虚拟网卡，优先 192.168.x.x 且带网关的物理网卡。</summary>
    private static string FindLocalIp()
    {
        // 按「优先级」挑选局域网地址，而不是谁先出现就选谁：
        // 手机访问电脑需要的是真实物理网卡的 192.168.x.x，而不是 VPN/虚拟网卡的 10.x 之类的假内网地址。
        // 0 = 192.168.x.x 且带网关（最优），1 = 任意私有 IP 且带网关，
        // 2 = 192.168.x.x 无网关，3 = 任意私有 IP 无网关，4 = 其它 IPv4 兜底。
        string? best = null;
        int bestRank = int.MaxValue;

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                // 跳过 Radmin / Wintun / TAP / 蓝牙 / 各种虚拟网卡，避免拿到假 IP
                string desc = (ni.Description ?? "") + " " + (ni.Name ?? "");
                if (LooksLikeVirtualAdapter(desc)) continue;

                bool hasGateway = ni.GetIPProperties().GatewayAddresses.Count > 0;

                foreach (UnicastIPAddressInformation addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = addr.Address.ToString();
                    if (ip == "127.0.0.1") continue;

                    bool is192 = ip.StartsWith("192.168.", StringComparison.Ordinal);
                    bool isPrivate = IsPrivateIPv4(ip);

                    int rank;
                    if (isPrivate && is192 && hasGateway) rank = 0;
                    else if (isPrivate && hasGateway) rank = 1;
                    else if (is192) rank = 2;
                    else if (isPrivate) rank = 3;
                    else rank = 4;

                    if (rank < bestRank)
                    {
                        bestRank = rank;
                        best = ip;
                    }
                }
            }
        }
        catch
        {
        }

        return best ?? "127.0.0.1";
    }

    /// <summary>识别常见的 VPN / 虚拟 / 隧道网卡名称，避免误选成局域网 IP。</summary>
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

    private static string BuildUploadPage()
    {
        return """
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>AeroVerse 手机传图</title>
            <style>
              :root { color-scheme: dark; }
              * { box-sizing: border-box; }
              body { margin: 0; padding: 24px 16px; font-family: -apple-system, "PingFang SC", "Microsoft YaHei", sans-serif; background: #0f1115; color: #eaeaea; min-height: 100vh; }
              h1 { font-size: 22px; letter-spacing: 1px; margin: 0 0 6px; }
              .sub { color: #8b93a1; font-size: 13px; margin: 0 0 20px; }
              .card { background: rgba(255,255,255,.06); border: 1px solid rgba(255,255,255,.14); border-radius: 16px; padding: 16px; }
              input[type=file] { display: block; width: 100%; margin-bottom: 14px; color: #c7cdd8; font-size: 15px; }
              button { width: 100%; padding: 13px 0; border: 0; border-radius: 999px; background: linear-gradient(90deg,#6ec1ff,#9b6cff); color: #0b0d12; font-size: 17px; font-weight: 600; letter-spacing: 2px; cursor: pointer; }
              button:active { transform: scale(.98); }
              #status { margin-top: 14px; font-size: 13px; color: #a7aebc; line-height: 1.7; word-break: break-all; }
            </style>
            </head>
            <body>
              <h1>📱 上传照片到 AeroVerse</h1>
              <p class="sub">选择照片后点「上传」，照片会自动跑到电脑的 3D 场景里。</p>
              <div class="card">
                <input id="files" type="file" multiple accept="image/*" />
                <button id="upload" type="button">上传</button>
                <div id="status"></div>
              </div>
              <script>
                var status = document.getElementById('status');
                function setStatus(t) { status.textContent = t; }

                async function upload() {
                  var input = document.getElementById('files');
                  if (!input.files || input.files.length === 0) {
                    alert('请先选择照片');
                    return;
                  }

                  var files = input.files;
                  var total = files.length;

                  // 前端循环单发：一次只发一张，逐个 await，绝不一次性塞多个文件，
                  // 避免后端 TcpListener 解析多个文件时崩溃。
                  for (var i = 0; i < total; i++) {
                    var f = files[i];
                    setStatus('正在上传第 ' + (i + 1) + '/' + total + ' 张：' + f.name + ' …');

                    // 用 FormData 上传。千万不要手动写 Content-Type 头：
                    // 浏览器会自动带上 multipart/form-data 并生成唯一的 boundary，
                    // 这才是唯一正确的做法（手动写反而会丢掉 boundary，导致服务器解析失败）。
                    var fd = new FormData();
                    fd.append('file', f, f.name);

                    try {
                      var res = await fetch('/upload', { method: 'POST', body: fd });
                      var data = null;
                      try { data = await res.json(); } catch (err) { data = null; }

                      if (!res.ok || !data || data.status !== 'ok') {
                        setStatus('❌ 第 ' + (i + 1) + '/' + total + ' 张上传失败：' + (data && data.error ? data.error : ('HTTP ' + res.status)));
                        alert('上传失败，请重试');
                        return;
                      }
                    } catch (err) {
                      setStatus('❌ 第 ' + (i + 1) + '/' + total + ' 张上传失败：网络错误或服务器未响应');
                      alert('上传失败，请重试');
                      return;
                    }
                  }

                  setStatus('✅ ' + total + ' 张照片全部上传成功！');
                  alert('上传成功');
                  input.value = '';
                }

                document.getElementById('upload').addEventListener('click', upload);
              </script>
            </body>
            </html>
            """;
    }
}