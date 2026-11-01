# 交接说明：南大地标开屏加载动画

开屏加载动画已经整套做好，包括流星、扇面展开 / 收合和四幅轮播，**直接调用就行，不要自己重做，也不要拉伸或重画建筑线条**。

## 效果

四座建筑轮流播放，顺序是南大星 → 北大楼 → 杜厦图书馆 → 苏州校区，然后循环。每座一轮约 4.1 秒。流星和建筑线条是同一股流，中间没有断开：

1. **分流**：流星从左侧沿建筑底边飞进来，到左下角时各股细线沿平滑弧线拐上去，分别流进扇面最先画的几根线。亮头就是笔尖，把线一路"拖"出来；
2. 扇面展开：线条一根根被"连"出来，从左下经过顶部扫到右下；
3. 完整图案停留约 0.85 s；
4. 扇面收合：同样从左下角开始，把线条一根根收回；
5. **汇入**：右下角最后被收掉的几根线上，亮头骑在擦除的位置往下走，再沿弧线落回底边，汇成一束向右飞出屏幕。这时下一座建筑的流星已经从左侧沿同一条底边进来了。

流星是 4 根细金线组成的一小束：头部是小亮点，拖尾细而渐隐，没有粗光柱。

## 文件位置

| 用途 | 路径 |
|---|---|
| 动效代码（单文件 ES 模块，没有依赖） | `splash/nju-splash.js` |
| 线稿 | `svg/nju-nandaxing.svg`、`svg/nju-beidalou.svg`、`svg/nju-duxia.svg`、`svg/nju-suzhou.svg` |
| 效果参考：一整圈 | `splash/previews/loader-loop.mp4` |
| 交互试播：双击打开，点"加载动画（四幅轮播）"，再点"停止加载" | `splash/demo.html` |
| 全部 API | `README.md` 的"开屏动画"一节 |

## 接入

```js
import { createLoader } from './splash/nju-splash.js';
import nandaxing from './svg/nju-nandaxing.svg?raw';   // 以字符串形式导入线稿（Vite 用 ?raw，其他打包工具用对应的 raw 导入）
import beidalou from './svg/nju-beidalou.svg?raw';
import duxia from './svg/nju-duxia.svg?raw';
import suzhou from './svg/nju-suzhou.svg?raw';

// splashEl：开屏容器（例如铺满窗口的 div），加载器会填满它
const loader = createLoader(splashEl, { svgs: [nandaxing, beidalou, duxia, suzhou] }).start();

await appReady;            // 应用就绪
await loader.stop();       // 等当前这一轮播完、流星飞出后才结束（最多约 4.5 s，不会中途掐断）
loader.destroy();          // 移除加载器添加的全部元素
splashEl.remove();
```

- 需要立刻结束（比如出错）时，直接调用 `loader.destroy()`。
- 可选参数：
  - `color`：线条和流星的颜色，默认金色 `#A8834A`，南大紫用 `#6A005E`；
  - `width`：线稿区域宽度，默认 `min(72%, 760px)`；
  - `aspect`：宽高比，默认 2.2；
  - `startIndex`：从第几座开始；
  - `timing`：覆盖各段时长（见源码里的 `LOADER`）。
- 系统开启"减少动态效果"时，会自动改成四幅静态线稿依次淡入淡出，没有流星。
- 加载器会给插入的线稿 id 加上唯一后缀，所以页面别处同时放着同一幅线稿也不会冲突。

## 不要做

- 不要拉伸、变形或重画建筑线条，也不要改 SVG 里的 path 和渐变。
- 不要用 CSS 覆盖加载器内部元素的 `stroke`、`stroke-dasharray`、`stroke-dashoffset`、`opacity`、`transform`。
- 不要自己再画一套流星或扇面动画，加载器里已经包含了；流星和线条的衔接靠读取扇面动画本身，自己另画的流星没法对齐。
- 播放期间，模块会临时插入带 `[data-splash-temp]` 标记的元素，结束后自动清理。不要依赖它们，也不要手动删除。

## 只想要单幅、不轮播的开屏

见 `README.md`：`animateIn(svg, 'fan')` 展扇、`animateOut(svg, 'fanOut')` 收扇，`fanAnchors(svg)` 返回起笔点和收尾点，用来自己衔接别的动画。
