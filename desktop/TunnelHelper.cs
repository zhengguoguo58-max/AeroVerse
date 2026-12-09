using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AeroVerseDesktop;

/// <summary>
/// 跨网 HTTPS 临时穿透管理：
/// 1) 优先使用 Cloudflare Quick Tunnel（免费、免账号、官方 HTTPS、支持大文件上传、微信/相机扫码直开）；
///    首次使用若本机未安装 cloudflared，会自动下载官方单文件到 %LOCALAPPDATA%\AeroVerse\tools\cloudflared.exe。
/// 2) 若无法下载 cloudflared（如 GitHub 不可达），自动回退到 Windows 自带 ssh.exe（localhost.run）。
/// </summary>
public static class TunnelHelper
{
    private const string CloudflaredDownloadUrl =
        "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";

    private static readonly Regex TryCloudflareRegex =
        new(@"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LocalhostRunRegex =
        new(@"https://[a-z0-9-]+\.(?:lhr\.life|localhost\.run)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly object Sync = new();
    private static Process? _process;
    private static int _activePort = -1;
    private static string _publicUrl = "";
    private static string _provider = "";
    private static string _lastError = "";
    private static Task<TunnelStartResult>? _startingTask;

    public static bool IsRunning
    {
        get
        {
            lock (Sync)
            {
                return _process != null && !_process.HasExited && !string.IsNullOrEmpty(_publicUrl);
            }
        }
    }

    public static string PublicUrl
    {
        get { lock (Sync) return IsRunning ? _publicUrl : ""; }
    }

    public static string Provider
    {
        get { lock (Sync) return IsRunning ? _provider : ""; }
    }

    public static string LastError
    {
        get { lock (Sync) return _lastError; }
    }

    public sealed record TunnelStartResult(bool Ok, string Url, string Provider, string Error);

    private static string ToolsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AeroVerse",
        "tools");

    private static string LocalCloudflaredPath => Path.Combine(ToolsDir, "cloudflared.exe");

    /// <summary>
    /// 启动或复用指向 http://127.0.0.1:{localPort} 的临时 HTTPS 隧道。
    /// forceRestart=true 时强制重建新隧道（供前端「刷新通道」按钮使用）。
    /// </summary>
    public static Task<TunnelStartResult> StartAsync(int localPort, bool forceRestart = false)
    {
        if (localPort <= 0)
        {
            return Task.FromResult(new TunnelStartResult(false, "", "", "本地服务尚未启动"));
        }

        lock (Sync)
        {
            if (!forceRestart && _process != null && !_process.HasExited && _activePort == localPort && !string.IsNullOrEmpty(_publicUrl))
            {
                return Task.FromResult(new TunnelStartResult(true, _publicUrl, _provider, ""));
            }

            if (!forceRestart && _startingTask != null && !_startingTask.IsCompleted && _activePort == localPort)
            {
                return _startingTask;
            }

            StopLocked();
            _activePort = localPort;
            _lastError = "";
            _startingTask = StartInternalAsync(localPort);
            return _startingTask;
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
        _publicUrl = "";
        _provider = "";
        _activePort = -1;

        if (_process != null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            try { _process.Dispose(); } catch { }
            _process = null;
        }
    }

    /// <summary>
    /// 后台预热：软件启动后若本机已准备好 cloudflared（或静默下载完成后），提前建立 1 条待命隧道，
    /// 让用户点开「手机传图」时 0 毫秒直接出码，无需等待。
    /// </summary>
    public static void PrewarmInBackground(int localPort)
    {
        if (localPort <= 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await StartAsync(localPort, forceRestart: false).ConfigureAwait(false);
            }
            catch
            {
            }
        });
    }

    private static async Task<TunnelStartResult> StartInternalAsync(int localPort)
    {
        string cfError = "";

        // 1) 优先尝试 cloudflared（单次快速建连）
        string? cloudflaredExe = await EnsureCloudflaredAsync().ConfigureAwait(false);
        if (!string.IsNullOrEmpty(cloudflaredExe))
        {
            var cfResult = await StartProcessAndWaitReadyAsync(
                cloudflaredExe,
                $"tunnel --no-autoupdate --protocol http2 --url http://127.0.0.1:{localPort}",
                TryCloudflareRegex,
                "Registered tunnel connection",
                "Cloudflare Tunnel",
                TimeSpan.FromSeconds(15),
                bypassProxyEnv: false).ConfigureAwait(false);

            if (cfResult.Ok)
            {
                return cfResult;
            }

            // 如果经系统代理触发 429，尝试绕过环境变量代理直连一次（走本机真实宽带 IP 通常不会 429）
            if (cfResult.Error.Contains("429", StringComparison.OrdinalIgnoreCase))
            {
                var directResult = await StartProcessAndWaitReadyAsync(
                    cloudflaredExe,
                    $"tunnel --no-autoupdate --protocol http2 --url http://127.0.0.1:{localPort}",
                    TryCloudflareRegex,
                    "Registered tunnel connection",
                    "Cloudflare Tunnel",
                    TimeSpan.FromSeconds(12),
                    bypassProxyEnv: true).ConfigureAwait(false);

                if (directResult.Ok)
                {
                    return directResult;
                }
            }

            cfError = cfResult.Error;
        }

        // 2) 回退方案：使用 Windows 自带 ssh.exe 连接 localhost.run（免安装、零配置）
        string? sshExe = FindExecutable("ssh.exe");
        if (!string.IsNullOrEmpty(sshExe))
        {
            var sshResult = await StartProcessAndWaitReadyAsync(
                sshExe,
                $"-T -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o BatchMode=yes -o ConnectTimeout=8 -o ServerAliveInterval=30 -R 80:127.0.0.1:{localPort} nokey@localhost.run",
                LocalhostRunRegex,
                null,
                "localhost.run (SSH)",
                TimeSpan.FromSeconds(10),
                bypassProxyEnv: false).ConfigureAwait(false);

            if (sshResult.Ok)
            {
                return sshResult;
            }
        }

        string err = !string.IsNullOrEmpty(cfError)
            ? cfError
            : "跨网穿透启动失败，请检查网络或切换代理节点后重试";
        lock (Sync)
        {
            _lastError = err;
        }
        return new TunnelStartResult(false, "", "", err);
    }

    private static async Task<TunnelStartResult> StartProcessAndWaitReadyAsync(
        string fileName,
        string arguments,
        Regex urlRegex,
        string? requiredReadyMarker,
        string providerName,
        TimeSpan timeout,
        bool bypassProxyEnv)
    {
        var readyTcs = new TaskCompletionSource<(string? Url, string? FastError)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };

        if (bypassProxyEnv)
        {
            psi.Environment["HTTP_PROXY"] = "";
            psi.Environment["HTTPS_PROXY"] = "";
            psi.Environment["ALL_PROXY"] = "";
            psi.Environment["http_proxy"] = "";
            psi.Environment["https_proxy"] = "";
            psi.Environment["all_proxy"] = "";
            psi.Environment["NO_PROXY"] = "*";
        }

        Process? proc = null;
        try
        {
            proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

            string? discoveredUrl = null;
            bool markerSeen = string.IsNullOrEmpty(requiredReadyMarker);

            void TryComplete()
            {
                if (!string.IsNullOrEmpty(discoveredUrl) && markerSeen)
                {
                    readyTcs.TrySetResult((discoveredUrl, null));
                }
            }

            void InspectLine(string? line)
            {
                if (string.IsNullOrEmpty(line)) return;

                // 快速失败：遇到 Cloudflare 429 限流立刻返回明确提示，不傻等超时
                if (line.Contains("status 429", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase))
                {
                    readyTcs.TrySetResult((null, "当前出口 IP 触发 Cloudflare 429 限流，请切换代理节点或稍等 2 分钟后重试"));
                    return;
                }

                if (string.IsNullOrEmpty(discoveredUrl))
                {
                    Match m = urlRegex.Match(line);
                    if (m.Success)
                    {
                        discoveredUrl = m.Value.TrimEnd('/');
                        TryComplete();
                    }
                }

                if (!markerSeen && !string.IsNullOrEmpty(requiredReadyMarker) &&
                    line.Contains(requiredReadyMarker, StringComparison.OrdinalIgnoreCase))
                {
                    markerSeen = true;
                    TryComplete();
                }
            }

            proc.OutputDataReceived += (_, e) => InspectLine(e.Data);
            proc.ErrorDataReceived += (_, e) => InspectLine(e.Data);
            proc.Exited += (_, _) => readyTcs.TrySetResult((null, null));

            if (!proc.Start())
            {
                proc.Dispose();
                return new TunnelStartResult(false, "", providerName, "无法启动隧道进程");
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var cts = new CancellationTokenSource(timeout);
            using var reg = cts.Token.Register(() => readyTcs.TrySetResult((null, null)));

            var (url, fastError) = await readyTcs.Task.ConfigureAwait(false);
            if (!string.IsNullOrEmpty(fastError))
            {
                KillAndDispose(proc);
                return new TunnelStartResult(false, "", providerName, fastError);
            }

            if (string.IsNullOrEmpty(url) || proc.HasExited)
            {
                KillAndDispose(proc);
                return new TunnelStartResult(false, "", providerName, $"{providerName} 连接超时");
            }

            // 隧道已注册成功后仅缓冲 1.5 秒等待边缘 DNS 生效，不再从本机发可能被代理误拦截的 HEAD 探测
            await Task.Delay(1500).ConfigureAwait(false);
            if (proc.HasExited)
            {
                KillAndDispose(proc);
                return new TunnelStartResult(false, "", providerName, $"{providerName} 进程意外退出");
            }

            lock (Sync)
            {
                _process = proc;
                _publicUrl = url;
                _provider = providerName;
                _lastError = "";
            }
            return new TunnelStartResult(true, url, providerName, "");
        }
        catch (Exception ex)
        {
            KillAndDispose(proc);
            return new TunnelStartResult(false, "", providerName, ex.Message);
        }
    }

    private static void KillAndDispose(Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { }
        try { proc.Dispose(); } catch { }
    }

    private static async Task<string?> EnsureCloudflaredAsync()
    {
        // 1) 优先查找已安装版本（软件内置 tools 目录 -> %LOCALAPPDATA% -> 系统 PATH）
        string bundled = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools", "cloudflared.exe");
        if (File.Exists(bundled)) return bundled;
        if (File.Exists(LocalCloudflaredPath) && new FileInfo(LocalCloudflaredPath).Length > 1_000_000)
        {
            return LocalCloudflaredPath;
        }

        string? inPath = FindExecutable("cloudflared.exe");
        if (!string.IsNullOrEmpty(inPath)) return inPath;

        // 2) 自动下载官方单文件（自动沿用 Windows 系统代理 / Clash 代理）
        try
        {
            Directory.CreateDirectory(ToolsDir);
            string tempPath = LocalCloudflaredPath + ".downloading";

            using var handler = new HttpClientHandler
            {
                UseProxy = true,
                AllowAutoRedirect = true,
            };
            using var http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(120),
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AeroVerseDesktop/1.0");

            using var resp = await http.GetAsync(CloudflaredDownloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            await using (var remote = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            await using (var local = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await remote.CopyToAsync(local).ConfigureAwait(false);
            }

            if (new FileInfo(tempPath).Length < 1_000_000)
            {
                try { File.Delete(tempPath); } catch { }
                return null;
            }

            File.Move(tempPath, LocalCloudflaredPath, overwrite: true);
            return LocalCloudflaredPath;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindExecutable(string exeName)
    {
        try
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv)) return null;

            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
        }
        return null;
    }
}
