# AeroVerse

基于 **Three.js + WPF + WebView2** 打造的 3D 沉浸式空间照片宇宙桌面应用。

## 核心特性

- **10 种深空 3D 空间形态**：散落、球体、圆环、DNA 双螺旋、星系旋臂、莫比乌斯带、星云漩涡、网格、流动波浪、时空隧道；支持波浪错峰 3D 弧线切换与全形态实时宇宙微动态。
- **零弹窗极速导入**：本地批量导入走 `127.0.0.1` 多并发原始二进制通道 + 多核 WIC DCT 快速降采样；启动零 UAC / 零防火墙弹窗。
- **全环境手机扫码传图**：支持「跨网 HTTPS 穿透」与「局域网直连」双模式，覆盖家用 Wi-Fi、校园网、公共 Wi-Fi、VPN 与手机 5G；手机端内置 2048px 极速高清压缩与并发防卡死队列。
- **iOS / visionOS 深空玻璃 UI**：纯黑白灰单色体系 + 3D 机械键帽按压质感，支持 3D 聚焦放大、滚轮缩放、拖拽平移与高清原图预览。

## 目录结构

```text
AeroVerse_OpenSource/
├── frontend/   # Vite + TypeScript + Three.js 前端工程
└── desktop/    # .NET 8 WPF + WebView2 桌面端宿主与传图服务
```

## 构建与运行

```powershell
# 1. 构建前端产物（自动输出到 frontend/dist）
cd frontend
npm install
npm run build

# 2. 编译并启动桌面端（会自动拷贝 ../frontend/dist）
cd ../desktop
dotnet run
```
