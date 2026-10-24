# AeroVerse

基于 Three.js 的 3D 沉浸式照片展示软件。

> 当前阶段：**P0 —— 项目初始化**。此阶段只完成了项目脚手架和一个最基础的 Three.js 示例（深色背景 + 屏幕中央缓慢旋转的立方体），尚未包含任何 3D 展示业务逻辑。

## 技术栈

- [Vite](https://vitejs.dev/) —— 前端构建工具
- [TypeScript](https://www.typescriptlang.org/) —— 类型安全的 JavaScript
- [Three.js](https://threejs.org/) —— 3D 渲染库

## 环境要求

- Node.js（建议 18 及以上版本）

## 如何运行

在项目根目录（`d:\AeroVerse`）打开终端，依次执行：

```bash
# 1. 安装依赖
npm install

# 2. 启动开发服务器
npm run dev
```

启动后，Vite 会默认在浏览器自动打开 http://localhost:5173 。如果没自动打开，请手动在浏览器访问该地址。

> 说明：`npm run dev` 是一个会持续运行的命令，会一直占用当前终端；停止时在终端按 `Ctrl + C` 即可。

## 其它脚本

```bash
# 生产构建
npm run build

# 本地预览构建产物
npm run preview
```

## 目录结构

```
AeroVerse/
├── index.html           # 入口 HTML
├── package.json         # 依赖与脚本
├── tsconfig.json        # TypeScript 配置
├── vite.config.ts       # Vite 配置
├── .gitignore           # Git 忽略规则
└── src/
    └── main.ts          # 入口脚本（当前为最简 Three.js 示例）
```