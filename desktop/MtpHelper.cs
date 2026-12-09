using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AeroVerseDesktop;

/// <summary>
/// 本地照片导入的缓存工具：把前端选中的本地图片字节保存到本地缓存目录，
/// 并生成 300x300 缩略图。全程只做本地文件 + WPF 图像处理，绝不涉及 MTP / Shell32 / COM 枚举。
/// </summary>
public static class MtpHelper
{
    public static readonly string CacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AeroVerse",
        "Cache");

    private const int ThumbSize = 300;
    private const int JpegQuality = 85;

    private static readonly object Sync = new();

    /// <summary>按选择顺序记录“原图相对路径”，供前端按索引按需拉取原图。</summary>
    private static List<string> _originals = new();

    public static string OriginalsDir => Path.Combine(CacheRoot, "originals");
    public static string ThumbsDir => Path.Combine(CacheRoot, "thumbs");

    private static volatile bool _dirsEnsured;

    /// <summary>确保缩略图、原图子目录存在。</summary>
    public static void EnsureDirectories()
    {
        if (_dirsEnsured && Directory.Exists(OriginalsDir) && Directory.Exists(ThumbsDir))
        {
            return;
        }
        Directory.CreateDirectory(OriginalsDir);
        Directory.CreateDirectory(ThumbsDir);
        _dirsEnsured = true;
    }

    /// <summary>清空旧缓存并复位原图索引（每次开始新一批导入前调用）。</summary>
    public static void ClearCache()
    {
        lock (Sync)
        {
            _originals = new List<string>();
        }

        foreach (string dir in new[] { OriginalsDir, ThumbsDir })
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (string file in Directory.GetFiles(dir))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // 删除失败不影响本次导入
                }
            }
        }
    }

    /// <summary>
    /// 彻底删除整个缓存目录（含 originals / thumbs，以及历史方案遗留的空目录）。
    /// 一般在程序退出时调用，避免测试导入的原图长期占用磁盘（例如 D:\AeroVerse_Cache）。
    /// 删除失败（如文件仍被 WebView2 占用）时静默处理，不阻塞程序退出。
    /// </summary>
    public static void DeleteEntireCache()
    {
        lock (Sync)
        {
            _originals = new List<string>();
        }

        try
        {
            if (Directory.Exists(CacheRoot))
            {
                Directory.Delete(CacheRoot, true);
            }
        }
        catch
        {
            // 删除失败时静默返回，不影响程序退出
        }
    }

    /// <summary>保存原图并生成同 ID 缩略图（原图异步落盘与多核缩略图生成并行执行，跑满本机 CPU/SSD 上限）。</summary>
    public static async Task<(string Thumb, string Original)?> ImportPhotoAsync(string fileName, byte[] bytes)
    {
        EnsureDirectories();

        string id = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}";
        string ext = NormalizeExtension(fileName);
        string originalRelative = "originals/" + id + ext;
        string originalFullPath = Path.Combine(OriginalsDir, id + ext);

        // 原图磁盘写入与缩略图解码缩放并行执行，消除串行等待
        Task writeOriginalTask = File.WriteAllBytesAsync(originalFullPath, bytes);
        Task<string?> thumbTask = MakeThumbnailAsync(bytes, id);

        await Task.WhenAll(writeOriginalTask, thumbTask).ConfigureAwait(false);
        string? thumbRelative = thumbTask.Result;
        if (thumbRelative == null)
        {
            try { File.Delete(originalFullPath); } catch { }
            return null;
        }

        RegisterOriginal(originalRelative);
        return (thumbRelative, originalRelative);
    }

    /// <summary>保存原图并加入索引，再生成缩略图；返回缩略图相对路径（失败返回 null）。</summary>
    public static async Task<string?> ImportDroppedPhotoAsync(string fileName, byte[] bytes)
    {
        var result = await ImportPhotoAsync(fileName, bytes).ConfigureAwait(false);
        return result?.Thumb;
    }

    private static void RegisterOriginal(string relativePath)
    {
        lock (Sync)
        {
            _originals.Add(relativePath);
        }
    }

    /// <summary>按索引返回原图相对路径；越界返回 null。</summary>
    public static string? GetOriginal(int index)
    {
        lock (Sync)
        {
            return index >= 0 && index < _originals.Count ? _originals[index] : null;
        }
    }

    /// <summary>生成缩略图（WPF 图像处理需要 STA 线程），返回相对路径（thumbs/{id}.jpg）。</summary>
    private static Task<string?> MakeThumbnailAsync(byte[] bytes, string id)
    {
        return RunSta(() => MakeThumbnail(bytes, id));
    }

    private static string? MakeThumbnail(byte[] bytes, string id)
    {
        try
        {
            string name = id + ".jpg";
            string relative = Path.Combine("thumbs", name);
            string full = Path.Combine(CacheRoot, relative);

            return SaveThumbnail(bytes, full) ? relative.Replace('\\', '/') : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 用 WIC DCT 快速降采样把图片字节转成 300x300 以内的小 JPG（自动纠正 EXIF 方向）。
    /// 先 DelayCreation 只读图片头（<0.2ms）获取原始宽高和 EXIF 方向，再指定 DecodePixelWidth/Height 直接降采样解码，
    /// 比全尺寸解码快 10~20 倍且内存占用降低 99%。
    /// </summary>
    private static bool SaveThumbnail(byte[] bytes, string destPath)
    {
        try
        {
            int rawWidth = 0;
            int rawHeight = 0;
            int orientation = 1;

            // 1) 仅读取图片头获取宽高与 EXIF 方向，不解码像素
            using (var metaStream = new MemoryStream(bytes, writable: false))
            {
                var decoder = BitmapDecoder.Create(
                    metaStream,
                    BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.None);
                var frame = decoder.Frames[0];
                rawWidth = frame.PixelWidth;
                rawHeight = frame.PixelHeight;
                orientation = ReadOrientation(frame);
            }

            // 2) 使用 BitmapImage 的 DecodePixelWidth/Height 触发 WIC 硬件/DCT 快速降采样解码
            BitmapSource source;
            using (var decodeStream = new MemoryStream(bytes, writable: false))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                if (rawWidth > ThumbSize || rawHeight > ThumbSize)
                {
                    if (rawWidth >= rawHeight)
                    {
                        bi.DecodePixelWidth = ThumbSize;
                    }
                    else
                    {
                        bi.DecodePixelHeight = ThumbSize;
                    }
                }
                bi.StreamSource = decodeStream;
                bi.EndInit();
                if (bi.CanFreeze) bi.Freeze();
                source = bi;
            }

            // 3) 仅在 EXIF 方向非 1 时做旋转/翻转
            BitmapSource finalBmp = source;
            Transform? orientationTransform = BuildOrientationTransform(orientation);
            if (orientationTransform != null)
            {
                var oriented = new TransformedBitmap(source, orientationTransform);
                if (oriented.CanFreeze) oriented.Freeze();
                finalBmp = oriented;
            }

            var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
            encoder.Frames.Add(BitmapFrame.Create(finalBmp));

            using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 32768))
            {
                encoder.Save(fs);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ReadOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata meta && meta.ContainsQuery("/app1/ifd/{ushort=274}"))
            {
                object? value = meta.GetQuery("/app1/ifd/{ushort=274}");
                if (value is ushort us)
                {
                    return us;
                }
                if (value != null && int.TryParse(value.ToString(), out int parsed))
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // 读不到方向就用默认方向
        }

        return 1;
    }

    private static Transform? BuildOrientationTransform(int orientation)
    {
        switch (orientation)
        {
            case 2: return new ScaleTransform(-1, 1);
            case 3: return new RotateTransform(180);
            case 4: return new ScaleTransform(1, -1);
            case 5:
            {
                var group = new TransformGroup();
                group.Children.Add(new RotateTransform(90));
                group.Children.Add(new ScaleTransform(-1, 1));
                return group;
            }
            case 6: return new RotateTransform(90);
            case 7:
            {
                var group = new TransformGroup();
                group.Children.Add(new RotateTransform(270));
                group.Children.Add(new ScaleTransform(-1, 1));
                return group;
            }
            case 8: return new RotateTransform(270);
            default: return null;
        }
    }

    // 多核常驻 STA 工作线程池（4~8 个线程并行解码缩放），彻底消除单线程瓶颈并跑满本机 CPU
    private static readonly BlockingCollection<Action> StaQueue = new();
    private static readonly Lazy<Thread[]> StaWorkers = new(() =>
    {
        int workerCount = Math.Clamp(Environment.ProcessorCount, 4, 8);
        var threads = new Thread[workerCount];
        for (int i = 0; i < workerCount; i++)
        {
            var t = new Thread(() =>
            {
                foreach (Action work in StaQueue.GetConsumingEnumerable())
                {
                    try { work(); } catch { }
                }
            })
            {
                IsBackground = true,
                Name = $"AeroVerse-Thumb-STA-{i}",
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            threads[i] = t;
        }
        return threads;
    });

    private static Task<T> RunSta<T>(Func<T> action)
    {
        _ = StaWorkers.Value;
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        StaQueue.Add(() =>
        {
            try
            {
                tcs.SetResult(action());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    private static string NormalizeExtension(string fileName)
    {
        string ext = string.IsNullOrEmpty(fileName) ? ".jpg" : Path.GetExtension(fileName);
        ext = string.IsNullOrEmpty(ext) ? ".jpg" : ext.ToLowerInvariant();

        switch (ext)
        {
            case ".jpg":
            case ".jpeg":
                return ".jpg";
            case ".png":
                return ".png";
            case ".webp":
                return ".webp";
            default:
                return ".jpg";
        }
    }
}

/// <summary>
/// 注入到前端（JavaScript）的宿主对象。WebView2 会把它以 "CSharpBridge" 的名字暴露给页面。
/// 前端调用：
///     await window.chrome.webview.hostObjects.CSharpBridge.ResetImportAsync();
///     const rel = await window.chrome.webview.hostObjects.CSharpBridge.ImportDroppedPhotoAsync(fileName, base64);
/// </summary>
[ComVisible(true)]
public sealed class CSharpBridge
{
    private MainWindow? _window;

    internal void AttachWindow(MainWindow window)
    {
        _window = window;
    }

    /// <summary>清空缓存并复位原图索引（每次新一批导入前调用）。</summary>
    public Task ResetImportAsync()
    {
        MtpHelper.ClearCache();
        return Task.CompletedTask;
    }

    /// <summary>接收单张本地照片（base64 字节），保存原图并生成缩略图，返回缩略图相对路径。</summary>
    public async Task<string?> ImportDroppedPhotoAsync(string fileName, string base64)
    {
        try
        {
            byte[] bytes = Convert.FromBase64String(base64);
            return await MtpHelper.ImportDroppedPhotoAsync(fileName, bytes);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按缩略图索引返回已缓存的本地原图相对路径，供前端高清预览。</summary>
    public Task<string?> FetchOriginalAsync(int index)
    {
        return Task.FromResult(MtpHelper.GetOriginal(index));
    }

    /// <summary>返回「手机传图」局域网服务的最新完整地址（实时检测当前物理网卡 IP，切换 Wi-Fi 自动生效）。</summary>
    public Task<string> GetServerUrlAsync()
    {
        return Task.FromResult(WebServerHelper.GetFreshBaseUrl());
    }

    /// <summary>返回本地回环直连地址（http://127.0.0.1:端口），供桌面端本地批量导入走零拷贝高速二进制通道。</summary>
    public Task<string> GetLoopbackUrlAsync()
    {
        return Task.FromResult(WebServerHelper.IsRunning ? $"http://127.0.0.1:{WebServerHelper.Port}" : "");
    }

    /// <summary>返回是否因 8080 被占用而自动切换到了别的端口。</summary>
    public Task<bool> GetServerFellBackAsync()
    {
        return Task.FromResult(WebServerHelper.FellBack);
    }

    /// <summary>返回本机所有可用局域网网卡候选 JSON 数组，供二维码弹窗下拉切换（按需启动局域网监听，不弹 UAC）。</summary>
    public Task<string> GetLanCandidatesJsonAsync()
    {
        WebServerHelper.EnsureLanListenerStarted();
        return Task.FromResult(WebServerHelper.GetLanCandidatesJson());
    }

    /// <summary>启动或复用跨网 HTTPS 穿透隧道，返回 JSON（含带一次性会话令牌的公网扫码 URL）。</summary>
    public async Task<string> StartTunnelAsync(bool forceRestart = false)
    {
        var result = await TunnelHelper.StartAsync(WebServerHelper.Port, forceRestart).ConfigureAwait(false);
        string esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

        if (!result.Ok)
        {
            return $"{{\"ok\":false,\"url\":\"\",\"provider\":\"{esc(result.Provider)}\",\"error\":\"{esc(result.Error)}\"}}";
        }

        string urlWithToken = $"{result.Url}/?t={Uri.EscapeDataString(WebServerHelper.SessionToken)}";
        return $"{{\"ok\":true,\"url\":\"{esc(urlWithToken)}\",\"provider\":\"{esc(result.Provider)}\",\"error\":\"\"}}";
    }

    /// <summary>关闭跨网穿透隧道进程。</summary>
    public void StopTunnel()
    {
        TunnelHelper.Stop();
    }

    /// <summary>最小化窗口到任务栏。</summary>
    public void MinimizeWindow()
    {
        _window?.Dispatcher.BeginInvoke(() => _window?.MinimizeWindow());
    }

    /// <summary>在全屏最大化与普通窗口模式之间切换。</summary>
    public void ToggleWindowState()
    {
        _window?.Dispatcher.BeginInvoke(() => _window?.ToggleWindowState());
    }

    /// <summary>隐藏窗口到系统托盘。</summary>
    public void CloseToTray()
    {
        _window?.Dispatcher.BeginInvoke(() => _window?.MinimizeToTrayFromUi());
    }
}