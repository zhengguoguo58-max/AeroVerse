import * as THREE from 'three';
import { OrbitControls } from 'three/examples/jsm/controls/OrbitControls.js';

// —— WebView2 宿主对象类型声明（仅桌面端存在，浏览器开发环境为 undefined） ——
declare global {
  interface Window {
    // 二维码生成器（qrcodejs，通过 CDN 脚本加载后挂在 window 上）
    QRCode?: {
      new (
        el: HTMLElement | string,
        opts: {
          text: string;
          width?: number;
          height?: number;
          colorDark?: string;
          colorLight?: string;
        }
      ): void;
    };
    chrome?: {
      webview?: {
        hostObjects: {
          CSharpBridge: {
            ResetImportAsync(): Promise<void>;
            ImportDroppedPhotoAsync(fileName: string, base64: string): Promise<string | null>;
            FetchOriginalAsync(index: number): Promise<string | null>;
            GetServerUrlAsync(): Promise<string>;
            GetServerFellBackAsync(): Promise<boolean>;
          };
          PhotoManager: {
            ClearAllPhotosAsync(): Promise<boolean>;
          };
        };
        addEventListener(type: 'message', listener: (event: MessageEvent) => void): void;
      };
    };
  }
}

// —— 本地导入相关常量 ——
const CACHE_HOST = 'http://aeroverse-cache/';
// 缩略图会全量生成到磁盘；3D 场景只渲染前 RENDER_MAX 张，防止显存/内存爆炸
const RENDER_MAX = 500;

function getBridge() {
  return window.chrome?.webview?.hostObjects?.CSharpBridge;
}

function getPhotoManager() {
  return window.chrome?.webview?.hostObjects?.PhotoManager;
}

// 挂载容器
const container = document.getElementById('app')!;

// 1. 场景（背景设为透明，真正的深空渐变光晕由 index.html 的 CSS 径向渐变负责）
const scene = new THREE.Scene();
scene.background = null;

// 2. 透视相机（60° 视角，范围足够容纳整个照片宇宙）
const camera = new THREE.PerspectiveCamera(
  60,
  window.innerWidth / window.innerHeight,
  0.1,
  1000
);
camera.position.set(0, 0, 18);

// 3. 渲染器（alpha: true 让 canvas 透明，露出 index.html 里的深空渐变背景）
const renderer = new THREE.WebGLRenderer({ antialias: true, alpha: true });
renderer.setSize(window.innerWidth, window.innerHeight);
renderer.setPixelRatio(window.devicePixelRatio);
container.appendChild(renderer.domElement);

// 4. 轨道控制器：鼠标左键拖拽旋转、滚轮缩放、缓慢自动旋转
const controls = new OrbitControls(camera, renderer.domElement);
controls.target.set(0, 0, 0); // 围绕宇宙中心旋转
controls.enableDamping = true; // 开启阻尼，手感和惯性更自然
controls.dampingFactor = 0.05;
controls.autoRotate = true; // 相机自动缓慢旋转
controls.autoRotateSpeed = 0.6; // 数值越小转得越慢
controls.minDistance = 5;
controls.maxDistance = 60;

// 5. 灯光：环境光打底 + 点光源制造明暗立体感
scene.add(new THREE.AmbientLight(0xffffff, 0.55));
const pointLight = new THREE.PointLight(0xffffff, 50, 0, 2);
pointLight.position.set(0, 0, 0); // 放在宇宙中心，照片离中心越近越亮
scene.add(pointLight);

// ============================================================
// 6. 深空背景：黑体辐射恒星光谱 + 三层纵深星空 + 极暗深空光晕 Sprite
//    全部 Three.js 原生实现，无任何外部库 / 图片 / CORS。
//    星空粒子总计 15000 + 5000 + 500 = 20500。
//    —— 说明：旧的 FBM 星云 ShaderMaterial 已彻底移除；改为 CSS 渐变 + Canvas Sprite ——
// ============================================================

// —— 共享时钟：星星闪烁共用一个时间值 ——
let bgTime = 0;

// —— 模块级引用，供渲染循环（animate）缓慢旋转与更新 ——
const starGroup = new THREE.Group();
// 让「银河盘」轻微倾斜：随后绕世界 Y 轴慢慢旋转时，才有肉眼可见的漂移层次
starGroup.rotation.set(0.55, 0, 0.35);
scene.add(starGroup);

// ------------------------------------------------------------------
// A. 科学恒星光谱：黑体辐射近似（Tanner Helland 算法）
//    把恒星表面温度(K)映射到近似可见光 RGB，让星星拥有真实色调。
// ------------------------------------------------------------------
function blackbodyColor(kelvin: number, target: THREE.Color): THREE.Color {
  // Tanner Helland 近似公式：输入开尔文温度，输出 sRGB（0~1）
  const t = kelvin / 100;
  let r: number;
  let g: number;
  let b: number;

  if (t <= 66) r = 255;
  else r = 329.698727446 * Math.pow(t - 60, -0.1332047592);

  if (t <= 66) g = 99.4708025861 * Math.log(t) - 161.1195681661;
  else g = 288.1221695283 * Math.pow(t - 60, -0.0755148492);

  if (t >= 66) b = 255;
  else if (t <= 19) b = 0;
  else b = 138.5177312231 * Math.log(t - 10) - 305.0447927307;

  const clamp01 = (v: number) => Math.min(1, Math.max(0, v / 255));
  return target.setRGB(clamp01(r), clamp01(g), clamp01(b));
}

// 光谱类型权重：M(暗红) 76% / K(橙) 12% / G(淡黄) 8% / O·B(淡蓝) 极少
interface SpectralType {
  name: string;
  minKelvin: number;
  maxKelvin: number;
  weight: number;
}

const SPECTRAL_TYPES: SpectralType[] = [
  { name: 'O/B', minKelvin: 10000, maxKelvin: 30000, weight: 0.04 }, // 淡蓝，极少
  { name: 'G',   minKelvin: 5200,  maxKelvin: 6000,  weight: 0.08 }, // 淡黄
  { name: 'K',   minKelvin: 3700,  maxKelvin: 5200,  weight: 0.12 }, // 橙
  { name: 'M',   minKelvin: 2400,  maxKelvin: 3700,  weight: 0.76 }, // 暗红，主流
];
const SPECTRAL_TOTAL_WEIGHT = SPECTRAL_TYPES.reduce((sum, t) => sum + t.weight, 0);

// ------------------------------------------------------------------
// B. 星星贴图（Canvas 生成）：锐利光点 + 近景十字光芒
// ------------------------------------------------------------------
function createStarGlowTexture(): THREE.CanvasTexture {
  const size = 64;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const half = size / 2;

  // 中心纯白、外围一圈极窄的透明渐变：亮核小、衰减快，告别大块白斑
  const gradient = ctx.createRadialGradient(half, half, 0, half, half, half);
  gradient.addColorStop(0.0, 'rgba(255,255,255,1)');
  gradient.addColorStop(0.16, 'rgba(255,255,255,0.9)');
  gradient.addColorStop(0.40, 'rgba(255,255,255,0.22)');
  gradient.addColorStop(0.64, 'rgba(255,255,255,0.05)');
  gradient.addColorStop(1.0, 'rgba(255,255,255,0)');

  ctx.fillStyle = gradient;
  ctx.fillRect(0, 0, size, size);

  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace;
  texture.minFilter = THREE.LinearFilter;
  texture.magFilter = THREE.LinearFilter;
  return texture;
}

// 近景星星专用：中心锐利光点 + 纤细的十字衍射星芒
function createStarCrossTexture(): THREE.CanvasTexture {
  const size = 128;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const c = size / 2;

  // 1) 中心锐利亮核
  const core = ctx.createRadialGradient(c, c, 0, c, c, size * 0.16);
  core.addColorStop(0, 'rgba(255,255,255,1)');
  core.addColorStop(0.55, 'rgba(255,255,255,0.85)');
  core.addColorStop(1, 'rgba(255,255,255,0)');
  ctx.fillStyle = core;
  ctx.fillRect(0, 0, size, size);

  // 2) 十字星芒：水平 + 垂直两条极窄渐变，加色叠加，非常克制
  const prev = ctx.globalCompositeOperation;
  ctx.globalCompositeOperation = 'lighter';
  const thickness = size * 0.02;

  const h = ctx.createLinearGradient(0, c, size, c);
  h.addColorStop(0, 'rgba(255,255,255,0)');
  h.addColorStop(0.5, 'rgba(255,255,255,0.35)');
  h.addColorStop(1, 'rgba(255,255,255,0)');
  ctx.fillStyle = h;
  ctx.fillRect(0, c - thickness, size, thickness * 2);

  const v = ctx.createLinearGradient(c, 0, c, size);
  v.addColorStop(0, 'rgba(255,255,255,0)');
  v.addColorStop(0.5, 'rgba(255,255,255,0.35)');
  v.addColorStop(1, 'rgba(255,255,255,0)');
  ctx.fillStyle = v;
  ctx.fillRect(c - thickness, 0, thickness * 2, size);

  ctx.globalCompositeOperation = prev;

  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace;
  texture.minFilter = THREE.LinearFilter;
  texture.magFilter = THREE.LinearFilter;
  return texture;
}

// 远景/中景复用锐利光点，近景复用十字星芒，省显存
const starGlowTexture = createStarGlowTexture();
const starCrossTexture = createStarCrossTexture();

// ------------------------------------------------------------------
// C. 深空光晕：Canvas 极柔光纹理（中心极暗深紫 #08050c → 边缘透明）
//    用超大 Sprite 垫在场景极远处、加色混合，只带一丝深空色彩。
// ------------------------------------------------------------------
function createNebulaGlowTexture(): THREE.CanvasTexture {
  const size = 1024;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const half = size / 2;

  // 极克制：中心 alpha 压得非常低，向外断崖式衰减到 0，绝不影响前景卡片
  const gradient = ctx.createRadialGradient(half, half, 0, half, half, half);
  gradient.addColorStop(0.0, 'rgba(8, 5, 12, 0.30)');  // #08050c 中心，极暗深紫
  gradient.addColorStop(0.38, 'rgba(6, 4, 8, 0.12)');  // 中段过渡
  gradient.addColorStop(0.74, 'rgba(3, 2, 5, 0.05)');  // 快速衰减
  gradient.addColorStop(1.0, 'rgba(0, 0, 0, 0)');      // 边缘完全透明（叠加后呈现纯黑 #000000）

  ctx.fillStyle = gradient;
  ctx.fillRect(0, 0, size, size);

  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace;
  texture.minFilter = THREE.LinearFilter;
  texture.magFilter = THREE.LinearFilter;
  return texture;
}

// 单层星空粒子：返回带闪烁数据的层对象
interface StarLayer {
  points: THREE.Points;
  geometry: THREE.BufferGeometry;
  count: number;
  baseColors: Float32Array; // 原始颜色（亮度已 baked，闪烁时用它做基准）
  twinkle: Float32Array;    // 每颗星的闪烁幅度（0 = 不闪烁）
  phase: Float32Array;      // 每颗星的闪烁相位 0~1
}

const starLayers: StarLayer[] = [];

// —— 按光谱类型权重抽样：M 76% 暗红 / K 12% 橙 / G 8% 淡黄 / O·B 极少淡蓝 ——
const pickColor = new THREE.Color();
function pickStarColor(brightness: number): THREE.Color {
  let roll = Math.random() * SPECTRAL_TOTAL_WEIGHT;
  let type = SPECTRAL_TYPES[0];
  for (const t of SPECTRAL_TYPES) {
    roll -= t.weight;
    if (roll <= 0) {
      type = t;
      break;
    }
  }
  // 随机取该光谱类型温度范围内的一个开尔文值，做黑体辐射着色
  const kelvin = type.minKelvin + Math.random() * (type.maxKelvin - type.minKelvin);
  blackbodyColor(kelvin, pickColor);
  // 再叠加目标亮度与微小抖动，避免千篇一律
  return pickColor.multiplyScalar(brightness * (0.78 + Math.random() * 0.44));
}

// 单层粒子：flatten 控制「银河盘」扁平程度（0 = 均匀球壳，1 = 薄盘）
// texture 传入对应贴图：远景/中景用锐利光点，近景用十字光芒。
function createStarLayer(
  count: number,
  radiusMin: number,
  radiusMax: number,
  size: number,
  brightMin: number,
  brightMax: number,
  flatten: number,
  twinkleRatio: number,
  texture: THREE.Texture
): StarLayer {
  const positions = new Float32Array(count * 3);
  const colors = new Float32Array(count * 3);
  const baseColors = new Float32Array(count * 3);
  const twinkle = new Float32Array(count);
  const phase = new Float32Array(count);

  for (let i = 0; i < count; i++) {
    const r = radiusMin + Math.random() * (radiusMax - radiusMin);
    const theta = Math.random() * Math.PI * 2;
    // 压缩 Y 分量，使粒子集中在「银河盘」附近，旋转起来层次更明显
    const y = (Math.random() * 2 - 1) * (1 - flatten);
    const rDist = Math.sqrt(Math.max(0.0, 1 - y * y));

    positions[i * 3] = r * rDist * Math.cos(theta);
    positions[i * 3 + 1] = r * y;
    positions[i * 3 + 2] = r * rDist * Math.sin(theta);

    const c = pickStarColor(brightMin + Math.random() * (brightMax - brightMin));
    const o = i * 3;
    colors[o] = c.r;
    colors[o + 1] = c.g;
    colors[o + 2] = c.b;
    baseColors[o] = c.r;
    baseColors[o + 1] = c.g;
    baseColors[o + 2] = c.b;

    phase[i] = Math.random();
    // 仅部分星星参与呼吸闪烁，幅度极微弱（约 ±4%~10%）
    twinkle[i] = Math.random() < twinkleRatio ? 0.04 + Math.random() * 0.10 : 0;
  }

  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute('position', new THREE.BufferAttribute(positions, 3));
  geometry.setAttribute('color', new THREE.BufferAttribute(colors, 3));

  // 用 Canvas 光晕贴图作为 PointsMaterial.map，彻底告别方形像素点
  const material = new THREE.PointsMaterial({
    size,
    map: texture,
    vertexColors: true, // 使用 geometry 的 color 属性着色
    transparent: true,
    depthWrite: false,
    depthTest: false,
    blending: THREE.AdditiveBlending,
    sizeAttenuation: true,
  });

  const points = new THREE.Points(geometry, material);
  points.frustumCulled = false; // 整片粒子永远提交，不做视锥剔除
  points.renderOrder = -10;     // 画在星云之后、照片之前
  starGroup.add(points);

  return { points, geometry, count, baseColors, twinkle, phase };
}

// 渲染循环里用 sin(time) 配合顶点颜色，让部分星星做极其微弱的呼吸闪烁
function updateStarTwinkle(): void {
  for (const layer of starLayers) {
    const attr = layer.geometry.getAttribute('color') as THREE.BufferAttribute;
    const colors = attr.array as Float32Array;
    const base = layer.baseColors;
    const tw = layer.twinkle;
    const ph = layer.phase;

    for (let i = 0; i < layer.count; i++) {
      const amp = tw[i];
      if (amp === 0) continue; // 不闪烁的星星跳过，省 CPU

      const speed = 0.5 + ph[i] * 2.6;
      const s = Math.sin(bgTime * speed + ph[i] * Math.PI * 2);
      const k = 1 + amp * s;
      const o = i * 3;
      colors[o] = base[o] * k;
      colors[o + 1] = base[o + 1] * k;
      colors[o + 2] = base[o + 2] * k;
    }
    attr.needsUpdate = true;
  }
}

// —— 独立的背景初始化入口：在场景初始化时调用，与照片加载完全解耦 ——
function initBackground(): void {
  // 1) 背景设为透明：真正的深空渐变光晕交给 index.html 的 CSS 径向渐变负责
  scene.background = null;

  // 2) 极暗深空光晕 Sprite：1~2 张 Canvas 柔光图垫在最远背景，加色混合、极克制
  const nebulaGlowTexture = createNebulaGlowTexture();

  // 主光晕：正后方超大范围、极低亮度，营造一丝深紫的纵深
  const mainGlow = new THREE.Sprite(
    new THREE.SpriteMaterial({
      map: nebulaGlowTexture,
      transparent: true,
      depthWrite: false,
      depthTest: false,
      blending: THREE.AdditiveBlending,
      opacity: 0.5, // 星云光晕透明度再降一半，只在特定角度若隐若现
    })
  );
  mainGlow.position.set(0, 0, -120);  // 场景极远处
  mainGlow.scale.set(260, 260, 1);    // 覆盖整片视野
  mainGlow.renderOrder = -20;         // 画在星空之前、垫最底
  mainGlow.frustumCulled = false;
  scene.add(mainGlow);

  // 副光晕：偏右上方、更小更淡，略微错位以免呆板（复用同一张贴图）
  const sideGlow = new THREE.Sprite(
    new THREE.SpriteMaterial({
      map: nebulaGlowTexture,
      transparent: true,
      depthWrite: false,
      depthTest: false,
      blending: THREE.AdditiveBlending,
      opacity: 0.28, // 原 0.55 再降一半
    })
  );
  sideGlow.position.set(46, 22, -108);
  sideGlow.scale.set(150, 150, 1);
  sideGlow.renderOrder = -20;
  sideGlow.frustumCulled = false;
  scene.add(sideGlow);

  // 3) 三层独立 Points 星空，形成前—中—远的空间纵深：
  //    远景 15000（极小、极暗、密集成星尘）/ 中景 5000（稍亮）/ 近景 500（稍大 + 十字光芒）
  starLayers.push(
    createStarLayer(15000, 200, 360, 0.18, 0.05, 0.14, 0.85, 0.18, starGlowTexture), // 远景
    createStarLayer(5000, 110, 210, 0.5, 0.20, 0.45, 0.60, 0.35, starGlowTexture),   // 中景
    createStarLayer(500, 52, 110, 1.15, 0.50, 0.85, 0.35, 0.50, starCrossTexture)    // 近景
  );
}

initBackground();

// ============================================================
// 6.5 照片米白光晕：极柔和的径向渐变贴图，垫在每张照片下方营造高级感。
//     贴图只生成一次并全局复用；光晕作为照片子节点自动跟随位置/旋转/缩放。
// ============================================================
const PHOTO_GLOW_OPACITY = 0.4;        // 基础光晕透明度（0.3~0.5，隐约轮廓光）
const PHOTO_GLOW_OPACITY_FOCUS = 0.5;  // 预览（飞入镜头前）时略微增强
const PHOTO_GLOW_SCALE = 1.35;         // 光晕比照片大一圈的倍数

function createPhotoGlowTexture(): THREE.CanvasTexture {
  const size = 256;
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d')!;
  const half = size / 2;

  // 中心纯白/微米黄 #FDFBF7 → 向外渐趋透明（径向渐变）
  const gradient = ctx.createRadialGradient(half, half, 0, half, half, half);
  gradient.addColorStop(0.0, 'rgba(253, 251, 247, 1)');   // #FDFBF7 带点温度
  gradient.addColorStop(0.35, 'rgba(253, 251, 247, 0.85)');
  gradient.addColorStop(0.6, 'rgba(253, 251, 247, 0.45)');
  gradient.addColorStop(0.8, 'rgba(253, 251, 247, 0.16)');
  gradient.addColorStop(1.0, 'rgba(253, 251, 247, 0)');

  ctx.fillStyle = gradient;
  ctx.fillRect(0, 0, size, size);

  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace;
  texture.minFilter = THREE.LinearFilter;
  texture.magFilter = THREE.LinearFilter;
  return texture;
}

// 全局复用同一张光晕贴图，绝不重复生成（性能保护）
const photoGlowTexture = createPhotoGlowTexture();

// 给照片卡片垫上米白光晕：复用照片同一几何体，仅放大一圈放在照片后方。
// 光晕纹理全局复用；材质按照片独立，便于预览时单独增强。
function attachPhotoGlow(photo: THREE.Mesh): void {
  const glowMaterial = new THREE.MeshBasicMaterial({
    map: photoGlowTexture,
    transparent: true,
    depthWrite: false,
    depthTest: false, // 不写深度/不测深度，避免与照片 z-fighting
    blending: THREE.AdditiveBlending, // 加色混合，柔光叠加在深空上
    side: THREE.DoubleSide,
    opacity: PHOTO_GLOW_OPACITY,
  });

  const glow = new THREE.Mesh(photo.geometry, glowMaterial);
  glow.scale.set(PHOTO_GLOW_SCALE, PHOTO_GLOW_SCALE, 1);
  glow.position.set(0, 0, -0.04); // 垫在照片后方一点点，露出轮廓光
  glow.renderOrder = -1;         // 先画光晕，再画照片（照片盖住光晕中心）
  photo.add(glow);

  photo.userData.glowMaterial = glowMaterial;
}

// 7. 用 Canvas 2D 生成一张“虚拟照片”纹理（纯代码，不使用外部图片）
function createPhotoTexture(index: number): THREE.CanvasTexture {
  const canvas = document.createElement('canvas');
  canvas.width = 512;
  canvas.height = 384;
  const ctx = canvas.getContext('2d')!;

  // 用 index 生成稳定且互不相同的色相
  const hue = (index * 37) % 360;

  // 彩色渐变背景
  const gradient = ctx.createLinearGradient(0, 0, canvas.width, canvas.height);
  gradient.addColorStop(0, `hsl(${hue}, 75%, 55%)`);
  gradient.addColorStop(1, `hsl(${(hue + 60) % 360}, 75%, 35%)`);
  ctx.fillStyle = gradient;
  ctx.fillRect(0, 0, canvas.width, canvas.height);

  // 白色照片边框
  ctx.strokeStyle = '#ffffff';
  ctx.lineWidth = 24;
  ctx.strokeRect(12, 12, canvas.width - 24, canvas.height - 24);

  // 中间压暗色块，突出数字
  ctx.fillStyle = 'rgba(0, 0, 0, 0.25)';
  ctx.fillRect(48, 48, canvas.width - 96, canvas.height - 96);

  // 居中绘制照片编号
  ctx.fillStyle = '#ffffff';
  ctx.font = 'bold 120px system-ui, sans-serif';
  ctx.textAlign = 'center';
  ctx.textBaseline = 'middle';
  ctx.fillText(String(index + 1), canvas.width / 2, canvas.height / 2);

  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace; // 保证颜色显示正确
  return texture;
}

// 8. 生成 50 张照片，随机散落在球壳状空间中
const photoCount = 50;
const photoMeshes: THREE.Mesh[] = []; // 收集所有照片，供 Raycaster 射线检测使用

// 8.5 多种布局参数（P2-B：散落 / 球体 / 圆环 / 螺旋）
const SPHERE_RADIUS = 15; // 球体半径
const RING_RADIUS = 16; // 圆环半径（水平大圆环）
const HELIX_RADIUS = 13; // 螺旋转圈的半径（略微加大，让螺旋更舒展、不再挤成一团）
const HELIX_TURNS = 3; // 螺旋圈数
const HELIX_HEIGHT = 32; // 螺旋总高度（大幅拉高，垂直方向拉得更长、更有立体感）

// 网格布局参数（照片墙）
const GRID_COLUMNS = 6; // 每行最大列数
const GRID_GAP = 0.6; // 照片之间的间距
const GRID_SPACING_X = 1.6 + GRID_GAP; // 占位假照片横向间距（宽 1.6 + 间距）
const GRID_SPACING_Y = 1.2 + GRID_GAP; // 占位假照片纵向间距（高 1.2 + 间距）

// 波浪布局参数（飘动的照片旗帜）：整齐列 + 正弦波起伏
const WAVE_COLUMNS = 8;     // 每行最大列数（比网格更宽，更像一面飘动的旗帜）
const WAVE_FREQ = 0.55;     // 每推进一列增加的相位（决定波浪疏密）
const WAVE_ROW_PHASE = 0.3; // 每推进一行附加的相位（让旗帜斜向飘动、更有层次）
const WAVE_AMP_Y = 0.9;     // Y 轴起伏振幅（相对行间距的比例）
const WAVE_AMP_Z = 0.9;     // Z 轴纵深振幅（相对列间距的比例）

// 隧道布局参数（时空隧道）：照片沿 Z 轴排成同心圆环，越深半径越小
const TUNNEL_RADIUS = 9;    // 最外层（最靠近相机）圆环半径
const TUNNEL_DEPTH = 34;    // 隧道从近到远的总纵深
const TUNNEL_RINGS = 7;     // 同心圆环数量
const TUNNEL_RADIUS_MIN_RATIO = 0.25; // 最深处圆环半径占最外环的比例

// 用 Fibonacci 球体算法，把 photoCount 个点均匀铺在球面上
function fibonacciSphere(count: number, radius: number): THREE.Vector3[] {
  const points: THREE.Vector3[] = [];
  const goldenAngle = Math.PI * (3 - Math.sqrt(5));
  for (let i = 0; i < count; i++) {
    const y = 1 - (i / (count - 1)) * 2; // y 从 1 递减到 -1
    const r = Math.sqrt(Math.max(0, 1 - y * y));
    const theta = goldenAngle * i;
    points.push(
      new THREE.Vector3(
        Math.cos(theta) * r * radius,
        y * radius,
        Math.sin(theta) * r * radius
      )
    );
  }
  return points;
}

// 圆环布局：照片在水平（XZ 平面）的大圆环上均匀分布
function buildRingPositions(count: number, radius: number): THREE.Vector3[] {
  const points: THREE.Vector3[] = [];
  for (let i = 0; i < count; i++) {
    const theta = (i / count) * Math.PI * 2;
    points.push(
      new THREE.Vector3(Math.cos(theta) * radius, 0, Math.sin(theta) * radius)
    );
  }
  return points;
}

// 螺旋布局：像 DNA 链条一样向上盘旋
function buildHelixPositions(
  count: number,
  radius: number,
  turns: number,
  height: number
): THREE.Vector3[] {
  const points: THREE.Vector3[] = [];
  for (let i = 0; i < count; i++) {
    const t = count === 1 ? 0 : i / (count - 1); // 0 -> 1
    const theta = t * turns * Math.PI * 2; // 绕圈角度
    const y = (t - 0.5) * height; // 从 -height/2 升到 +height/2
    points.push(
      new THREE.Vector3(Math.cos(theta) * radius, y, Math.sin(theta) * radius)
    );
  }
  return points;
}

// 网格布局：把照片排成整齐的平面阵列（照片墙），Z 轴统一为 0，形成一张正对相机的照片墙
function buildGridPositions(
  count: number,
  columns: number,
  cellX: number,
  cellY: number
): THREE.Vector3[] {
  const points: THREE.Vector3[] = [];
  const cols = Math.max(1, Math.min(count, columns)); // 列数不超过照片总数
  const rows = Math.ceil(count / cols);               // 行数
  for (let i = 0; i < count; i++) {
    const col = i % cols;
    const row = Math.floor(i / cols);
    const x = (col - (cols - 1) / 2) * cellX;         // 水平居中
    const y = ((rows - 1) / 2 - row) * cellY;         // 顶部在上、垂直居中
    points.push(new THREE.Vector3(x, y, 0));          // Z 统一为 0
  }
  return points;
}

// 波浪布局：照片排成整齐的列，Z 轴（纵深）和 Y 轴（高度）按正弦波平滑起伏，
// 像一面正在飘动的照片旗帜。
function buildWavePositions(
  count: number,
  columns: number,
  cellX: number,
  cellY: number
): THREE.Vector3[] {
  const points: THREE.Vector3[] = [];
  const cols = Math.max(1, Math.min(count, columns)); // 列数不超过照片总数
  const rows = Math.ceil(count / cols);               // 行数
  for (let i = 0; i < count; i++) {
    const col = i % cols;
    const row = Math.floor(i / cols);
    const x = (col - (cols - 1) / 2) * cellX;         // 水平排列，与网格一致
    const baseY = ((rows - 1) / 2 - row) * cellY;     // 顶部在上、垂直居中
    // 沿列方向传播的正弦波：列越靠右相位越大，形成从左到右的波浪起伏
    const phase = col * WAVE_FREQ + row * WAVE_ROW_PHASE;
    const y = baseY + Math.sin(phase) * cellY * WAVE_AMP_Y;       // 高度随正弦起伏
    const z = Math.sin(phase + Math.PI / 2) * cellX * WAVE_AMP_Z; // 纵深错位起伏
    points.push(new THREE.Vector3(x, y, z));
  }
  return points;
}

// 隧道布局：照片形成真正的「时空隧道」——多层同心圆环，越往 Z 轴深处半径越小，
// 每张照片朝向圆心（Z 轴深处），驾驶视角一路向隧道里延伸。
function buildTunnelPositions(
  count: number,
  radius: number,
  depth: number,
  rings: number
): THREE.Vector3[] {
  const points: THREE.Vector3[] = [];
  for (let i = 0; i < count; i++) {
    points.push(tunnelPoint(i, count, radius, depth, rings));
  }
  return points;
}

const gridPositions = buildGridPositions(
  photoCount,
  GRID_COLUMNS,
  GRID_SPACING_X,
  GRID_SPACING_Y
);
const spherePositions = fibonacciSphere(photoCount, SPHERE_RADIUS);
const ringPositions = buildRingPositions(photoCount, RING_RADIUS);
const helixPositions = buildHelixPositions(
  photoCount,
  HELIX_RADIUS,
  HELIX_TURNS,
  HELIX_HEIGHT
);
const wavePositions = buildWavePositions(
  photoCount,
  WAVE_COLUMNS,
  GRID_SPACING_X,
  GRID_SPACING_Y
);
const tunnelPositions = buildTunnelPositions(
  photoCount,
  TUNNEL_RADIUS,
  TUNNEL_DEPTH,
  TUNNEL_RINGS
);

// 朝向辅助：计算“面向屏幕中心（原点）”的目标四元数
// 复用同一个 Object3D，避免每帧 new 对象造成额外开销
const lookAtCenter = new THREE.Object3D();

function facingCenter(position: THREE.Vector3): THREE.Quaternion {
  lookAtCenter.position.copy(position);
  lookAtCenter.lookAt(0, 0, 0); // 让照片正面（+Z）指向原点 / 屏幕中心
  return lookAtCenter.quaternion.clone();
}

// 七种布局的名称
type LayoutName = 'scatter' | 'sphere' | 'ring' | 'helix' | 'grid' | 'wave' | 'tunnel';

const layoutLerp = 0.06; // 布局切换动画的平滑系数

function buildPlaceholderPhotos(): void {
  // 每次重建都新建一份几何体，避免复用被 dispose 过的旧几何体导致渲染异常
  const placeholderGeometry = new THREE.PlaneGeometry(1.6, 1.2);
  for (let i = 0; i < photoCount; i++) {
  const texture = createPhotoTexture(i);
  const material = new THREE.MeshBasicMaterial({
    map: texture,
    side: THREE.DoubleSide, // 背面也可见
    transparent: true, // 开启透明，聚焦时可平滑降低其他照片透明度
    opacity: 1,
  });
  const photo = new THREE.Mesh(placeholderGeometry, material);
  attachPhotoGlow(photo); // 米白光晕垫在下方

  // 球壳内随机分布（半径 9 ~ 23，形成星云般的悬浮感）
  const radius = 9 + Math.random() * 14;
  const theta = Math.random() * Math.PI * 2;
  const phi = Math.acos(2 * Math.random() - 1);
  photo.position.set(
    radius * Math.sin(phi) * Math.cos(theta),
    radius * Math.sin(phi) * Math.sin(theta),
    radius * Math.cos(phi)
  );

  // 随机朝向，像漂浮在宇宙里
  photo.rotation.set(
    Math.random() * Math.PI * 2,
    Math.random() * Math.PI * 2,
    Math.random() * Math.PI * 2
  );

  // 记录初始状态，关闭聚焦时用于平滑飞回原位
  photo.userData.homePosition = photo.position.clone();
  photo.userData.homeRotation = photo.quaternion.clone();
  photo.userData.homeScale = photo.scale.clone();

  // 散落布局：记录随机散落的初始位置 / 朝向（散开时恢复随机朝向）
  photo.userData.originalPosition = photo.position.clone();
  photo.userData.originalRotation = photo.quaternion.clone();

  // 球体布局：球面目标坐标 + 面向屏幕中心的目标朝向
  photo.userData.spherePosition = spherePositions[i].clone();
  photo.userData.sphereRotation = facingCenter(spherePositions[i]);

  // 圆环布局：水平圆环目标坐标 + 面向屏幕中心的目标朝向
  photo.userData.ringPosition = ringPositions[i].clone();
  photo.userData.ringRotation = facingCenter(ringPositions[i]);

  // 螺旋布局：DNA 盘旋目标坐标 + 面向屏幕中心的目标朝向
  photo.userData.helixPosition = helixPositions[i].clone();
  photo.userData.helixRotation = facingCenter(helixPositions[i]);

  // 网格布局：整齐照片墙目标坐标 + 面向相机初始位置的目标朝向
  photo.userData.gridPosition = gridPositions[i].clone();
  photo.userData.gridRotation = facingCenter(gridPositions[i]);

  // 波浪布局：飘动旗帜目标坐标 + 面向屏幕中心的目标朝向
  photo.userData.wavePosition = wavePositions[i].clone();
  photo.userData.waveRotation = facingCenter(wavePositions[i]);

  // 隧道布局：圆筒通道目标坐标 + 面向屏幕中心的目标朝向
  photo.userData.tunnelPosition = tunnelPositions[i].clone();
  photo.userData.tunnelRotation = facingCenter(tunnelPositions[i]);

  // 当前实际目标位置 / 朝向（初始为散落状态）
  photo.userData.targetPosition = photo.userData.originalPosition.clone();
  photo.userData.targetRotation = photo.userData.originalRotation.clone();

  scene.add(photo);
  photoMeshes.push(photo);
  }
}

buildPlaceholderPhotos();

// 9. 窗口尺寸变化时自适应
window.addEventListener('resize', () => {
  camera.aspect = window.innerWidth / window.innerHeight;
  camera.updateProjectionMatrix();
  renderer.setSize(window.innerWidth, window.innerHeight);
});

// 10. 3D 聚焦预览：点击照片“平滑飞到镜头前”，点击空白飞回原位
const raycaster = new THREE.Raycaster();
const pointerNDC = new THREE.Vector2();

// 当前聚焦的照片（null 表示没有聚焦）
let selectedPhoto: THREE.Mesh | null = null;

// 聚焦动效参数
const focusLerp = 0.08; // 平滑系数，越大飞得越快
const focusDistance = 6; // 飞到离相机多远的位置
const focusScale = 1.5; // 聚焦时放大倍数

// —— 放大预览：滚轮缩放范围 1.0 ~ 5.0，左键拖拽平移偏移 ——
const ZOOM_MIN = 1.0;
const ZOOM_MAX = 5.0;
let photoZoom = 1.0; // 当前滚轮缩放倍数（1.0 = 预览基准大小）
const panOffset = new THREE.Vector3(); // 预览时累计的平移偏移（世界坐标）

// 复用临时变量，避免每帧 new 对象造成额外开销
const cameraDir = new THREE.Vector3();
const focusTargetPos = new THREE.Vector3();
const focusTargetScale = new THREE.Vector3();
const cameraRight = new THREE.Vector3(); // 相机的世界右向量（用于拖拽平移）
const cameraUp = new THREE.Vector3();   // 相机的世界上向量（用于拖拽平移）
const lookTarget = new THREE.Object3D(); // 用于计算“面向镜头”的目标朝向

// —— 自定义惯性滑行（太空失重手感） ——
// OrbitControls 自带阻尼已提供“基础惯性”，这里再加一层「甩动惯量」补强：
// 拖拽旋转时实时记录角速度，松手后在渲染循环里用 Vector2.lerp 让角速度平滑逼近 0，
// 同时按球坐标持续推动相机绕中心滑行，就像在太空中失重滑行。
const flingZero = new THREE.Vector2();       // 角速度要归零的目标
const flingVelocity = new THREE.Vector2();   // x=水平(方位角 theta)速度, y=垂直(极角 phi)速度
const FLING_DAMP = 0.10;       // 每帧逼近 0 的比例（越小滑得越久、越飘）
const FLING_STOP = 0.001;      // 角速度模长低于此值即停止，避免无限微小漂移
const FLING_PHI_CLAMP = 0.08;  // 极角安全余量，避免越过南北极造成 gimbal 翻转
let isOrbitDragging = false;   // 是否正在左键拖拽旋转
let orbitLastX = 0;            // 上一次指针 X（用于计算瞬时像素速度）
let orbitLastY = 0;            // 上一次指针 Y
const flingOffset = new THREE.Vector3();     // 相机相对中心的偏移（复用）
const flingSpherical = new THREE.Spherical(); // 复用，避免每帧 new 对象

function handleClick(event: PointerEvent) {
  // 把鼠标屏幕坐标转换为归一化设备坐标（-1 ~ 1）
  const rect = renderer.domElement.getBoundingClientRect();
  pointerNDC.set(
    ((event.clientX - rect.left) / rect.width) * 2 - 1,
    -((event.clientY - rect.top) / rect.height) * 2 + 1
  );

  // 从相机射出射线，检测是否点中某张照片
  raycaster.setFromCamera(pointerNDC, camera);

  // Bug 1 修复：当前正聚焦放大某张照片时，射线只检测它本身，
  // 保证第二次点击一定命中它，绝不会穿透到后面 / 相邻的照片。
  const targets = selectedPhoto ? [selectedPhoto] : photoMeshes;

  // intersectObjects 返回结果默认按距离从小到大排序，hits[0] 即离相机最近的一张。
  const hits = raycaster.intersectObjects(targets, false);

  if (hits.length > 0) {
    const hitPhoto = hits[0].object as THREE.Mesh;
    if (hitPhoto === selectedPhoto) {
      // 再次点击当前已聚焦的照片：才打开原图“大图”高清预览。
      // 调整后的顺序：第一次点击 = 平滑淡入 + 可拖拽/缩放预览；
      // 第二次点击 = 显示原图大图。
      if (hitPhoto.userData.isImported === true) {
        void previewOriginal(
          Number(hitPhoto.userData.sourceIndex),
          hitPhoto.userData.originalRel as string | undefined
        );
      }
      return;
    }
    // 第一次点中照片 -> 进入可滑动预览（平滑淡入），锁定相机拖拽，
    // 但保留 autoRotate，让背后的星空 / 场景继续缓慢转动，避免画面单调。
    selectedPhoto = hitPhoto;
    photoZoom = 1.0;   // 每次进入预览都从基准大小开始
    panOffset.set(0, 0, 0);
    flingVelocity.set(0, 0); // 立即清零惯性滑行，确保照片能稳稳定位到眼前
    controls.autoRotate = true;   // 背景继续缓慢旋转
    controls.enabled = false;
  } else {
    // 点空白 -> 关闭聚焦，照片平滑飞回原位，并恢复原始大小/位置
    selectedPhoto = null;
    photoZoom = 1.0;
    panOffset.set(0, 0, 0);
    controls.enabled = true;
    controls.autoRotate = true;
  }
}

// 点击防误触：只有“按下并几乎在原地松开”才算单击，拖拽旋转不算
let pointerDownX = 0;
let pointerDownY = 0;
let pointerMoved = false;

// 预览拖拽平移状态（只有聚焦某张照片时生效）
let isPanning = false;
let panLastX = 0;
let panLastY = 0;

renderer.domElement.addEventListener('pointerdown', (event) => {
  pointerDownX = event.clientX;
  pointerDownY = event.clientY;
  pointerMoved = false;

  // 非预览 + 左键 = 轨道旋转拖拽：标记开始，并清空上一段残余滑行，交给本次拖拽重新积累
  if (!selectedPhoto && event.button === 0) {
    isOrbitDragging = true;
    flingVelocity.set(0, 0);
  }
  orbitLastX = event.clientX;
  orbitLastY = event.clientY;

  // 预览状态下，按住左键准备拖动平移查看局部细节
  if (selectedPhoto && event.button === 0) {
    isPanning = true;
    panLastX = event.clientX;
    panLastY = event.clientY;
  }
});

renderer.domElement.addEventListener('pointermove', (event) => {
  const dx = event.clientX - pointerDownX;
  const dy = event.clientY - pointerDownY;
  if (dx * dx + dy * dy > 16) {
    pointerMoved = true; // 位移超过 4 像素，视为拖拽（防误触）
  }

  // —— 记录轨道旋转的瞬时角速度（像素 → 弧度映射与 OrbitControls 保持一致） ——
  if (isOrbitDragging) {
    const moveX = event.clientX - orbitLastX;
    const moveY = event.clientY - orbitLastY;
    orbitLastX = event.clientX;
    orbitLastY = event.clientY;

    const twoPIOverH = (2 * Math.PI) / renderer.domElement.clientHeight;
    const rotateSpeed = 1.0; // 与 OrbitControls.rotateSpeed 一致
    // OrbitControls: rotateLeft(2π·dx/h)=>theta 减小；rotateUp(2π·dy/h)=>phi 减小，
    // 故滑行角速度取负，方向与“把场景甩出去”一致。
    flingVelocity.x = -moveX * twoPIOverH * rotateSpeed;
    flingVelocity.y = -moveY * twoPIOverH * rotateSpeed;
  }

  // 预览状态下拖动：把屏幕像素位移换算成世界坐标位移，平移照片
  if (isPanning && selectedPhoto) {
    const px = event.clientX - panLastX;
    const py = event.clientY - panLastY;
    panLastX = event.clientX;
    panLastY = event.clientY;

    const fovRad = THREE.MathUtils.degToRad(camera.fov);
    const visibleHeight = 2 * Math.tan(fovRad / 2) * focusDistance;
    const unitsPerPixel = visibleHeight / renderer.domElement.clientHeight;

    camera.getWorldDirection(cameraDir);
    cameraRight.crossVectors(cameraDir, camera.up).normalize();
    cameraUp.crossVectors(cameraRight, cameraDir).normalize();

    panOffset.addScaledVector(cameraRight, px * unitsPerPixel);
    panOffset.addScaledVector(cameraUp, -py * unitsPerPixel);
  }
});

renderer.domElement.addEventListener('pointerup', (event) => {
  isOrbitDragging = false; // 结束轨道拖拽，惯性速度交给渲染循环去衰减滑行
  isPanning = false;
  if (pointerMoved) return; // 拖拽旋转后松开，不触发点击
  handleClick(event);
});

// 预览滚轮缩放：把照片放大/缩小，范围 1.0 ~ 5.0
renderer.domElement.addEventListener(
  'wheel',
  (event) => {
    if (!selectedPhoto) return; // 非预览状态交给 OrbitControls 缩放相机
    event.preventDefault();
    event.stopPropagation();
    const factor = event.deltaY < 0 ? 1.1 : 1 / 1.1;
    photoZoom = THREE.MathUtils.clamp(photoZoom * factor, ZOOM_MIN, ZOOM_MAX);
  },
  { passive: false }
);

// 10.5 玻璃态控制面板：点击按钮切换布局（散落 / 球体 / 圆环 / 螺旋 / 网格 / 波浪 / 隧道）
const layoutButtons = Array.from(
  document.querySelectorAll<HTMLButtonElement>('.glass-btn[data-layout]')
);

let currentLayout: LayoutName = 'scatter'; // 当前激活布局（手机传图插入新照片时用来归位）

// —— 参数面板实时乘数：空间半径/间距（X、Z 轴）与纵向缩放/高度（Y 轴） ——
let layoutScaleMultiplier = 1.0;
let layoutHeightMultiplier = 1.0;

// 把布局基础坐标按滑块乘数缩放：X/Z 乘以空间半径乘数，Y 乘以纵向高度乘数
function applySliderScale(base: THREE.Vector3, out: THREE.Vector3): void {
  out.set(
    base.x * layoutScaleMultiplier,
    base.y * layoutHeightMultiplier,
    base.z * layoutScaleMultiplier
  );
}

function applyLayout(layout: LayoutName): void {
  currentLayout = layout;

  // 遍历所有照片，把它们的 targetPosition / targetRotation 设为对应布局（目标坐标叠加滑块缩放）
  for (const photo of photoMeshes) {
    const target = photo.userData;
    switch (layout) {
      case 'sphere':
        applySliderScale(target.spherePosition, target.targetPosition);
        target.targetRotation.copy(target.sphereRotation);
        break;
      case 'ring':
        applySliderScale(target.ringPosition, target.targetPosition);
        target.targetRotation.copy(target.ringRotation);
        break;
      case 'helix':
        applySliderScale(target.helixPosition, target.targetPosition);
        target.targetRotation.copy(target.helixRotation);
        break;
      case 'grid':
        applySliderScale(target.gridPosition, target.targetPosition);
        target.targetRotation.copy(target.gridRotation);
        break;
      case 'wave':
        applySliderScale(target.wavePosition, target.targetPosition);
        target.targetRotation.copy(target.waveRotation);
        break;
      case 'tunnel':
        applySliderScale(target.tunnelPosition, target.targetPosition);
        target.targetRotation.copy(target.tunnelRotation);
        break;
      case 'scatter':
      default:
        applySliderScale(target.originalPosition, target.targetPosition);
        target.targetRotation.copy(target.originalRotation);
        break;
    }
  }

  // 更新按钮高亮状态
  for (const button of layoutButtons) {
    button.classList.toggle('active', button.dataset.layout === layout);
  }
}

for (const button of layoutButtons) {
  button.addEventListener('click', () => {
    applyLayout(button.dataset.layout as LayoutName);
  });
}

// —— 参数面板：两个悬浮滑块实时调节布局（空间半径/间距、纵向缩放/高度） ——
const layoutScaleSlider = document.getElementById('layout-scale') as HTMLInputElement | null;
const layoutHeightSlider = document.getElementById('layout-height') as HTMLInputElement | null;
const layoutScaleValue = document.getElementById('layout-scale-value');
const layoutHeightValue = document.getElementById('layout-height-value');

function updateSliderLabels(): void {
  if (layoutScaleValue) {
    layoutScaleValue.textContent = layoutScaleMultiplier.toFixed(2);
  }
  if (layoutHeightValue) {
    layoutHeightValue.textContent = layoutHeightMultiplier.toFixed(2);
  }
}

if (layoutScaleSlider) {
  layoutScaleSlider.addEventListener('input', () => {
    const value = parseFloat(layoutScaleSlider.value);
    layoutScaleMultiplier = Number.isFinite(value) ? value : 1.0;
    updateSliderLabels();
    applyLayout(currentLayout); // 照片实时平滑飞向新计算出的位置
  });
}

if (layoutHeightSlider) {
  layoutHeightSlider.addEventListener('input', () => {
    const value = parseFloat(layoutHeightSlider.value);
    layoutHeightMultiplier = Number.isFinite(value) ? value : 1.0;
    updateSliderLabels();
    applyLayout(currentLayout);
  });
}

updateSliderLabels();

// 11. 渲染循环：每帧用 lerp 做平滑聚焦 / 回位动画
let lastBgTime = performance.now();

function animate() {
  requestAnimationFrame(animate);

  // —— 背景呼吸感：推进共享时钟 + 让星空极其缓慢地漂移旋转 ——
  const now = performance.now();
  const delta = Math.min(0.05, Math.max(0, (now - lastBgTime) / 1000));
  lastBgTime = now;
  bgTime += delta;
  starGroup.rotation.y += delta * 0.012;
  // 用 sin(time) 让部分星星做微弱的呼吸闪烁
  updateStarTwinkle();

  controls.update();

  // —— 自定义惯性滑行：拖拽松手后相机沿原方向继续做带阻尼的太空滑行 ——
  // 只在不聚焦、未按住拖拽、且轨道控制可用时生效。
  // 聚焦照片飞入时 selectedPhoto 已被赋值且 flingVelocity 已清零，这里不会执行，
  // 所以绝不会干扰照片定位；布局切换只移动照片、不动相机，同样不受影响。
  if (!selectedPhoto && controls.enabled && !isOrbitDragging) {
    if (flingVelocity.lengthSq() > FLING_STOP * FLING_STOP) {
      // 把相机相对中心的偏移转成球坐标，推进水平/垂直角（与 OrbitControls 轨道完全同构）
      flingOffset.subVectors(camera.position, controls.target);
      flingSpherical.setFromVector3(flingOffset);
      flingSpherical.theta += flingVelocity.x;
      flingSpherical.phi += flingVelocity.y;
      flingSpherical.phi = THREE.MathUtils.clamp(
        flingSpherical.phi,
        FLING_PHI_CLAMP,
        Math.PI - FLING_PHI_CLAMP
      );
      flingSpherical.makeSafe();
      flingOffset.setFromSpherical(flingSpherical);
      camera.position.copy(controls.target).add(flingOffset);
      camera.lookAt(controls.target);
    }
    // 用 lerp 让角速度平滑逼近 0（等价指数衰减，实现“惯性滑行”到自然停下）
    flingVelocity.lerp(flingZero, FLING_DAMP);
    if (flingVelocity.lengthSq() < FLING_STOP * FLING_STOP) {
      flingVelocity.set(0, 0);
    }
  }

  // 相机当前朝向（用于计算镜头正前方目标点）
  camera.getWorldDirection(cameraDir);

  for (const photo of photoMeshes) {
    const material = photo.material as THREE.MeshBasicMaterial;
    const home = photo.userData;

    if (photo === selectedPhoto) {
      // 1) 平滑飞到镜头正前方，并叠加拖拽平移的偏移
      focusTargetPos
        .copy(camera.position)
        .addScaledVector(cameraDir, focusDistance)
        .add(panOffset);
      photo.position.lerp(focusTargetPos, focusLerp);

      // 2) 平滑转动，始终面向镜头
      lookTarget.position.copy(photo.position);
      lookTarget.lookAt(camera.position);
      photo.quaternion.slerp(lookTarget.quaternion, focusLerp);

      // 3) 平滑放大（滚轮缩放范围 1.0 ~ 5.0，叠加在基准倍数上）
      photo.scale.lerp(
        focusTargetScale.setScalar(focusScale * photoZoom),
        focusLerp
      );

      // 4) 自身保持完全不透明
      material.opacity += (1 - material.opacity) * focusLerp;
    } else {
      // 非聚焦照片：平滑飞向当前目标（球体坐标、圆环坐标或初始散落位置）
      photo.position.lerp(home.targetPosition, layoutLerp);

      // 修复镜像：让照片正面（+Z）始终面向镜头。
      // 之前照片正面朝内（lookAt 原点）叠加双面渲染，旋转视角时会把“背面”
      // 翻到眼前，底片内容左右镜像。改成每帧面向相机后，用户永远只看到正面，
      // 从根本上杜绝左右镜像反转。
      lookTarget.position.copy(photo.position);
      lookTarget.lookAt(camera.position);
      photo.quaternion.slerp(lookTarget.quaternion, layoutLerp);

      photo.scale.lerp(home.homeScale, layoutLerp);

      // 有聚焦对象时降到 0.2 做视觉聚焦，否则恢复为 1
      const targetOpacity = selectedPhoto ? 0.2 : 1;
      material.opacity += (targetOpacity - material.opacity) * focusLerp;
    }

    // 米白光晕：预览（飞入镜头前）时略微增强，其余恢复基础透明度
    const glowMaterial = photo.userData.glowMaterial as THREE.MeshBasicMaterial | undefined;
    if (glowMaterial) {
      const glowTarget = photo === selectedPhoto ? PHOTO_GLOW_OPACITY_FOCUS : PHOTO_GLOW_OPACITY;
      glowMaterial.opacity += (glowTarget - glowMaterial.opacity) * focusLerp;
    }
  }

  renderer.render(scene, camera);
}

animate();

// ============================================================
// P3-A：导入本地真实照片（防崩溃 / 防内存溢出）
// ============================================================

// —— 硬限制常量 ——
const IMPORT_MAX_PHOTOS = 150;                 // 最多导入 150 张
const IMPORT_MAX_FILE_SIZE = 15 * 1024 * 1024; // 单文件上限 15MB
const IMPORT_BASE_SIZE = 1.6;                  // 照片平面基准尺寸
const IMPORT_ALLOWED_EXTENSIONS = ['jpg', 'jpeg', 'png', 'webp'];
const IMPORT_BATCH_SIZE = 20;                  // 每批最多读取/传输 20 张，防止 300 张瞬间撑爆内存

// —— 布局坐标辅助：按 (index, count) 动态计算，适配任意照片数量 ——
function fibSpherePoint(index: number, count: number, radius: number): THREE.Vector3 {
  const goldenAngle = Math.PI * (3 - Math.sqrt(5));
  const y = count === 1 ? 0 : 1 - (index / (count - 1)) * 2;
  const r = Math.sqrt(Math.max(0, 1 - y * y));
  const theta = goldenAngle * index;
  return new THREE.Vector3(Math.cos(theta) * r * radius, y * radius, Math.sin(theta) * r * radius);
}

function ringPoint(index: number, count: number, radius: number): THREE.Vector3 {
  const theta = count === 0 ? 0 : (index / count) * Math.PI * 2;
  return new THREE.Vector3(Math.cos(theta) * radius, 0, Math.sin(theta) * radius);
}

function helixPoint(index: number, count: number, radius: number, turns: number, height: number): THREE.Vector3 {
  const t = count <= 1 ? 0 : index / (count - 1);
  const theta = t * turns * Math.PI * 2;
  const y = (t - 0.5) * height;
  return new THREE.Vector3(Math.cos(theta) * radius, y, Math.sin(theta) * radius);
}

// 网格布局：把第 index 张照片排进 rows×cols 的平面阵列，返回居中后的相对坐标（Z=0 照片墙）
function gridPoint(
  index: number,
  count: number,
  columns: number,
  cellX: number,
  cellY: number
): THREE.Vector3 {
  const cols = Math.max(1, Math.min(count, columns)); // 列数不超过照片总数
  const rows = Math.ceil(count / cols);               // 行数
  const col = index % cols;                           // 所在列
  const row = Math.floor(index / cols);               // 所在行
  const x = (col - (cols - 1) / 2) * cellX;           // 水平居中
  const y = ((rows - 1) / 2 - row) * cellY;           // 顶部在上、垂直居中
  return new THREE.Vector3(x, y, 0);                  // Z 统一为 0
}

// 波浪布局：第 index 张照片排进整齐的列，Z 轴 / Y 轴按正弦波起伏（飘动旗帜）
function wavePoint(
  index: number,
  count: number,
  columns: number,
  cellX: number,
  cellY: number
): THREE.Vector3 {
  const cols = Math.max(1, Math.min(count, columns));
  const rows = Math.ceil(count / cols);
  const col = index % cols;
  const row = Math.floor(index / cols);
  const x = (col - (cols - 1) / 2) * cellX;
  const baseY = ((rows - 1) / 2 - row) * cellY;
  const phase = col * WAVE_FREQ + row * WAVE_ROW_PHASE;
  const y = baseY + Math.sin(phase) * cellY * WAVE_AMP_Y;
  const z = Math.sin(phase + Math.PI / 2) * cellX * WAVE_AMP_Z;
  return new THREE.Vector3(x, y, z);
}

// 隧道布局：第 index 张照片落在它所属的同心圆环上。
// 圆环越往 Z 轴深处半径越小；同一圆环内照片均匀分布，相邻环错开半格避免连成一条线。
function tunnelPoint(
  index: number,
  count: number,
  radius: number,
  depth: number,
  rings: number
): THREE.Vector3 {
  // 圆环数量夹到 [1, count]，避免空环或超出照片总数
  const ringCount = Math.max(1, Math.min(Math.round(rings), count));

  // 每个圆环的半径与 Z（从近到远），越深处半径越小
  const radii: number[] = [];
  const zs: number[] = [];
  for (let r = 0; r < ringCount; r++) {
    const t = ringCount === 1 ? 0.5 : r / (ringCount - 1); // 0=近 -> 1=远
    radii.push(radius * (1 - t * (1 - TUNNEL_RADIUS_MIN_RATIO)));
    zs.push((0.5 - t) * depth); // 前半球 +depth/2 -> 后半球 -depth/2
  }

  // 按圆环半径加权分配照片：外环（大环）多放、内环（小环）少放
  const weights = radii.map((r) => Math.max(0.01, r));
  const totalWeight = weights.reduce((s, w) => s + w, 0);
  const counts: number[] = [];
  let assigned = 0;
  for (let r = 0; r < ringCount; r++) {
    const c = Math.floor((count * weights[r]) / totalWeight);
    counts.push(c);
    assigned += c;
  }
  // 补齐 / 扣减，让总数严格等于 count（优先补到外环）
  for (let r = 0; assigned < count; r = (r + 1) % ringCount) {
    counts[r]++;
    assigned++;
  }
  for (let r = 0; assigned > count; r = (r + 1) % ringCount) {
    if (counts[r] > 0) {
      counts[r]--;
      assigned--;
    }
  }

  // 定位 index 落在哪一环
  let acc = 0;
  for (let r = 0; r < ringCount; r++) {
    if (index < acc + counts[r]) {
      const local = index - acc;
      const n = Math.max(1, counts[r]);
      const stagger = (r % 2) * (Math.PI / n); // 相邻环错开半格
      const theta = (local / n) * Math.PI * 2 + stagger;
      return new THREE.Vector3(
        Math.cos(theta) * radii[r],
        Math.sin(theta) * radii[r],
        zs[r]
      );
    }
    acc += counts[r];
  }

  // 兜底（理论上不会走到）：落在最外环
  return new THREE.Vector3(radius, 0, depth / 2);
}

// —— 读取图片真实宽高（兼容 HTMLImageElement / Canvas） ——
function getImageSize(img: unknown): { width: number; height: number } {
  const s = img as { width?: number; height?: number; naturalWidth?: number; naturalHeight?: number };
  return { width: s?.width ?? s?.naturalWidth ?? 0, height: s?.height ?? s?.naturalHeight ?? 0 };
}

// 宽高比夹取到安全区间，避免超长/超高照片平面失控
function clampAspect(ratio: number): number {
  if (!Number.isFinite(ratio) || ratio <= 0) return 1;
  return Math.min(4, Math.max(0.25, ratio));
}

// 依据宽高比计算照片平面尺寸（横图以宽为基准，竖图以高为基准）
function computePlaneSize(ratio: number): { width: number; height: number } {
  if (ratio >= 1) {
    return { width: IMPORT_BASE_SIZE, height: IMPORT_BASE_SIZE / ratio };
  }
  return { width: IMPORT_BASE_SIZE * ratio, height: IMPORT_BASE_SIZE };
}

// —— 彻底释放旧的 geometry / material / texture（防止内存泄漏） ——
function disposeAllPhotos(): void {
  for (const photo of photoMeshes) {
    scene.remove(photo);
    // 释放光晕材质（光晕贴图是全局复用，不在此处 dispose）
    const glowMaterial = photo.userData.glowMaterial as THREE.MeshBasicMaterial | undefined;
    if (glowMaterial) {
      glowMaterial.dispose();
      photo.userData.glowMaterial = null;
    }
    const material = photo.material as THREE.MeshBasicMaterial;
    if (material.map) {
      material.map.dispose();
      material.map = null;
    }
    material.dispose();
    photo.geometry.dispose();
  }
  photoMeshes.length = 0;
  selectedPhoto = null;
  photoZoom = 1.0;
  panOffset.set(0, 0, 0);
  controls.enabled = true;
  controls.autoRotate = true;
}

// —— 依据真实宽高比动态调整 PlaneGeometry，保证照片不变形 ——
function addImportedPhoto(
  texture: THREE.Texture,
  index: number,
  total: number,
  sphereRadius: number,
  ringRadius: number,
  helixRadius: number,
  helixHeight: number,
  tunnelRadius: number,
  tunnelDepth: number
): void {
  const { width, height } = getImageSize(texture.image);
  const ratio = clampAspect(width / height);
  const planeSize = computePlaneSize(ratio);
  const planeGeometry = new THREE.PlaneGeometry(planeSize.width, planeSize.height);

  const material = new THREE.MeshBasicMaterial({
    map: texture,
    side: THREE.DoubleSide,
    transparent: true,
    opacity: 1,
  });
  const photo = new THREE.Mesh(planeGeometry, material);
  attachPhotoGlow(photo); // 米白光晕垫在下方

  // 散落布局：随机球壳位置 + 随机朝向
  const r = 9 + Math.random() * 14;
  const theta = Math.random() * Math.PI * 2;
  const phi = Math.acos(2 * Math.random() - 1);
  photo.position.set(r * Math.sin(phi) * Math.cos(theta), r * Math.sin(phi) * Math.sin(theta), r * Math.cos(phi));
  photo.rotation.set(Math.random() * Math.PI * 2, Math.random() * Math.PI * 2, Math.random() * Math.PI * 2);

  photo.userData.homePosition = photo.position.clone();
  photo.userData.homeRotation = photo.quaternion.clone();
  photo.userData.homeScale = photo.scale.clone();
  photo.userData.originalPosition = photo.position.clone();
  photo.userData.originalRotation = photo.quaternion.clone();

  const sp = fibSpherePoint(index, total, sphereRadius);
  photo.userData.spherePosition = sp;
  photo.userData.sphereRotation = facingCenter(sp);

  const rp = ringPoint(index, total, ringRadius);
  photo.userData.ringPosition = rp;
  photo.userData.ringRotation = facingCenter(rp);

  const hp = helixPoint(index, total, helixRadius, HELIX_TURNS, helixHeight);
  photo.userData.helixPosition = hp;
  photo.userData.helixRotation = facingCenter(hp);

  // 网格布局：整齐照片墙目标坐标 + 面向相机初始位置的目标朝向
  const gp = gridPoint(index, total, GRID_COLUMNS, IMPORT_BASE_SIZE + GRID_GAP, IMPORT_BASE_SIZE + GRID_GAP);
  photo.userData.gridPosition = gp;
  photo.userData.gridRotation = facingCenter(gp);

  // 波浪布局：飘动旗帜目标坐标 + 面向屏幕中心的目标朝向
  const wp = wavePoint(index, total, WAVE_COLUMNS, IMPORT_BASE_SIZE + GRID_GAP, IMPORT_BASE_SIZE + GRID_GAP);
  photo.userData.wavePosition = wp;
  photo.userData.waveRotation = facingCenter(wp);

  // 隧道布局：圆筒通道目标坐标 + 面向屏幕中心的目标朝向
  const tp = tunnelPoint(index, total, tunnelRadius, tunnelDepth, TUNNEL_RINGS);
  photo.userData.tunnelPosition = tp;
  photo.userData.tunnelRotation = facingCenter(tp);

  photo.userData.targetPosition = photo.userData.originalPosition.clone();
  photo.userData.targetRotation = photo.userData.originalRotation.clone();

  scene.add(photo);
  photoMeshes.push(photo);
}

// —— 文件类型 / 隐藏文件 / 大小 拦截 ——
function isHiddenFile(file: File): boolean {
  const name = file.name || '';
  const relPath = (file as File & { webkitRelativePath?: string }).webkitRelativePath || name;
  if (name.startsWith('.')) return true;
  for (const seg of relPath.split('/')) {
    if (seg === '__MACOSX' || seg.startsWith('.')) return true;
  }
  return false;
}

function filterPhotoFiles(files: File[]): File[] {
  const result: File[] = [];
  for (const file of files) {
    if (isHiddenFile(file)) continue;               // 过滤 .DS_Store / __MACOSX
    if (file.size > IMPORT_MAX_FILE_SIZE) continue; // 过滤 15MB 以上超大文件
    const name = file.name || '';
    const dot = name.lastIndexOf('.');
    const ext = dot >= 0 ? name.slice(dot + 1).toLowerCase() : '';
    if (!IMPORT_ALLOWED_EXTENSIONS.includes(ext)) continue; // 仅 jpg/jpeg/png/webp
    result.push(file);
  }
  return result;
}

// —— 判断是否为图片文件：优先用 MIME type，缺省时退回后缀名白名单 ——
function isImageFile(file: File): boolean {
  const type = (file.type || '').toLowerCase();
  if (type.startsWith('image/')) return true;

  const name = file.name || '';
  const dot = name.lastIndexOf('.');
  const ext = dot >= 0 ? name.slice(dot + 1).toLowerCase() : '';
  return IMPORT_ALLOWED_EXTENSIONS.includes(ext);
}

// —— 屏幕中央加载进度条 ——
const loadingOverlay = document.getElementById('loading-overlay')!;
const loadingText = document.getElementById('loading-text')!;
const loadingBar = document.getElementById('progress-bar')!;
const cancelImportBtn = document.getElementById(
  'cancel-import-btn'
) as HTMLButtonElement | null;

// —— 导入终止控制：终止按钮通过 runId 让旧任务失效，避免误伤新一轮导入 ——
let importRunId = 0;
let importCancelled = false;

function beginImport(): number {
  importCancelled = false;
  importRunId += 1;
  return importRunId;
}

function cancelImport(): void {
  importCancelled = true;
}

function importAborted(runId: number): boolean {
  return importCancelled || runId !== importRunId;
}

function setCancelButtonVisible(visible: boolean): void {
  cancelImportBtn?.classList.toggle('show', visible);
}

function showLoading(message: string, withCancel = false): void {
  loadingText.textContent = message;
  loadingBar.style.width = '0%';
  loadingOverlay.classList.remove('hidden');
  setCancelButtonVisible(withCancel);
}

function updateLoading(done: number, total: number, message: string): void {
  loadingText.textContent = message;
  // total 为 0 表示“解析中 / 未知总量”，此时只更新文字、不推进进度条
  if (total > 0) {
    const percent = (done / total) * 100;
    loadingBar.style.width = `${Math.min(100, percent).toFixed(1)}%`;
  }
}

function hideLoading(): void {
  loadingOverlay.classList.add('hidden');
  setCancelButtonVisible(false);
}

// —— “终止导入”按钮：读取卡住 / 时间过长时立即退出，绝不让用户干等 ——
cancelImportBtn?.addEventListener('click', () => {
  cancelImport();
  updateLoading(0, 0, '正在终止导入…');
});

// ============================================================
// P4：本地导入（前端把文件字节发给 C# 存入本地缓存 + 按需原图预览）
// ============================================================

// —— 读 File 的 ArrayBuffer 并转成 base64（跨 WebView2 桥接传二进制最稳妥的方式） ——
// 重写为异步 + 分段让出主线程：base64 是 CPU 密集的同步操作，逐段处理并
// await 让出主线程，Loading 动画 / 文字才能实时刷新，浏览器不会假死。
async function arrayBufferToBase64Async(
  buffer: ArrayBuffer,
  shouldAbort: () => boolean
): Promise<string | null> {
  const bytes = new Uint8Array(buffer);
  const chunkSize = 0x8000; // 32KB/段，避免一次展开过多参数
  let binary = '';
  // 每累计处理约 4MB 让出一次主线程
  const yieldThreshold = 4 * 1024 * 1024;
  let processed = 0;

  for (let i = 0; i < bytes.length; i += chunkSize) {
    if (shouldAbort()) return null;
    binary += String.fromCharCode(...bytes.subarray(i, i + chunkSize));
    processed += chunkSize;
    if (processed >= yieldThreshold) {
      processed = 0;
      // 让出主线程，确保进度条 / 文字有机会渲染
      await new Promise((resolve) => setTimeout(resolve, 0));
    }
  }
  return btoa(binary);
}

// —— 逐张加载缓存缩略图为 THREE 纹理（跨域 CORS 由虚拟主机映射的 Allow 模式保证） ——
function loadCacheTexture(url: string): Promise<THREE.Texture> {
  return new Promise((resolve, reject) => {
    const img = new Image();
    img.crossOrigin = 'anonymous';
    img.onload = () => {
      const texture = new THREE.Texture(img);
      texture.colorSpace = THREE.SRGBColorSpace;
      texture.minFilter = THREE.LinearFilter;
      texture.magFilter = THREE.LinearFilter;
      texture.generateMipmaps = false;
      texture.needsUpdate = true;
      resolve(texture);
    };
    img.onerror = () => reject(new Error('缩略图加载失败'));
    img.src = url;
  });
}

async function loadCacheThumbnails(
  relPaths: string[]
): Promise<{ texture: THREE.Texture; index: number }[]> {
  const entries: { texture: THREE.Texture; index: number }[] = [];
  const batchSize = 8;

  for (let i = 0; i < relPaths.length; i++) {
    try {
      const texture = await loadCacheTexture(`${CACHE_HOST}${relPaths[i]}`);
      entries.push({ texture, index: i });
    } catch (err) {
      console.warn('[AeroVerse] 缩略图加载失败，已跳过：', relPaths[i], err);
    }

    if ((i + 1) % batchSize === 0 || i === relPaths.length - 1) {
      updateLoading(i + 1, relPaths.length, `正在加载缩略图 ${i + 1}/${relPaths.length}`);
    }
  }

  return entries;
}

// —— 按读取到的真实宽高比，把缩略图铺进 3D 场景 ——
function buildImportedScene(entries: { texture: THREE.Texture; index: number }[]): void {
  const totalCount = entries.length;

  let maxPhotoWidth = IMPORT_BASE_SIZE;
  for (const entry of entries) {
    const { width, height } = getImageSize(entry.texture.image);
    const size = computePlaneSize(clampAspect(width / height));
    maxPhotoWidth = Math.max(maxPhotoWidth, size.width, size.height);
  }

  const safeGap = maxPhotoWidth * 1.5;
  const dynamicSphereRadius = SPHERE_RADIUS + safeGap;
  const dynamicRingRadius = RING_RADIUS + safeGap;
  const dynamicHelixRadius = HELIX_RADIUS + safeGap;
  const dynamicHelixHeight = HELIX_HEIGHT + maxPhotoWidth * totalCount * 0.3;
  const dynamicTunnelRadius = TUNNEL_RADIUS + safeGap;
  const dynamicTunnelDepth = TUNNEL_DEPTH + maxPhotoWidth * totalCount * 0.3;

  for (const entry of entries) {
    try {
      addImportedPhoto(
        entry.texture,
        entry.index,
        totalCount,
        dynamicSphereRadius,
        dynamicRingRadius,
        dynamicHelixRadius,
        dynamicHelixHeight,
        dynamicTunnelRadius,
        dynamicTunnelDepth
      );

      const photo = photoMeshes[photoMeshes.length - 1];
      photo.userData.isImported = true;
      photo.userData.sourceIndex = entry.index;
    } catch (err) {
      console.warn('[AeroVerse] 单张照片构建失败，已跳过：', err);
    }
  }
}

// —— 点开某张小图时：把索引传给 C#，单独拉取那张原图做高清预览 ——
async function previewOriginal(index: number, originalRel?: string): Promise<void> {
  const bridge = getBridge();
  const overlay = document.getElementById('original-overlay')!;
  const image = document.getElementById('original-image') as HTMLImageElement;

  image.src = '';
  image.alt = '正在读取原图…';
  overlay.classList.remove('hidden');

  try {
    // 手机传上来的照片直接带着 originals/xxx 相对路径，优先用它，不必再查 C# 索引
    const rel = originalRel || (bridge ? await bridge.FetchOriginalAsync(index) : null);
    if (rel) {
      image.src = `${CACHE_HOST}${rel}?_=${Date.now()}`;
      image.alt = '原图预览';
    } else {
      image.alt = '未能读取原图';
    }
  } catch (err) {
    console.warn('[AeroVerse] 按需拉取原图失败：', err);
    image.alt = '未能读取原图';
  }
}

// —— 主流程：把用户选中的文件依次发给 C# 保存 + 生成缩略图，再构建 3D 场景 ——
async function importPhotos(files: File[]): Promise<void> {
  const bridge = getBridge();
  const runId = beginImport();

  // 第一瞬间强制显示全屏 Loading，绝不给用户“无响应 / 空白期”
  showLoading('正在读取文件，请稍候…', true);

  if (!bridge) {
    updateLoading(0, 0, '当前环境不支持本地导入（请从桌面端 AeroVerse 运行）');
    setTimeout(hideLoading, 1500);
    return;
  }

  const accepted = filterPhotoFiles(files);
  if (accepted.length === 0) {
    console.warn('[AeroVerse] 没有可导入的照片（格式/大小/隐藏文件均被拦截）');
    hideLoading();
    return;
  }

  const limited = accepted.slice(0, IMPORT_MAX_PHOTOS);
  const total = limited.length;

  let relPaths: string[] = [];
  let aborted = false;

  try {
    for (let batchStart = 0; batchStart < total; batchStart += IMPORT_BATCH_SIZE) {
      const batch = limited.slice(batchStart, batchStart + IMPORT_BATCH_SIZE);

      for (let j = 0; j < batch.length; j++) {
        if (importAborted(runId)) {
          aborted = true;
          break;
        }

        const file = batch[j];
        const globalIndex = batchStart + j;

        // —— 阶段 1：读取 File 并转 base64（实时反馈 + 分段让出主线程） ——
        updateLoading(
          globalIndex,
          total,
          `正在解析第 ${globalIndex + 1}/${total} 张照片…`
        );
        await new Promise((resolve) => setTimeout(resolve, 0));

        try {
          const buffer = await file.arrayBuffer();
          const base64 = await arrayBufferToBase64Async(buffer, () =>
            importAborted(runId)
          );
          if (base64 === null) {
            aborted = true;
            break;
          }

          // —— 阶段 2：把 base64 交给 C# 保存 + 生成缩略图 ——
          updateLoading(
            globalIndex + 1,
            total,
            `正在生成缩略图 ${globalIndex + 1}/${total}…`
          );
          await new Promise((resolve) => setTimeout(resolve, 0));

          const rel = await bridge.ImportDroppedPhotoAsync(file.name, base64);
          if (rel) {
            relPaths.push(rel);
          }
        } catch (err) {
          console.warn('[AeroVerse] 单张照片处理失败，已跳过：', file.name, err);
        }
      }

      if (aborted) break;

      // 本批处理完再让出主线程，让 UI / GC 喘口气，再进入下一批
      await new Promise((resolve) => setTimeout(resolve, 0));
    }
  } catch (err) {
    console.error('[AeroVerse] 本地导入异常：', err);
    hideLoading();
    return;
  }

  if (aborted || importAborted(runId)) {
    console.warn('[AeroVerse] 导入已终止');
    hideLoading();
    return;
  }

  if (relPaths.length === 0) {
    hideLoading();
    console.warn('[AeroVerse] 没有任何照片导入成功');
    return;
  }

  // 追加模式：新照片已经直接写入 D:\AeroVerse_Cache，和旧照片一起保留在磁盘上。
  // 这里绝不清空旧缓存，而是全量重建 3D 宇宙，让「旧照片 + 新照片」一起显示。
  hideLoading();
  await rebuildPhotoUniverseFromCache();
}

// —— “📁 导入照片”按钮：点击触发一个隐藏的 <input type="file">，弹出标准 Windows 文件选择框 ——
// 只允许选择图片（accept="image/*"），支持多选。选中后交给 importPhotos 生成缩略图并加载进 3D 场景。
const importPhotosBtn = document.getElementById('import-photos-btn');
const fileInput = document.createElement('input');
fileInput.type = 'file';
fileInput.accept = 'image/*';
fileInput.multiple = true;
fileInput.classList.add('hidden');
document.body.appendChild(fileInput);

importPhotosBtn?.addEventListener('click', () => {
  // 清空上次选择，保证连续两次选择同一批文件也能再次触发 change 事件
  fileInput.value = '';
  fileInput.click();
});

fileInput.addEventListener('change', () => {
  const files = fileInput.files ? Array.from(fileInput.files) : [];

  // 先用 MIME type / 后缀名快筛一遍，避免把非图片文件塞给导入管线
  const imageFiles = files.filter(isImageFile);
  if (imageFiles.length === 0) {
    console.warn('[AeroVerse] 没有选择任何图片文件');
    return;
  }

  // importPhotos 内部会立刻显示全屏 Loading，绝不给用户“无响应 / 空白期”
  importPhotos(imageFiles).catch((err) => {
    console.error('[AeroVerse] 本地导入异常：', err);
    hideLoading();
  });
});

// —— 原图预览覆盖层的点击关闭 ——
const originalOverlay = document.getElementById('original-overlay');
const originalImage = document.getElementById('original-image') as HTMLImageElement;
if (originalOverlay) {
  originalOverlay.addEventListener('click', () => {
    originalOverlay.classList.add('hidden');
    originalImage.src = '';
  });
}

// ============================================================
// P5：📱 手机传图（局域网扫码上传）
// ============================================================

function showToast(message: string, duration = 3500): void {
  const toast = document.getElementById('toast');
  if (!toast) return;
  toast.textContent = message;
  toast.classList.add('show');
  window.setTimeout(() => toast.classList.remove('show'), duration);
}

// —— 📥 手机传图「正在接收」悬浮提示 ——
// 与 showToast 不同：它不会被 3.5 秒后自动收起，而是由手机传图流程显式控制，
// 确保 1.5 秒防抖等待期间一整段都能持续显示，并实时更新「已接收 X 张」。
// 使用独立的 #receive-status 悬浮层，绝不阻断 3D 渲染与交互。
function showReceiveStatus(message: string): void {
  const el = document.getElementById('receive-status');
  if (!el) return;
  el.textContent = message;
  el.classList.add('show');
}

function updateReceiveStatus(message: string): void {
  const el = document.getElementById('receive-status');
  if (!el) return;
  el.textContent = message;
}

function hideReceiveStatus(): void {
  const el = document.getElementById('receive-status');
  if (!el) return;
  el.classList.remove('show');
}

// 手机传图完成后：清空场景里的假卡片/旧照片，再从 D:\AeroVerse_Cache 全量重建真实照片宇宙
async function rebuildPhotoUniverseFromCache(): Promise<void> {
  const bridge = getBridge();
  if (!bridge) {
    showToast('请从桌面端 AeroVerse 运行以读取本地缓存');
    return;
  }

  try {
    // 1) 通过 C# 局域网服务读取本地缓存目录里的最新缩略图列表
    const baseUrl = await bridge.GetServerUrlAsync();
    if (!baseUrl) {
      showToast('局域网服务未启动，无法读取照片列表');
      return;
    }

    showLoading('正在读取本地照片缓存…', false);

    // baseUrl 是 http://IP:端口（由 C# GetServerUrlAsync 返回）。
    // 桌面页虽然通过 https://app.local 加载，但 C# 已在 WebView2 加了
    // --allow-running-insecure-content 允许混合内容，所以这里 http 请求不会被拦截。
    const resp = await fetch(`${baseUrl}/list`, { cache: 'no-store' });
    if (!resp.ok) throw new Error(`HTTP ${resp.status}`);

    const data = await resp.json();
    const photos: { thumb: string; original: string }[] = Array.isArray(data?.photos)
      ? data.photos
      : [];

    // 2) 只渲染前 RENDER_MAX 张，防止显存/内存爆炸
    const records = photos
      .filter((p) => p && typeof p.thumb === 'string' && p.thumb.length > 0)
      .slice(0, RENDER_MAX);

    if (records.length === 0) {
      hideLoading();
      showToast('本地缓存里还没有照片');
      return;
    }

    // 3) 确认拿到新数据后再清理，避免清空之后无图可建（geometry/material/texture 全部 dispose）
    disposeAllPhotos();

    const relPaths = records.map((p) => p.thumb);
    const entries = await loadCacheThumbnails(relPaths);
    if (entries.length === 0) {
      hideLoading();
      return;
    }

    updateLoading(entries.length, entries.length, '正在重建 3D 宇宙…');
    await new Promise((resolve) => setTimeout(resolve, 0));

    // 4) 重新生成真实照片卡片
    buildImportedScene(entries);

    // 把原图相对路径写回每张卡片，点击后可高清预览
    for (const entry of entries) {
      const record = records[entry.index];
      const photo = photoMeshes[entry.index];
      if (photo && record) {
        photo.userData.originalRel = record.original || '';
      }
    }

    // 5) 按当前布局（球体/圆环/螺旋/散落）重新排列
    applyLayout(currentLayout);
    hideLoading();
  } catch (err) {
    hideLoading();
    console.warn('[AeroVerse] 重建照片宇宙失败：', err);
  }
}

function showQrModal(url: string, fellBack: boolean): void {
  const overlay = document.getElementById('qr-overlay');
  const box = document.getElementById('qr-code');
  const urlText = document.getElementById('qr-url');
  const hint = document.getElementById('qr-fallback-hint');
  if (!overlay || !box || !urlText || !hint) return;

  urlText.textContent = url;
  hint.classList.toggle('show', fellBack);
  box.innerHTML = '';

  const QR = window.QRCode;
  if (typeof QR !== 'undefined') {
    new QR(box, { text: url, width: 220, height: 220, colorDark: '#111111', colorLight: '#ffffff' });
  } else {
    box.textContent = '二维码库加载失败，请直接输入上面的网址';
  }

  overlay.classList.remove('hidden');
}

// —— 「📱 手机传图」按钮：问 C# 要局域网地址，弹二维码 ——
const phoneUploadBtn = document.getElementById('phone-upload-btn');
phoneUploadBtn?.addEventListener('click', async () => {
  const bridge = getBridge();
  if (!bridge) {
    showToast('请从桌面端 AeroVerse 运行');
    return;
  }
  try {
    const url = await bridge.GetServerUrlAsync();
    const fellBack = await bridge.GetServerFellBackAsync();
    if (!url) {
      showToast('局域网服务启动失败，请检查端口占用');
      return;
    }
    showQrModal(url, fellBack);
  } catch (err) {
    console.warn('[AeroVerse] 获取局域网地址失败：', err);
    showToast('获取局域网地址失败');
  }
});

// —— 关闭二维码弹窗（抽取复用：关闭按钮 / 遮罩空白 / Esc 键共用） ——
function closeQrModal(): void {
  document.getElementById('qr-overlay')?.classList.add('hidden');
}

document.getElementById('qr-close-btn')?.addEventListener('click', closeQrModal);

// 点「遮罩层空白处」才关闭：卡片内部点击不会误关，也绝不穿透到底层 3D 场景
document.getElementById('qr-overlay')?.addEventListener('click', (e) => {
  if (e.target === e.currentTarget) closeQrModal();
});

// 桌面端习惯：按 Esc 也能关闭二维码弹窗（纯 UI 逻辑，不动 3D 渲染与网络）
window.addEventListener('keydown', (e) => {
  if (e.key !== 'Escape') return;
  const overlay = document.getElementById('qr-overlay');
  if (overlay && !overlay.classList.contains('hidden')) closeQrModal();
});

// —— 手机传图「防抖合并」状态 ——
// 说明：C# 每传一张图都会 PostWebMessageAsJson 一条 photo-uploaded，
// 100 张瞬间到齐时会触发 100 次消息。这里绝不在每条消息里立刻重建场景，
// 而是用「累计计数 + 1.5 秒防抖定时器」把这一整波照片合并成一次刷新。
let pendingPhotoCount = 0;          // 待处理的新照片数量（定时器到期前持续累加）
let debounceTimer: number | null = null; // 防抖定时器句柄

// —— 接收 C# 通过 PostWebMessageAsJson 推来的「新照片」通知 ——
window.chrome?.webview?.addEventListener('message', (event: MessageEvent) => {
  try {
    const msg =
      typeof event.data === 'string' ? JSON.parse(event.data) : event.data;
    if (!msg || msg.type !== 'photo-uploaded') return;

    // 1) 只累计，绝不立即重建场景；但第一条消息就立刻亮起「正在接收」提示，
    //    避免电脑端在 1.5 秒静默期里一片空白，让用户误以为软件卡死。
    pendingPhotoCount += 1;

    if (pendingPhotoCount === 1) {
      showReceiveStatus('📥 正在接收手机照片，请稍候…');
    } else {
      updateReceiveStatus(`📥 正在接收手机照片… 已接收 ${pendingPhotoCount} 张`);
    }

    // 2) 清掉上一个还没有到期的定时器，重新开始 1.5 秒倒计时
    if (debounceTimer !== null) {
      window.clearTimeout(debounceTimer);
      debounceTimer = null;
    }

    debounceTimer = window.setTimeout(() => {
      debounceTimer = null;

      // 3) 1.5 秒内没有再收到新照片，说明这波照片全传完了，统一刷新一次
      const count = pendingPhotoCount;
      pendingPhotoCount = 0;

      // 接收完成：把提示换成「正在更新」，等重建结束后再隐藏
      updateReceiveStatus(`✅ 接收完毕（${count} 张），正在更新 3D 宇宙…`);
      void rebuildPhotoUniverseFromCache().finally(() => hideReceiveStatus());
    }, 1500);
  } catch (err) {
    console.warn('[AeroVerse] 处理手机照片通知失败：', err);
  }
});

// —— 「🗑️ 清空所有照片」确认弹窗（赛博朋克流光卡片，与手机传图同款） ——
// 把原生 window.confirm 换成自制流光弹窗，返回 Promise<boolean> 表示用户是否确认。
function showClearModal(): Promise<boolean> {
  return new Promise((resolve) => {
    const overlay = document.getElementById('clear-overlay');
    const confirmBtn = document.getElementById(
      'clear-confirm-btn'
    ) as HTMLButtonElement | null;
    const cancelBtn = document.getElementById(
      'clear-cancel-btn'
    ) as HTMLButtonElement | null;
    if (!overlay || !confirmBtn || !cancelBtn) {
      resolve(false);
      return;
    }

    const finish = (result: boolean) => {
      overlay.classList.add('hidden');
      // 解绑，避免下次打开时重复触发
      confirmBtn.onclick = null;
      cancelBtn.onclick = null;
      overlay.onclick = null;
      resolve(result);
    };

    confirmBtn.onclick = () => finish(true);
    cancelBtn.onclick = () => finish(false);
    // 点遮罩空白处 = 取消，且不穿透到底层 3D 场景
    overlay.onclick = (e) => {
      if (e.target === e.currentTarget) finish(false);
    };

    overlay.classList.remove('hidden');
  });
}

const clearPhotosBtn = document.getElementById('clear-photos-btn');
clearPhotosBtn?.addEventListener('click', async () => {
  const confirmed = await showClearModal();
  if (!confirmed) return;

  const photoManager = getPhotoManager();
  if (!photoManager) {
    showToast('请从桌面端 AeroVerse 运行');
    return;
  }

  try {
    const ok = await photoManager.ClearAllPhotosAsync();
    if (!ok) {
      showToast('清空失败，请稍后重试');
      return;
    }

    // 磁盘已清空，现在清空 3D 场景并恢复成初始假卡片状态
    disposeAllPhotos();
    buildPlaceholderPhotos();
    applyLayout('scatter');
    showToast('已清空所有照片');
  } catch (err) {
    console.warn('[AeroVerse] 清空照片失败：', err);
    showToast('清空照片失败');
  }
});

// 桌面端习惯：按 Esc 也能关闭清空确认弹窗（等同点「取消」）
window.addEventListener('keydown', (e) => {
  if (e.key !== 'Escape') return;
  const overlay = document.getElementById('clear-overlay');
  if (overlay && !overlay.classList.contains('hidden')) {
    (document.getElementById('clear-cancel-btn') as HTMLButtonElement | null)?.click();
  }
});

// —— 启动时自动加载上次缓存的照片（持久化缓存的核心入口） ——
void rebuildPhotoUniverseFromCache();

// ============================================================
// 沉浸式自动隐藏控制栏
// 默认隐藏；鼠标贴到屏幕底部 60px 内滑出；离开面板 0.8 秒后自动沉下。
// 隐藏态有 pointer-events: none，绝不阻挡对 3D 场景的鼠标拖拽。
// ============================================================
const controlPanel = document.getElementById('control-panel');
const PANEL_HOVER_ZONE = 60;   // 屏幕底部触发显示的 60px 范围
const PANEL_HIDE_DELAY = 800;  // 离开面板后的自动隐藏延时（毫秒）
let hidePanelTimer: number | null = null; // 隐藏定时器句柄

function showControlPanel(): void {
  controlPanel?.classList.remove('hidden-panel');
}

function clearHidePanelTimer(): void {
  if (hidePanelTimer !== null) {
    window.clearTimeout(hidePanelTimer);
    hidePanelTimer = null;
  }
}

function scheduleHidePanel(): void {
  clearHidePanelTimer();
  hidePanelTimer = window.setTimeout(() => {
    hidePanelTimer = null;
    controlPanel?.classList.add('hidden-panel');
  }, PANEL_HIDE_DELAY);
}

// 1) 初始加载：默认把面板藏起来
controlPanel?.classList.add('hidden-panel');

// 2) 全局 mousemove：单一入口统一判断「显示 / 保持 / 隐藏」
window.addEventListener('mousemove', (e: MouseEvent) => {
  // 按住鼠标拖拽（如旋转/平移 3D 场景）时不响应自动弹出，避免拖到屏幕底部误触发操作栏
  if (e.buttons !== 0) return;

  const inBottomZone = e.clientY > window.innerHeight - PANEL_HOVER_ZONE;

  if (inBottomZone) {
    // 鼠标贴到屏幕最底部 60px 内：立即滑出
    showControlPanel();
    clearHidePanelTimer();
    return;
  }

  // 不在底部区域时：判断鼠标是否还停留在控制栏内部
  const overPanel = controlPanel !== null && controlPanel.contains(e.target as Node);

  if (overPanel) {
    // 鼠标在控制栏内部移动：清除隐藏定时器，避免面板突然消失
    clearHidePanelTimer();
  } else {
    // 鼠标已离开面板且不在底部区域：启动 2 秒隐藏定时器
    scheduleHidePanel();
  }
});

// ============================================================
// 参数面板自动隐藏（右侧边缘滑出）
// 与底部控制栏同理：默认隐藏；鼠标贴近屏幕右边缘 60px 内滑出；
// 移开后延迟 2 秒自动滑回。隐藏态 pointer-events:none，绝不阻挡 3D 交互。
// ============================================================
const paramPanel = document.getElementById('param-panel');
const PARAM_HOVER_ZONE = 60;   // 屏幕右边缘触发显示的 60px 范围
const PARAM_HIDE_DELAY = 2000; // 离开面板后的自动隐藏延时（毫秒）
let hideParamTimer: number | null = null;

function showParamPanel(): void {
  paramPanel?.classList.remove('hidden-panel');
}

function clearHideParamTimer(): void {
  if (hideParamTimer !== null) {
    window.clearTimeout(hideParamTimer);
    hideParamTimer = null;
  }
}

function scheduleHideParamPanel(): void {
  clearHideParamTimer();
  hideParamTimer = window.setTimeout(() => {
    hideParamTimer = null;
    paramPanel?.classList.add('hidden-panel');
  }, PARAM_HIDE_DELAY);
}

// 1) 初始加载：默认把参数面板藏起来
paramPanel?.classList.add('hidden-panel');

// 2) 全局 mousemove：单一入口统一判断「显示 / 保持 / 隐藏」
window.addEventListener('mousemove', (e: MouseEvent) => {
  // 按住鼠标拖拽（如拖拽滑块）时不响应自动弹出/隐藏，避免干扰操作
  if (e.buttons !== 0) return;

  const inRightZone = e.clientX > window.innerWidth - PARAM_HOVER_ZONE;

  if (inRightZone) {
    // 鼠标贴到屏幕最右边缘 60px 内：立即滑出
    showParamPanel();
    clearHideParamTimer();
    return;
  }

  // 不在右边缘区域时：判断鼠标是否还停留在参数面板内部
  const overParamPanel = paramPanel !== null && paramPanel.contains(e.target as Node);

  if (overParamPanel) {
    // 鼠标在参数面板内部移动：清除隐藏定时器，避免面板突然消失
    clearHideParamTimer();
  } else {
    // 鼠标已离开面板且不在右边缘区域：启动 2 秒隐藏定时器
    scheduleHideParamPanel();
  }
});