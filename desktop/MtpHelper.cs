using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AeroVerseDesktop;

/// <summary>
/// 本地照片导入的缓存工具：把前端选中的本地图片字节保存到 D:\AeroVerse_Cache，
/// 并生成 300x300 缩略图。全程只做本地文件 + WPF 图像处理，绝不涉及 MTP / Shell32 / COM 枚举。
/// </summary>
public static class MtpHelper
{
    public const string CacheRoot = @"D:\AeroVerse_Cache";

    private const int ThumbSize = 300;
    private const int JpegQuality = 85;

    private static readonly object Sync = new();

    /// <summary>按选择顺序记录“原图相对路径”，供前端按索引按需拉取原图。</summary>
    private static List<string> _originals = new();

    public static string OriginalsDir => Path.Combine(CacheRoot, "originals");
    public static string ThumbsDir => Path.Combine(CacheRoot, "thumbs");

    /// <summary>确保缩略图、原图子目录存在。</summary>
    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(OriginalsDir);
        Directory.CreateDirectory(ThumbsDir);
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

    /// <summary>保存原图并加入索引，再生成缩略图；返回缩略图相对路径（失败返回 null）。</summary>
    public static async Task<string?> ImportDroppedPhotoAsync(string fileName, byte[] bytes)
    {
        EnsureDirectories();

        string originalRelative = SaveOriginal(bytes, fileName);
        RegisterOriginal(originalRelative);

        return await MakeThumbnailAsync(bytes);
    }

    /// <summary>把图片字节存为原图文件，返回相对路径（originals/xxx.ext）。</summary>
    private static string SaveOriginal(byte[] bytes, string fileName)
    {
        string ext = NormalizeExtension(fileName);
        string name = Guid.NewGuid().ToString("N") + ext;
        string relative = Path.Combine("originals", name);
        string full = Path.Combine(CacheRoot, relative);

        File.WriteAllBytes(full, bytes);
        return relative.Replace('\\', '/');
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

    /// <summary>返回最近一次导入的原图相对路径；没有则返回 null（供局域网上传服务端使用）。</summary>
    public static string? GetLastOriginal()
    {
        lock (Sync)
        {
            return _originals.Count > 0 ? _originals[^1] : null;
        }
    }

    /// <summary>生成缩略图（WPF 图像处理需要 STA 线程），返回相对路径（thumbs/xxx.jpg）。</summary>
    private static Task<string?> MakeThumbnailAsync(byte[] bytes)
    {
        return RunSta(() => MakeThumbnail(bytes));
    }

    private static string? MakeThumbnail(byte[] bytes)
    {
        try
        {
            string name = Guid.NewGuid().ToString("N") + ".jpg";
            string relative = Path.Combine("thumbs", name);
            string full = Path.Combine(CacheRoot, relative);

            return SaveThumbnail(bytes, full) ? relative.Replace('\\', '/') : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>用 WPF 图像库把图片字节转成 300x300 以内的小 JPG（自动纠正 EXIF 方向）。</summary>
    private static bool SaveThumbnail(byte[] bytes, string destPath)
    {
        try
        {
            BitmapSource source;
            int orientation;

            using (var stream = new MemoryStream(bytes))
            {
                var decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.OnLoad);
                var frame = decoder.Frames[0];
                orientation = ReadOrientation(frame);
                source = frame;
                if (source.CanFreeze)
                {
                    source.Freeze();
                }
            }

            BitmapSource oriented = source;
            Transform? orientationTransform = BuildOrientationTransform(orientation);
            if (orientationTransform != null)
            {
                oriented = new TransformedBitmap(source, orientationTransform);
                if (oriented.CanFreeze)
                {
                    oriented.Freeze();
                }
            }

            double scale = Math.Min(ThumbSize / (double)oriented.PixelWidth, ThumbSize / (double)oriented.PixelHeight);
            BitmapSource thumb = oriented;
            if (scale < 1.0)
            {
                thumb = new TransformedBitmap(oriented, new ScaleTransform(scale, scale));
                if (thumb.CanFreeze)
                {
                    thumb.Freeze();
                }
            }

            var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
            encoder.Frames.Add(BitmapFrame.Create(thumb));

            using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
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

    private static Task<T> RunSta<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>();
        var thread = new Thread(() =>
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
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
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

    /// <summary>返回「手机传图」局域网服务的完整地址（例如 http://192.168.1.5:8080）。未启动时返回空串。</summary>
    public Task<string> GetServerUrlAsync()
    {
        return Task.FromResult(WebServerHelper.BaseUrl);
    }

    /// <summary>返回是否因 8080 被占用而自动切换到了别的端口。</summary>
    public Task<bool> GetServerFellBackAsync()
    {
        return Task.FromResult(WebServerHelper.FellBack);
    }
}