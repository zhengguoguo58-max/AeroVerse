using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace AeroVerseDesktop;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    // 前端 npm run build 之后的本地构建产物目录（软件自己所在目录下的 dist 文件夹）
    private static readonly string DistFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dist");

    // 映射到 dist 目录的虚拟主机名（用于 SetVirtualHostNameToFolderMapping）
    private const string VirtualHostName = "app.local";

    // 应用的入口地址：通过虚拟主机加载本地静态网页
    private const string AppUrl = "https://app.local/index.html";

    // 错误提示覆盖层是否已经显示，避免重复叠加
    private bool _loadErrorShown;

    // 注入到前端的宿主对象（保持引用，防止被垃圾回收）
    private readonly CSharpBridge _bridge = new();

    // 注入到前端的照片缓存管理宿主对象（手动清空缓存用）
    private readonly PhotoManagerBridge _photoManager = new();

    // 系统托盘图标（点右上角 X 最小化到托盘用；保持引用防止被 GC 回收）
    private System.Windows.Forms.NotifyIcon? _notifyIcon;

    // 是否真的要退出：只有托盘菜单点「退出」才置 true，用于区分「最小化到托盘」和「真正退出」
    private bool _isReallyExiting;

    // 第一次最小化到托盘时是否已经提示过（避免反复弹气泡）
    private bool _trayHintShown;

    public MainWindow()
    {
        InitializeComponent();

        // 手机上传完成时，把新照片路径推给前端（PostWebMessageAsJson）
        WebServerHelper.PhotoReceived += WebServerHelper_PhotoReceived;

        Loaded += MainWindow_Loaded;
        MouseLeftButtonDown += MainWindow_MouseLeftButtonDown;
        Closed += MainWindow_Closed;
        Closing += MainWindow_Closing;

        // 系统注销/关机时，按「真正退出」处理，避免被 Closing 拦截导致无法关机
        Application.Current.SessionEnding += (_, _) => _isReallyExiting = true;

        // 初始化系统托盘图标（沿用 Assets/app.ico）
        InitTrayIcon();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // 1) 立即启动局域网 TcpListener（纯监听，毫秒级完成，无需 UAC），保证前端启动时 /list 立即可用
        try
        {
            WebServerHelper.StartListenerOnly();
            // 后台预热跨网 HTTPS 隧道，让用户打开「手机传图」时 0 延迟秒出码（穿透走本机回环，无需防火墙提权）
            TunnelHelper.PrewarmInBackground(WebServerHelper.Port);
        }
        catch
        {
        }

        // 2) 直接初始化并显示 WebView2（零弹窗、零 UAC 干扰）
        await InitializeAsync();
    }

    /// <summary>
    /// 初始化 WebView2 环境，然后加载本地 dist 里的静态网页。
    /// </summary>
    private async Task InitializeAsync()
    {
        try
        {
            // 1) 加载前先校验本地构建产物：dist 目录与 index.html 必须存在，否则在窗口上提示，绝不白屏
            var indexHtmlPath = Path.Combine(DistFolder, "index.html");
            if (!Directory.Exists(DistFolder) || !File.Exists(indexHtmlPath))
            {
                ShowLoadError(
                    "未找到前端构建产物。\n\n" +
                    "请先在前端项目目录执行 npm run build，\n" +
                    $"并把生成的 dist 文件夹放到：\n{DistFolder}\n\n" +
                    $"（缺少文件：{indexHtmlPath}）");
                return;
            }

            // 2) 初始化 WebView2 的 CoreWebView2Environment
            // 显式指定可写的 userDataFolder（%LocalAppData%\AeroVerse\WebView2），
            // 避免程序装在 Program Files 或只读目录时 WebView2 默认往 exe 同级目录写缓存而报错。
            var webViewUserDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AeroVerse",
                "WebView2");
            Directory.CreateDirectory(webViewUserDataDir);

            // 桌面页面通过 https://app.local 加载，但局域网传图服务是纯 http://IP:8080。
            // 默认浏览器会把这种「https 页面请求 http 资源」判为混合内容并拦截，
            // 导致前端 /list 接口被拦、照片宇宙显示不出照片。这里显式允许混合内容。
            var environmentOptions = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = "--allow-running-insecure-content",
            };
            var environment = await CoreWebView2Environment.CreateAsync(null, webViewUserDataDir, environmentOptions);
            await webView.EnsureCoreWebView2Async(environment);

            // 深色默认背景，避免 WebView2 渲染首帧前出现白屏闪烁
            webView.DefaultBackgroundColor = System.Drawing.Color.Black;

            // 2.45) 前端若调用 window.close()（自绘关闭按钮等），同样走「最小化到托盘」而非退出
            webView.CoreWebView2.WindowCloseRequested += (_, _) => HideToTray();

            // 2.5) 注入宿主对象，供前端 JS 调用（CSharpBridge）
            _bridge.AttachWindow(this);
            webView.CoreWebView2.AddHostObjectToScript("CSharpBridge", _bridge);

            // 2.55) 注入照片缓存管理宿主对象，供前端手动清空照片（PhotoManager.ClearAllPhotosAsync）
            webView.CoreWebView2.AddHostObjectToScript("PhotoManager", _photoManager);

            // 2.6) 把 D:\AeroVerse_Cache 映射成虚拟主机 aeroverse-cache，
            // 前端才能用 http://aeroverse-cache/... 直接加载缩略图/原图预览（跨域 CORS：Allow）
            Directory.CreateDirectory(MtpHelper.CacheRoot);
            webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "aeroverse-cache",
                MtpHelper.CacheRoot,
                CoreWebView2HostResourceAccessKind.Allow);

            // 2.7) 把本地 dist 目录映射成虚拟主机 app.local，
            // 前端页面与静态资源都通过 https://app.local/... 加载（跨域 CORS：Allow）
            webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                VirtualHostName,
                DistFolder,
                CoreWebView2HostResourceAccessKind.Allow);

            // 3) 加载本地静态网页入口
            webView.Source = new Uri(AppUrl);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowLoadError(
                "当前系统未安装 Microsoft Edge WebView2 运行时。\n\n" +
                "AeroVerse 桌面端需要 WebView2 才能渲染 3D 照片宇宙。\n" +
                "请点击下方按钮前往微软官网下载并安装（约 2 MB 引导程序），安装完成后重新打开 AeroVerse。",
                downloadUrl: "https://go.microsoft.com/fwlink/p/?LinkId=2124703",
                actionLabel: "下载 Microsoft Edge WebView2 运行时");
        }
        catch (Exception ex)
        {
            App.LogCrash("webview2-init", ex);
            ShowLoadError($"页面加载失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 在窗口上显示友好错误提示（覆盖在 WebView 上方），避免白屏。
    /// </summary>
    private void ShowLoadError(string message, string? downloadUrl = null, string? actionLabel = null)
    {
        // 只显示一次，防止重复叠加覆盖层
        if (_loadErrorShown)
        {
            return;
        }

        _loadErrorShown = true;

        try
        {
            // 隐藏 WebView，露出下方的错误提示
            webView.Visibility = Visibility.Collapsed;

            // 根布局是一个 Grid（见 MainWindow.xaml），往上面叠加一层错误提示
            if (Content is Grid root)
            {
                var overlay = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(14, 17, 26)),
                    Padding = new Thickness(32),
                };

                var stack = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    MaxWidth = 600,
                };

                var text = new TextBlock
                {
                    Text = message,
                    FontSize = 15,
                    Foreground = new SolidColorBrush(Color.FromRgb(236, 240, 248)),
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                };
                stack.Children.Add(text);

                if (!string.IsNullOrWhiteSpace(downloadUrl))
                {
                    var btn = new Button
                    {
                        Content = actionLabel ?? "打开下载页面",
                        Margin = new Thickness(0, 20, 0, 0),
                        Padding = new Thickness(20, 10, 20, 10),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Cursor = Cursors.Hand,
                    };
                    btn.Click += (_, _) =>
                    {
                        try
                        {
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(downloadUrl)
                            {
                                UseShellExecute = true
                            });
                        }
                        catch { }
                    };
                    stack.Children.Add(btn);
                }

                overlay.Child = stack;
                root.Children.Add(overlay);
            }
            else
            {
                MessageBox.Show(message, "AeroVerse 启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch
        {
            // 如果连覆盖层都加不上，退化为弹窗提示
            MessageBox.Show(message, "AeroVerse 启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 无边框窗口没有标题栏，按住窗口空白处拖动即可移动窗口。
    /// </summary>
    private void MainWindow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    /// <summary>
    /// 窗口关闭时只停掉局域网服务；缓存保留在磁盘上，供下次启动自动加载。
    /// </summary>
    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        WebServerHelper.PhotoReceived -= WebServerHelper_PhotoReceived;
        // 停掉局域网服务与跨网穿透进程；【绝不】清空缓存——缓存要跨启动保留，供下次启动自动加载。
        TunnelHelper.Stop();
        WebServerHelper.Stop();
    }

    /// <summary>供前端顶部自绘窗口栏调用：最小化到任务栏。</summary>
    internal void MinimizeWindow()
    {
        WindowState = WindowState.Minimized;
    }

    /// <summary>供前端顶部自绘窗口栏调用：在全屏最大化与普通窗口之间切换。</summary>
    internal void ToggleWindowState()
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            Width = Math.Min(1280, SystemParameters.WorkArea.Width * 0.85);
            Height = Math.Min(800, SystemParameters.WorkArea.Height * 0.85);
            Left = (SystemParameters.WorkArea.Width - Width) / 2 + SystemParameters.WorkArea.Left;
            Top = (SystemParameters.WorkArea.Height - Height) / 2 + SystemParameters.WorkArea.Top;
        }
        else
        {
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>供前端顶部自绘窗口栏调用：最小化到系统托盘。</summary>
    internal void MinimizeToTrayFromUi()
    {
        HideToTray();
    }

    /// <summary>
    /// 初始化系统托盘图标：菜单提供「显示主界面」和「退出」，双击图标恢复窗口。
    /// 托盘图标沿用 Assets/app.ico（与窗口、任务栏共用同一个图标文件）。
    /// </summary>
    private void InitTrayIcon()
    {
        try
        {
            _notifyIcon = new System.Windows.Forms.NotifyIcon
            {
                Text = "AeroVerse",
                Icon = LoadTrayIcon(),
                Visible = true,
            };

            var menu = new System.Windows.Forms.ContextMenuStrip();

            var showItem = new System.Windows.Forms.ToolStripMenuItem("显示主界面");
            showItem.Click += (_, _) => RestoreFromTray();

            var exitItem = new System.Windows.Forms.ToolStripMenuItem("退出");
            exitItem.Click += (_, _) => ExitApplication();

            menu.Items.Add(showItem);
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(exitItem);

            _notifyIcon.ContextMenuStrip = menu;
            _notifyIcon.DoubleClick += (_, _) => RestoreFromTray();
        }
        catch
        {
            // 托盘初始化失败绝不影响主程序启动
            _notifyIcon?.Dispose();
            _notifyIcon = null;
        }
    }

    /// <summary>
    /// 从嵌入资源 Assets/app.ico 加载托盘图标。
    /// </summary>
    private System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var info = Application.GetResourceStream(
                new Uri("pack://application:,,,/assets/app.ico"));

            if (info == null)
            {
                return System.Drawing.SystemIcons.Application;
            }

            using (var stream = info.Stream)
            using (var icon = new System.Drawing.Icon(stream))
            {
                // 克隆一份独立副本，避免原 Icon/Stream 被 Dispose 后失效
                return (System.Drawing.Icon)icon.Clone();
            }
        }
        catch
        {
            // 加载失败退回系统默认图标，绝不影响启动
            return System.Drawing.SystemIcons.Application;
        }
    }

    /// <summary>
    /// 拦截窗口关闭：只有真正退出（托盘菜单点「退出」）才放行，否则一律改为最小化到托盘。
    /// </summary>
    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isReallyExiting)
        {
            return;
        }

        // 取消关闭，隐藏到托盘；局域网传图服务继续在后台运行
        e.Cancel = true;
        HideToTray();
    }

    /// <summary>
    /// 隐藏主窗口到托盘，并在第一次隐藏时用气泡提示用户。
    /// </summary>
    private void HideToTray()
    {
        Hide();

        if (!_trayHintShown && _notifyIcon != null)
        {
            _trayHintShown = true;
            try
            {
                _notifyIcon.ShowBalloonTip(
                    2000,
                    "AeroVerse 还在运行",
                    "程序已最小化到右下角托盘，双击图标可重新打开。",
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            catch
            {
                // 气泡提示失败不影响主流程
            }
        }
    }

    /// <summary>
    /// 从托盘恢复主窗口并置前。
    /// </summary>
    internal void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    /// <summary>
    /// 真正退出程序：置退出标志、释放托盘图标、关闭窗口（进而触发主窗口关闭流程停掉局域网服务）。
    /// </summary>
    private void ExitApplication()
    {
        _isReallyExiting = true;

        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        Close();
    }

    /// <summary>
    /// WebServerHelper 在后台线程上触发的新照片事件。
    /// 必须先切回 UI 线程再访问 webView / CoreWebView2，否则会因跨线程访问抛异常被吞掉，导致前端收不到通知。
    /// </summary>
    private void WebServerHelper_PhotoReceived(string json)
    {
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (webView.CoreWebView2 == null)
                {
                    return;
                }

                webView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch
            {
                // 前端页面可能还没加载好，或窗口正在关闭，忽略本次推送
            }
        });
    }
}

/// <summary>
/// 注入到前端的照片缓存管理宿主对象（WebView2 暴露为 "PhotoManager"）。
/// 用于手动清空所有已缓存照片。
/// </summary>
[ComVisible(true)]
public sealed class PhotoManagerBridge
{
    /// <summary>
    /// 彻底清空本地磁盘缓存（D:\AeroVerse_Cache 的原图与缩略图），
    /// 并重建空目录，保证后续继续导入不报错。返回 true 表示清空成功。
    /// 前端收到 true 后，会清空 3D 场景并恢复初始假卡片。
    /// </summary>
    public Task<bool> ClearAllPhotosAsync()
    {
        try
        {
            MtpHelper.DeleteEntireCache();
            MtpHelper.EnsureDirectories();
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }
}