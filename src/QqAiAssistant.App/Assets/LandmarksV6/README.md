# 南京大学地标线稿 · 束线风格

> 接入开屏的扇面开合动画，请先看 `HANDOFF-CODEX.md`。

南大 QQ AI 学业助手的装饰性设计素材，共 4 幅：南大星、北大楼、杜厦图书馆、苏州校区。
风格是金色细线成束：轮廓由多条平行细线汇聚、展开，竖向线条往下渐隐。背景透明，文件里没有文字、位图、滤镜或 CSS。

![preview](preview.png)

## 目录

| 路径 | 用途 |
|---|---|
| `svg/` | **代码里用这一套（推荐）**。线条和渐变都用 `currentColor`，根节点写了 `color="#A8834A"`，所以默认是金色，内联后可以用 CSS 换色 |
| `svg-static/` | 颜色写死为 `#A8834A`，给 Figma、Illustrator 等设计软件用 |
| `png/` | 透明底 @2x 位图，只在不能用 SVG 的地方兜底 |
| `manifest.json` | 每幅的名称、文件路径、viewBox、宽高比、id 前缀 |
| `preview.png` | 总览图，上一行是默认金色，下一行是 CSS 换成南大紫 `#6A005E` 的效果 |

## 素材

| id | 名称 | 文件 | viewBox | 宽高比 | id 前缀 |
|---|---|---|---|---|---|
| nandaxing | 南大星（含后方建筑） | `svg/nju-nandaxing.svg` | `129 43 634 532` | 1.19 | `ndxb4-` |
| beidalou | 北大楼 | `svg/nju-beidalou.svg` | `72 128 656 321` | 2.04 | `bdlb1-` |
| duxia | 杜厦图书馆 | `svg/nju-duxia.svg` | `79 179 645 236` | 2.73 | `dxlb4-` |
| suzhou | 苏州校区 | `svg/nju-suzhou.svg` | `70 169 660 261` | 2.53 | `szcb1-` |

viewBox 已经裁到可见内容外留 8 个单位，可以直接按宽高比排版。

## 用法

**1. 当图片用，不需要换色**

```html
<img src="assets/landmarks/svg/nju-duxia.svg" alt="" aria-hidden="true" class="landmark" />
```

这样显示的是金色。`<img>` 和 `background-image` 里的 SVG 不受页面 CSS 影响，没法改色。

**2. 内联 SVG，需要跟主题换色**

把文件内容内联进页面，比如 Vite 里用 `?raw` 或 `vite-plugin-svgr`，再在 `<svg>` 元素本身上设置 `color`：

```css
/* 必须选中 svg 元素本身：根节点的 color="#A8834A" 属性优先级高于从父元素继承的颜色 */
.landmark svg { color: #6A005E; }          /* 南大紫 */
[data-theme="dark"] .landmark svg { color: #C9A86A; }
```

只在外层 `div` 上设 `color` 不会生效。

**3. 同一页面重复内联同一幅时要注意 id**

每个文件里的渐变都用 `id` 加 `url(#...)` 引用。四幅之间的前缀互不相同，可以同时出现在同一个页面。
但如果**同一幅在同一个页面内联两次**，`url(#...)` 会指向第一份的定义。结果是第二份换色无效；第一份被隐藏（`display:none`）时，第二份的渐变也可能消失。
解决办法二选一：

- 重复出现的地方改用 `<img>`；
- 内联时给每个实例的 id 换成唯一前缀，比如 React 里用 `useId()` 生成后缀，替换掉文件里所有的 `ndxb4-` 和对应的 `url(#ndxb4-`。

## 使用建议

- **尺寸**：线条是发丝线，显示宽度建议 ≥ 240px，最好 320–720px。宽度小于 160px 时线条会发虚，不适合做 favicon 或小图标。
- **背景**：适合放在白色、米白（如 `#F3EEE6`）等浅色背景上。深色背景用亮一些的金色，比如 `#C9A86A`。
- **适合的位置**：页头或侧边栏底部的装饰、空状态插画、加载页、关于页、登录页背景。图形底部本来就向下渐隐，可以直接贴住内容区的上沿或下沿。
- **不要做的事**：
  - 不要拉伸变形，保持宽高比（`preserveAspectRatio` 用默认值即可）；
  - 不要用 CSS 统一覆盖内部元素的 `stroke`、`fill`、`stroke-width`，那样会破坏渐变和渐隐；
  - 不要给图形加 `fill`。
- **可访问性**：纯装饰时加 `aria-hidden="true"`，`alt` 留空。每个文件里有 `<title>`，如果作为有意义的图片使用可以保留。

## 新增同风格素材时请保持

- 单一颜色，深浅只靠透明度（`stroke-opacity`、`stop-opacity`）变化；
- 渐隐用 `gradientUnits="userSpaceOnUse"` 的纵向 `linearGradient`，从不透明过渡到透明；
- 线宽在 800 宽的画布上为 0.5–1.6；
- 所有 id 加上本文件独有的前缀。

## 开屏动画（`splash/`）

| 路径 | 用途 |
|---|---|
| `splash/nju-splash.js` | 单文件 ES 模块，没有依赖，基于浏览器原生 Web Animations API，四幅图通用 |
| `splash/demo.html` | 双击就能打开试播，可以选建筑、出现方式、消失方式，也可以切换南大紫 |
| `splash/previews/*.mp4` | 加载动画一整圈 `loader-loop.mp4`；另有 9 段单项预览，每段同时播放四幅图；另有两段完整开屏：`seq-draw-erase.mp4`（勾勒出现 → 停留 → 擦除消失）和 `seq-fan-fanOut.mp4`（展扇 → 停留 → 收扇） |

| 类型 | 名称 | 中文 | 时长 | 效果 |
|---|---|---|---|---|
| 出现 | `draw` | 勾勒 | 2.2 s | 每根线像笔尖一样从上端落笔、向下流入渐隐处，同一束线依次展开，最后底色浮现 |
| 出现 | `fan` | 展扇 | 2.6 s | 像折扇打开的顺序：从左下角开始，经过顶部到右下角，一根根线依次被笔尖"连"出来，同一束线一根接一根，像无数条线留下的轨迹；左侧的线向上画、右侧的线向下画。每个笔尖带一段由浓到淡的彗尾，没有生硬的切口；线条本身不移动，底色在线条画完后才浮现 |
| 出现 | `converge` | 汇聚 | 2.0 s | 线条从两侧略微张开的位置渐显，向中轴收拢归位，中间的先到、外侧的后到 |
| 出现 | `rise` | 升起 | 2.0 s | 建筑像从静水或薄雾中浮出，自下而上逐层淡入并轻轻上浮，塔尖或屋脊最后到位 |
| 消失 | `erase` | 擦除 | 1.2 s | **默认**。勾勒的倒放，先进先出：按勾勒落笔的顺序和方向，从上往下把线擦掉，底色随擦除前沿淡去；第一帧和静态图完全一致，没有跳变 |
| 消失 | `fanOut` | 收扇 | 1.5 s | 和展扇配对，先进先出：同样从左下角开始，按展扇的顺序把轨迹一根根收回，被擦去的一端拖着一段渐淡的余迹，最后在右下角消失；第一帧和静态图完全一致，没有跳变 |
| 消失 | `undraw` | 收笔 | 0.9 s | 底色先隐去，线条从底部开始依次缩回到各自的最高点，整幅画被"卷"进塔尖 |
| 消失 | `disperse` | 飘散 | 0.8 s | 线束从中轴向两侧散开、微微上浮并淡去，中轴上的线条最后消失 |
| 消失 | `zoom` | 穿越 | 0.7 s | 整幅图向观者放大约 1.4 倍，后半程迅速淡出，像一步走进建筑 |

任意一种出现都可以配任意一种消失，四幅图通用。推荐两套组合：**勾勒 + 擦除**（从上往下画出、从上往下擦掉）和 **展扇 + 收扇**（从左下角扇形展开、扫向右下角消失）。

### 用法

```js
import { animateIn, animateOut, IN_NAMES, OUT_NAMES } from './splash/nju-splash.js';

// 开屏层里必须是"内联"的 SVG，也就是 svg/ 目录里文件的内容；<img> 里的 SVG 脚本操作不了
const svg = splashEl.querySelector('svg');

const intro = animateIn(svg, 'draw');             // 立即开始播放
await Promise.all([intro.finished, appReady]);    // 等出现播完，同时等应用就绪
await animateOut(svg, 'erase').finished;          // 1.2 s 后开屏层已经空白
splashEl.remove();
```

- `animateIn(svg, name = 'draw', opts)`、`animateOut(svg, name = 'erase', opts)` 都返回 `{ animations, duration, finished }`。`duration` 的单位是毫秒；`finished` 是一个 Promise，正常播完或被打断都会结束，**不会 reject**。
- `opts.speed`：倍速，比如 `2` 表示两倍快。应用启动很快时可以用它缩短出现动画。
- 想随机挑一种，从 `IN_NAMES` / `OUT_NAMES` 里选。
- `fanAnchors(svg)`：返回展扇 / 收扇的起笔点 `start`、收尾点 `end` 和扇轴 `pivot`（视口像素坐标），以及两段的时长，方便和你自己的入场 / 出场动画（比如细线流入、流出）衔接。详见 `HANDOFF-CODEX.md`。
- 出现还没播完就调用 `animateOut`，会自动停掉正在播的出现，直接开始消失。
- 系统开启"减少动态效果"（`prefers-reduced-motion`）时，会自动改成 0.3 s 淡入和 0.25 s 淡出。
- 出现播完后，模块会自动清掉动画状态，画面和静态 SVG 逐像素一致。如果想保留动画对象，传 `opts.keepAnimations = true`。
- 模块会把画面内容包进一个 `<g data-splash-root>`，不影响显示。展扇和收扇播放期间，会临时给每根线加几条半透明副本来做彗尾（带 `data-splash-temp` 标记），播完自动移除。

### 加载动画（四幅轮播 + 流星）`createLoader`

四座建筑轮流播放，每座一轮约 4.1 秒，无限循环，直到调用 `stop()`。流星和建筑线条是**同一股流**，中间没有断开：

1. **分流**：流星（4 根细金线成束，头部是小亮点，拖尾细而渐隐）从左侧沿建筑底边飞进来。到左下角时，各股细线沿平滑弧线拐上去，分别流进扇面最先画的几根线。流星的亮头就是画线的笔尖，一路把线"拖"出来，到线条尽头再融进线里。
2. 扇面接着从左下展开到右下。
3. 完整图案停留约 0.85 s。
4. 收扇：同样从左下角开始清除。
5. **汇入**：右下角最后被清除的几根线上，各有一个亮头骑在擦除的位置往下走，把线"吸"走，再沿弧线落回底边，汇成一束向右飞出屏幕。这时下一座建筑的流星已经从左侧沿同一条底边飞进来。

流星直接读取扇面动画里那几根线的实际绘制进度，所以亮头始终和笔尖、擦除位置重合。流星本身画在线稿内部，播完自动清理。

```js
import { createLoader } from './splash/nju-splash.js';
import nandaxing from './svg/nju-nandaxing.svg?raw';   // 以字符串形式导入线稿（Vite 的 ?raw；其他打包工具用对应的 raw 导入方式）
import beidalou from './svg/nju-beidalou.svg?raw';
import duxia from './svg/nju-duxia.svg?raw';
import suzhou from './svg/nju-suzhou.svg?raw';

const loader = createLoader(splashEl, { svgs: [nandaxing, beidalou, duxia, suzhou] }).start();
await appReady;
await loader.stop();     // 等当前这一轮播完、流星飞出后才结束（最多约 4 s）
loader.destroy();        // 移除加载器添加的所有元素
splashEl.remove();
```

- `splashEl` 是开屏容器，加载器会填满它：线稿在容器中间、按底边对齐，流星在一层覆盖整个容器的 SVG 上飞行。
- 选项：
  - `color`：线条和流星的颜色，默认 `#A8834A`；
  - `headColor`：流星亮头的颜色；
  - `width`：线稿区域宽度，默认 `min(72%, 760px)`；
  - `aspect`：线稿区域宽高比，默认 2.2；
  - `startIndex`：从第几座开始；
  - `timing`：覆盖各段时长，见源码里的 `LOADER`。
- 插入线稿时，加载器会给每幅图的 id 加上唯一后缀，所以页面别处同时放着同一幅线稿也不会冲突。
- 系统开启"减少动态效果"时，改成四幅静态线稿依次淡入淡出，没有流星。
- 预览视频：`splash/previews/loader-loop.mp4`（一整圈）；`demo.html` 里点"加载动画（四幅轮播）"可以试播。

### 注意

- 开屏页里同一幅图只放一份，原因见上文 id 那一节。
- 开屏图的显示宽度建议 ≥ 480px。发丝线在大尺寸下更好看；尺寸很小时，动画开始的第一帧会有极细微的抗锯齿变化。
- 换色方法和静态图一样，在 `<svg>` 上设置 CSS `color`。
- 已在 Chromium（Electron 内核）里测试过：4 幅图 × 4 种出现 × 5 种消失共 80 种组合，全部能完整播放，消失后画面为空，没有报错。
