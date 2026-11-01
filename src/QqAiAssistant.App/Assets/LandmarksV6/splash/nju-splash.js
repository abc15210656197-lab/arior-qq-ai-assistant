// NJU landmark splash animations — core.
// Works on an INLINE <svg> from the nju-landmark-lines kit (every drawable is a <path>).
//
//   import { animateIn, animateOut } from './nju-splash.js'
//   const run = animateIn(svgEl, 'draw')      // { animations, duration, finished }
//   await run.finished
//   ...app ready...
//   await animateOut(svgEl, 'erase').finished
//
// entrances: draw 勾勒 · fan 展扇 · converge 汇聚 · rise 升起
// exits:     erase 擦除 (draw played back first-in-first-out) · fanOut 收扇 · undraw 收笔 · disperse 飘散 · zoom 穿越
// opts: { speed = 1 (2 = twice as fast), keepAnimations = false, ignoreReducedMotion = false }
//
// Every effect is built ONLY from Element.animate() calls created synchronously, with all
// sequencing expressed through `delay`. That keeps them seekable (the preview recorder pauses
// document.getAnimations() and steps currentTime) and lets callers pause/cancel them.
// ---- entrance effects ------------------------------------------------------------
const IN = (() => {
  // NJU landmark splash — ENTRANCE effects (animate the line drawing IN).
  //
  // Each export is an effect `(ctx, opts) => Animation[]` used by nju-splash.js:
  //   animateIn(svg, 'draw' | 'converge' | 'rise', { speed })
  // plus `fan` (展扇, an entrance) and the exits `erase` (擦除) and `fanOut` (收扇), which reuse the
  // pen strokes of draw; the core lists the exits with the other exits.
  // ctx comes from prepare() in nju-splash.js. opts.speed (default 1) divides every duration and
  // delay. Everything is built from el.animate(..., { fill: 'both' }) calls created synchronously,
  // sequenced only with `delay`, with no randomness (index hashes give variety), so a recorder can
  // pause + seek and every run is identical. Staggers are normalised to the drawing (by position,
  // never by path count) and each timeline is rescaled to a fixed total, so all four drawings take
  // the same time. The end values of every effect are the untouched static drawing: each path back
  // at its own opacity attribute (item.op), dash covering the whole path, identity transform. The
  // inline styles an effect leaves behind are end-state compatible too, so cancelling the
  // animations after `finished` changes nothing visible.
  //
  //  1. draw      勾勒   2200 ms
  //     Every strand draws itself like a pen stroke (stroke-dasharray / stroke-dashoffset only).
  //     The pen always starts at the strand's upper end and runs down into its fade: a path whose
  //     upper end is its last point is drawn in reverse; a U shape or a closed loop starting at its
  //     top is drawn from both ends at once; an arch whose ends hang down grows from its crown both
  //     ways (from both crowns when it has two symmetric ones); a horizontal line grows outward from
  //     the drawing's axis. Strokes are staggered top -> bottom with a slight centre-outward lean;
  //     strands of one bundle (same start point, same side) follow each other 15-42 ms apart, so a
  //     bundle unfurls strand by strand instead of appearing as one thick line, and mirrored fans
  //     sharing an apex unfurl symmetrically. Tint fills fade in over the last 30 %.
  //     Note: the tint fade animates fill-opacity (a plain paint property like the dash ones) rather
  //     than opacity — see "Rendering" below; this keeps the held end state pixel-identical.
  //
  //  2. converge  汇聚   2000 ms
  //     Strands start transparent, stretched horizontally about the drawing's vertical axis by
  //     8.5-12 % (so each strand's centre is pushed outward in proportion to its distance from the
  //     axis — up to ~6 % of the width at the edges — and fans of strands start splayed; the lead
  //     strand of a bundle splays most) and lifted 1.6-2.8 % of the height; they glide into place
  //     while fading up to their own opacity. Centre strands arrive first, outer ones last, inner
  //     strands of a bundle before its lead strand — the bundle-converging motif of the line style.
  //     Tint fills fade in last (final 32 %).
  //
  //  3. rise      升起   2000 ms
  //     The drawing surfaces as if out of still water / mist: every element fades in while drifting
  //     up 3.2-4.4 % of the height, staggered from the bottom of the picture to the top (by each
  //     element's top edge), so the topmost element (spire tip, finial, roof ridge) lands last; tints
  //     trail their strokes slightly. The whole picture also settles up a further 1.2 % over the full
  //     duration for one continuous upward breath.
  //
  // Axis: the x of the drawing's single highest feature (spire tip, finial) when that feature is
  // narrow and near the middle, otherwise the viewBox centre.
  //
  // Rendering: in Chrome, an SVG element with an opacity or transform animation in effect (even a
  // finished one held by fill:'both') is rastered in its own compositing layer, which antialiases the
  // faint hairlines slightly differently from the static drawing. draw avoids that entirely; converge
  // and rise move and fade, so they cannot — their animated end VALUES equal the static drawing
  // (commitStyles + cancel gives 0 changed pixels), and cancelling them after `finished` (as reset()
  // in animateOut does anyway) restores the exact static rasterisation.

  const STD = 'cubic-bezier(.4,0,.2,1)';
  const GLIDE = 'cubic-bezier(.22,1,.36,1)';
  const PEN_P = [0.3, 0.1, 0.3, 1];
  const PEN = `cubic-bezier(${PEN_P.join(',')})`;
  const MIST = 'cubic-bezier(.33,0,.25,1)';
  const FADE = 'cubic-bezier(.3,0,.35,1)';

  // cubic-bezier timing function evaluated in JS (used to bake the pen easing into keyframes)
  function bezier([x1, y1, x2, y2]) {
    const cx = 3 * x1, bx = 3 * (x2 - x1) - cx, ax = 1 - cx - bx;
    const cy = 3 * y1, by = 3 * (y2 - y1) - cy, ay = 1 - cy - by;
    const X = t => ((ax * t + bx) * t + cx) * t, Y = t => ((ay * t + by) * t + cy) * t;
    return u => {
      if (u <= 0) return 0;
      if (u >= 1) return 1;
      let lo = 0, hi = 1, t = u;
      for (let i = 0; i < 40; i++) { if (X(t) < u) lo = t; else hi = t; t = (lo + hi) / 2; }
      return Y(t);
    };
  }
  const penCurve = bezier(PEN_P);

  // deterministic 0..1 hash of an index (replaces Math.random)
  const hash = (i, s = 0) => {
    const x = Math.sin(i * 127.1 + s * 311.7 + 0.5) * 43758.5453;
    return x - Math.floor(x);
  };

  // --- path sampling (cached per element: geometry never changes) ---------------------------------
  const SAMPLES = new WeakMap();
  function samplesOf(t, box) {
    const d = t.el.getAttribute('d');
    let s = SAMPLES.get(t.el);
    if (s && s.d === d) return s;
    const n = Math.max(12, Math.min(90, Math.ceil(t.len / (0.015 * Math.max(box.w, box.h)))));
    const pts = [];
    for (let k = 0; k <= n; k++) {
      const p = t.el.getPointAtLength((t.len * k) / n);
      pts.push([p.x, p.y]);
    }
    s = { d, n, pts };
    SAMPLES.set(t.el, s);
    return s;
  }

  // x of the drawing's vertical axis (see header)
  function axisOf(ctx) {
    const { box, strokes } = ctx;
    let top = Infinity;
    for (const t of strokes) if (t.top < top) top = t.top;
    const band = top + 0.012 * box.h;
    let x0 = Infinity, x1 = -Infinity;
    for (const t of strokes) {
      if (t.top > band) continue;                       // only strokes reaching the top band
      for (const p of samplesOf(t, box).pts)
        if (p[1] <= band) { if (p[0] < x0) x0 = p[0]; if (p[0] > x1) x1 = p[0]; }
    }
    const mid = (x0 + x1) / 2, nx = (mid - box.x) / box.w;
    return x1 - x0 < 0.15 * box.w && nx > 0.25 && nx < 0.75 ? mid : ctx.cx;
  }

  // How the pen travels along one stroke.
  //   A: forward from point 0     R: backward from the end
  //   B: from one interior point s0 both ways (the axis point of a horizontal line, an arch crown)
  //   D: from two interior points s0 < s1 both ways (a symmetric arch with two equal crowns)
  //   C: from both ends towards the middle (U shape, or a closed loop starting at its top)
  function penPlan(t, ctx, axis) {
    const { box } = ctx;
    const len = t.len, tol = 0.02 * box.h;
    const pa = t.el.getPointAtLength(0), pz = t.el.getPointAtLength(len);
    if (!(len > 1)) return { mode: 'A', s0: 0, o: [pa.x, pa.y] };                    // degenerate
    // the common case needs only the two end points (sampling long paths is the costly part)
    if (Math.abs(pa.y - pz.y) > tol && Math.hypot(pa.x - pz.x, pa.y - pz.y) >= 0.5)
      return pa.y < pz.y ? { mode: 'A', s0: 0, o: [pa.x, pa.y] } : { mode: 'R', s0: len, o: [pz.x, pz.y] };
    const { n, pts } = samplesOf(t, box);
    let yTop = Infinity, yBot = -Infinity;
    for (const p of pts) { if (p[1] < yTop) yTop = p[1]; if (p[1] > yBot) yBot = p[1]; }
    const ya = pts[0][1], yz = pts[n][1];
    const at = k => (len * k) / n;
    // runs of consecutive samples passing `ok`, each with its sample nearest the axis
    const runs = ok => {
      const out = [];
      let cur = null;
      for (let k = 0; k <= n; k++) {
        if (!ok(pts[k])) { cur = null; continue; }
        const dd = Math.abs(pts[k][0] - axis);
        if (!cur) out.push(cur = { k, dd, side: Math.sign(pts[k][0] - axis), cross: false, last: pts[k][0] });
        else {
          if (Math.sign(pts[k][0] - axis) !== Math.sign(cur.last - axis)) cur.cross = true;
          cur.last = pts[k][0];
          if (dd < cur.dd - 1e-6) { cur.k = k; cur.dd = dd; cur.side = Math.sign(pts[k][0] - axis); }
        }
      }
      return out.sort((u, v) => u.dd - v.dd);
    };
    const fromRuns = rs => {
      const r0 = rs[0];
      const twin = !r0.cross && rs.find(r => r !== r0 && !r.cross && r.side === -r0.side && Math.abs(r.dd - r0.dd) <= 0.04 * box.w);
      if (twin && r0.k > 0 && r0.k < n && twin.k > 0 && twin.k < n) {
        const [k0, k1] = r0.k < twin.k ? [r0.k, twin.k] : [twin.k, r0.k];
        return { mode: 'D', s0: at(k0), s1: at(k1), o: [(pts[k0][0] + pts[k1][0]) / 2, Math.min(pts[k0][1], pts[k1][1])] };
      }
      if (r0.k <= 0) return { mode: 'A', s0: 0, o: pts[0] };
      if (r0.k >= n) return { mode: 'R', s0: len, o: pts[n] };
      return { mode: 'B', s0: at(r0.k), o: pts[r0.k] };
    };
    const closed = Math.hypot(pts[0][0] - pts[n][0], ya - yz) < 0.5;
    if (closed && ya <= yTop + tol) return { mode: 'C', s0: 0, o: pts[0] };           // loop from its top
    if (Math.abs(ya - yz) <= tol) {
      if (!closed && yBot - yTop <= tol) return fromRuns(runs(() => true));          // flat line
      if (yTop < Math.min(ya, yz) - tol) return fromRuns(runs(p => p[1] <= yTop + tol)); // arch
      return { mode: 'C', s0: 0, o: ya <= yz ? pts[0] : pts[n] };                    // U / loop
    }
    return ya < yz ? { mode: 'A', s0: 0, o: pts[0] } : { mode: 'R', s0: len, o: pts[n] };
  }

  // Group strokes whose pen origins coincide (a bundle converging at one point, or strands
  // running side by side) — chained by nearest last member, in document order.
  function bundles(list, origin, box) {
    const lim = 0.02 * Math.max(box.w, box.h);
    const groups = [];
    for (const t of list) {
      const o = origin(t);
      let g = null, best = lim;
      for (const c of groups) {
        const l = c[c.length - 1], lo = origin(l);
        const dd = Math.hypot(o[0] - lo[0], o[1] - lo[1]);
        const r = t.len && l.len ? t.len / l.len : 1;
        if (dd <= best && r > 0.6 && r < 1.67) { best = dd; g = c; }
      }
      if (g) g.push(t); else groups.push([t]);
    }
    const info = new Map();
    for (const g of groups) g.forEach((t, k) => info.set(t, { rank: k, size: g.length }));
    return info;
  }

  // Rescale a list of specs so the last one ends at `total` ms, divide by speed, and start them.
  function commit(specs, total, speed, offset = 0) {
    let end = 0;
    for (const s of specs) end = Math.max(end, s.delay + s.duration);
    const k = end > 0 ? total / end / speed : 1;
    return specs.map(s => s.el.animate(s.kf, {
      duration: Math.max(1, s.duration * k),
      delay: s.delay * k + offset,                 // offset: start the whole effect this many ms later
      easing: s.easing || 'linear',
      fill: 'both',
    }));
  }

  const px = v => `${+v.toFixed(3)}px`;
  const spd = opts => (opts && opts.speed > 0 ? opts.speed : 1);

  // ------------------------------------------------------------------------------------------------
  // Pen schedule shared by draw (勾勒, in) and erase (擦除, out): where each stroke's pen starts,
  // which way it travels, when it starts and how long it takes. erase replays the same schedule so
  // whatever was drawn first is wiped first, in the direction it was drawn (first in, first out).
  function penSchedule(ctx) {
    const { box, strokes } = ctx;
    const axis = axisOf(ctx);
    const half = Math.max(axis - box.x, box.x + box.w - axis);
    const plans = new Map(strokes.map(t => [t, penPlan(t, ctx, axis)]));
    // bundle key: pen origin + the side the strand heads to, so mirrored fans sharing one apex
    // (a roof ridge, a spire tip) unfurl symmetrically instead of one side after the other
    const groups = bundles(strokes, t => {
      const p = plans.get(t), side = t.cx - p.o[0];
      return [p.o[0] + (Math.abs(side) < 0.01 * box.w ? 0 : Math.sign(side) * box.w), p.o[1]];
    }, box);

    let oyMin = Infinity, oyMax = -Infinity, lMax = 0;
    for (const t of strokes) {
      const p = plans.get(t);
      p.oy = (p.o[1] - box.y) / box.h;
      oyMin = Math.min(oyMin, p.oy); oyMax = Math.max(oyMax, p.oy);
      p.travel = p.mode === 'C' ? t.len / 2 : p.mode === 'B' ? Math.max(p.s0, t.len - p.s0)
        : p.mode === 'D' ? Math.max(p.s0, t.len - p.s1, (p.s1 - p.s0) / 2) : t.len;
      lMax = Math.max(lMax, p.travel);
    }
    const oySpan = Math.max(1e-6, oyMax - oyMin);
    const entries = strokes.map(t => {
      const p = plans.get(t), g = groups.get(t);
      const step = Math.min(42, 300 / g.size);
      const delay = 680 * ((p.oy - oyMin) / oySpan)
        + 260 * Math.min(1, Math.abs(p.o[0] - axis) / half)
        + g.rank * step + 36 * hash(t.i);
      const duration = 580 + 860 * Math.sqrt(p.travel / Math.max(1e-6, lMax));
      return { t, p, delay, duration };
    });
    // when (in schedule ms) the pen front passes a given picture height: used to time the tints
    const front = ny => 680 * Math.min(1, Math.max(0, (ny - oyMin) / oySpan));
    return { entries, front };
  }

  const fillOpacityOf = el => {
    const fo = parseFloat(getComputedStyle(el).fillOpacity);
    return isFinite(fo) ? fo : 1;
  };

  // One stroke drawn in by its pen plan p (modes A/R/B/D/C, see penPlan); pushes onto specs.
  function revealSpec(specs, t, p, delay, duration) {
    const len = t.len, el = t.el;
    const gap = len + 6;            // gap longer than the path: only one dash can ever be on it
    const dash = len + 1;           // a dash that covers the whole path at rest
    // inline style = the END state (full dash, offset 0), so even if the animations are later
    // cancelled the drawing stays complete; keyframes carry the start values
    el.style.strokeDasharray = `${px(dash)} ${px(gap)}`;
    if (p.mode === 'A' || p.mode === 'R') {
      const from = p.mode === 'A' ? dash + 2 : -(len + 2);   // 2 units off the path: no cap dot
      specs.push({ el, kf: [{ strokeDashoffset: px(from) }, { strokeDashoffset: '0px' }], delay, duration, easing: PEN });
    } else if (p.mode === 'B' || p.mode === 'D') {
      // B: one dash [s0-r, s0+r]; D: two dashes growing from s0 and s1 that merge at the
      // midpoint. The pen easing is baked into the keyframes (linear timing) so the first
      // keyframe can sit off the path and jump to the origin within 0.01 % of the duration:
      // no dot waits on the line before the stroke starts. Dashes may run past the path ends.
      const G = len + 6;
      const at = r => {
        if (p.mode === 'B') return { strokeDasharray: `${px(2 * r)} ${px(G)}`, strokeDashoffset: px(r - p.s0) };
        const m = (p.s0 + p.s1) / 2;
        const hiA = Math.min(p.s0 + r, m), loB = Math.max(p.s1 - r, m);
        return { strokeDasharray: `${px(hiA - (p.s0 - r))} ${px(loB - hiA)} ${px(p.s1 + r - loB)} ${px(G)}`, strokeDashoffset: px(r - p.s0) };
      };
      const off = p.mode === 'B' ? `0px ${px(G)}` : `0px ${px(G)} 0px ${px(G)}`;
      const kf = [{ offset: 0, strokeDasharray: off, strokeDashoffset: px(-(len + 3)) }];
      const N = 20, R = p.travel + 1;
      for (let k = 0; k <= N; k++) kf.push({ offset: k === 0 ? 1e-4 : k / N, ...at(R * penCurve(k / N)) });
      specs.push({ el, kf, delay, duration, easing: 'linear' });
    } else {
      // C: two dashes grow from both ends and meet in the middle; dashoffset m keeps both
      // 2 units off the path at the start.
      const m = 4, at = r => ({ strokeDasharray: `${px(r + m)} ${px(Math.max(0, len - 2 * r))}`, strokeDashoffset: px(m) });
      specs.push({ el, kf: [at(-2), at(len / 2)], delay, duration, easing: PEN });
    }
  }

  // One stroke wiped out along its pen plan p, starting where the pen started; pushes onto specs.
  function wipeSpec(specs, t, p, delay, duration) {
    const N = 20;
    const len = t.len, el = t.el, G = len + 6;
    if (p.mode === 'A' || p.mode === 'R') {
      const dash = len + 1;
      el.style.strokeDasharray = `${px(dash)} ${px(G)}`;
      // A: the dash slides forward off the far end; R: backward off the start
      const to = p.mode === 'A' ? -(len + 2) : dash + 2;
      specs.push({ el, kf: [{ strokeDashoffset: '0px' }, { strokeDashoffset: px(to) }], delay, duration, easing: PEN });
      return;
    }
    el.style.strokeLinecap = 'butt';
    let at;
    if (p.mode === 'B') {
      // a gap opens at s0 and grows both ways
      at = r => {
        const a = Math.max(0, p.s0 - r), b = Math.min(len, p.s0 + r);
        return { strokeDasharray: `${px(a)} ${px(b - a)} ${px(len - b)} ${px(G)}`, strokeDashoffset: '0px' };
      };
    } else if (p.mode === 'D') {
      // gaps open at s0 and s1 and grow both ways until they meet
      at = r => {
        const a = Math.max(0, p.s0 - r), b = Math.min(len, p.s0 + r);
        const c = Math.max(b, Math.min(len, p.s1 - r)), d = Math.min(len, Math.max(c, p.s1 + r));
        return { strokeDasharray: `${px(a)} ${px(b - a)} ${px(c - b)} ${px(d - c)} ${px(len - d)} ${px(G)}`, strokeDashoffset: '0px' };
      };
    } else {
      // C: drawn from both ends inwards, so wiped from both ends inwards
      at = r => ({ strokeDasharray: `${px(Math.max(0, len - 2 * r))} ${px(G)}`, strokeDashoffset: px(-r) });
    }
    const R = p.mode === 'C' ? len / 2 : p.travel + 1;
    const kf = [];
    for (let k = 0; k <= N; k++) kf.push({ offset: k / N, ...at(R * penCurve(k / N)) });
    specs.push({ el, kf, delay, duration, easing: 'linear' });
  }

  // ------------------------------------------------------------------------------------------------
  // 1. draw — 勾勒
  // Strokes are animated through stroke-dasharray / stroke-dashoffset only (no opacity), so the
  // lines keep Chrome's normal crisp SVG rasterisation; only the tint fills fade.
  function draw(ctx, opts = {}) {
    const { fills } = ctx;
    const specs = [];
    for (const { t, p, delay, duration } of penSchedule(ctx).entries) revealSpec(specs, t, p, delay, duration);
    let end = 0;
    for (const s of specs) end = Math.max(end, s.delay + s.duration);
    // tints fade with fill-opacity (a plain paint property, like the dash ones) instead of
    // opacity: an opacity/transform animation makes Chrome raster the path in its own layer, which
    // changes how the faint hairlines above it are antialiased for as long as the animation is held
    for (const t of fills)
      specs.push({ el: t.el, kf: [{ fillOpacity: 0 }, { fillOpacity: fillOpacityOf(t.el) }], delay: end * 0.7, duration: end * 0.3, easing: STD });
    return commit(specs, 2200, spd(opts));
  }

  // ------------------------------------------------------------------------------------------------
  // erase — 擦除 (an EXIT; exported here because it replays draw's pen schedule — the core lists it
  // with the exits). First in, first out: each stroke is wiped from the point its pen started, in
  // the direction the pen travelled, in the same order as draw — so the picture is erased top to
  // bottom and every line slides away down into its own fade. Tints fade as the wipe passes them.
  // A/R strokes keep their round caps (their dash slides off the path end, so no dot can remain);
  // B/D/C strokes switch to butt caps for the exit because their visible pieces shrink to zero
  // length in place, where a round cap would leave a dot (invisible difference at hairline widths).
  function erase(ctx, opts = {}) {
    const { box, fills } = ctx;
    const { entries, front } = penSchedule(ctx);
    const specs = [];
    for (const { t, p, delay, duration } of entries) wipeSpec(specs, t, p, delay, duration);
    // tints: fade out while the wipe front travels from their top edge to their bottom edge
    for (const t of fills) {
      const a = front(t.ny), b = front((t.bottom - box.y) / box.h);
      specs.push({ el: t.el, kf: [{ fillOpacity: fillOpacityOf(t.el) }, { fillOpacity: 0 }], delay: a, duration: Math.max(240, b - a + 360), easing: STD });
    }
    return commit(specs, 1200, spd(opts));
  }

  // ------------------------------------------------------------------------------------------------
  // fan — 展扇 (entrance) and fanOut — 收扇 (exit)
  // Lines are drawn one by one by a moving pen, like light trails, in the order a folding fan
  // opens: the strokes start in turn as an (invisible) radial sweep travels from the lower-left
  // horizon, over the top, to the lower-right one, pivoting below the middle of the base. Each pen
  // starts at the stroke's end the sweep reaches first (so on the left lines rise, on the right
  // they descend — the clockwise flow of a fan) and runs along the whole stroke at pen pace;
  // strands of one bundle follow each other. Nothing moves. Every pen head carries a soft comet
  // tip: three faint copies of the stroke run just ahead of it, so a line appears faint-to-full
  // rather than with a hard cut. fanOut clears the trails in the same order (first in, first out:
  // starting at the lower-left, finishing at the lower-right), each stroke retracting from its start
  // with a fading remnant trailing behind the cut. The comet copies are temporary siblings
  // ([data-splash-temp]); reset() removes them, leaving the untouched static drawing.
  const FAN_SAMPLES = new WeakMap();
  function fanSamples(t, box) {
    let s = FAN_SAMPLES.get(t.el);
    if (s) return s;
    const n = Math.max(4, Math.min(12, Math.ceil(t.len / (0.06 * Math.max(box.w, box.h)))));
    const pts = [];
    for (let k = 0; k <= n; k++) {
      const q = t.el.getPointAtLength((t.len * k) / n);
      pts.push([q.x, q.y]);
    }
    FAN_SAMPLES.set(t.el, s = { n, pts });
    return s;
  }

  const FAN_EASE = [0.42, 0.08, 0.58, 0.92];                                     // sweep progress
  const fanTime = bezier([FAN_EASE[1], FAN_EASE[0], FAN_EASE[3], FAN_EASE[2]]);  // angle -> time

  function fanPlan(ctx, F) {
    const { box, strokes } = ctx;
    const P = [box.x + box.w / 2, box.y + box.h * 1.25];                // sweep pivot
    // 0 at the lower-left horizon, 0.5 straight up, 1 at the lower-right horizon
    const tau = (x, y) => 1 - Math.atan2(P[1] - y, x - P[0]) / Math.PI;
    const plans = new Map();
    let lo = Infinity, hi = -Infinity, lMax = 0;
    for (const t of strokes) {
      const { n, pts } = fanSamples(t, box);
      let k0 = 0, v0 = Infinity;
      pts.forEach((q, k) => { const v = tau(q[0], q[1]); if (v < v0) { v0 = v; k0 = k; } });
      const len = t.len;
      const p = k0 === 0 ? { mode: 'A', s0: 0 } : k0 === n ? { mode: 'R', s0: len } : { mode: 'B', s0: (len * k0) / n };
      p.travel = p.mode === 'B' ? Math.max(p.s0, len - p.s0) : len;
      p.o = pts[k0]; p.v = v0;
      plans.set(t, p);
      lo = Math.min(lo, v0); hi = Math.max(hi, v0); lMax = Math.max(lMax, p.travel);
    }
    const span = Math.max(1e-6, hi - lo);
    const groups = bundles(strokes, t => plans.get(t).o, box);
    const at = v => F * fanTime(Math.min(1, Math.max(0, (v - lo) / span)));    // ms the sweep reaches v
    const entries = strokes.map(t => {
      const p = plans.get(t), g = groups.get(t);
      const step = Math.min(55, 420 / g.size);                                 // strand after strand
      const delay = at(p.v) + g.rank * step + 40 * hash(t.i, 9);
      const duration = 560 + 900 * Math.sqrt(p.travel / Math.max(1e-6, lMax));
      return { t, p, delay, duration };
    });
    // ms at which the sweep has passed all of a box / starts reaching it
    const corners = b => [[b.x, b.y], [b.x + b.w, b.y], [b.x, b.y + b.h], [b.x + b.w, b.y + b.h]].map(q => tau(q[0], q[1]));
    return { entries, after: b => at(Math.max(...corners(b))), first: b => at(Math.min(...corners(b))) };
  }

  // comet copies: lengths (fraction of the drawing size, capped by the stroke) and opacities
  const COMET = [[0.022, 0.5], [0.048, 0.28], [0.085, 0.12]];

  function cometCopies(t, box) {
    const D = Math.max(box.w, box.h);
    return COMET.map(([fl, w]) => {
      const c = t.el.cloneNode(false);
      c.setAttribute('data-splash-temp', '');
      c.setAttribute('opacity', (t.op * w).toFixed(3));
      c.removeAttribute('style');
      t.el.after(c);
      return { el: c, d: Math.max(0.5, Math.min(0.45 * t.len, fl * D)) };
    });
  }

  // one stroke drawn by a pen with a soft comet tip; s = distance the pen has travelled
  function cometReveal(specs, t, p, delay, duration, box) {
    const len = t.len, el = t.el, N = 18;
    const copies = cometCopies(t, box);
    const dMax = Math.max(...copies.map(c => c.d));
    // gap long enough that the dash pattern's previous repeat never reaches the path, however far
    // the pattern is shifted (the comet run-in / run-out shifts it by up to len + dMax)
    const G = 2 * (len + dMax) + 20;
    if (p.mode === 'A' || p.mode === 'R') {
      const dash = len + 1;
      el.style.strokeDasharray = `${px(dash)} ${px(G)}`;
      for (const c of copies) c.el.style.strokeDasharray = `${px(c.d)} ${px(G)}`;
      const S0 = -(dMax + 2), S1 = len;                     // copies start fully off the path
      const main = [], cps = copies.map(() => []);
      for (let k = 0; k <= N; k++) {
        const s = S0 + (S1 - S0) * penCurve(k / N), off = k / N;
        // A shows [0, s] (pattern starts at s - dash); R shows [len - s, len]
        main.push({ offset: off, strokeDashoffset: k === N ? '0px' : px(p.mode === 'A' ? dash - s : -(len - s)) });
        copies.forEach((c, j) => cps[j].push({ offset: off, strokeDashoffset: px(p.mode === 'A' ? -s : -(len - s - c.d)) }));
      }
      specs.push({ el, kf: main, delay, duration, easing: 'linear' });
      copies.forEach((c, j) => specs.push({ el: c.el, kf: cps[j], delay, duration, easing: 'linear' }));
      return;
    }
    // B: the pen starts inside the stroke and runs both ways; comet tips at both heads
    revealSpec(specs, t, p, delay, duration);
    const R = p.travel + 1;
    copies.forEach(c => {
      c.el.style.strokeLinecap = 'butt';
      const kf = [];
      for (let k = 0; k <= N; k++) {
        const r = R * penCurve(k / N), e = Math.min(c.d, r);
        // heads: [s0 - r - e, s0 - r] and [s0 + r, s0 + r + e]
        kf.push({ offset: k / N, strokeDasharray: `${px(e)} ${px(2 * r)} ${px(e)} ${px(G + 2 * R)}`, strokeDashoffset: px(-(p.s0 - r - e)) });
      }
      kf[N] = { offset: 1, strokeDasharray: `0px ${px(G)} 0px ${px(G)}`, strokeDashoffset: px(-(len + 4)) };
      specs.push({ el: c.el, kf, delay, duration, easing: 'linear' });
    });
  }

  // one stroke cleared from its start, with a fading remnant trailing behind the cut
  function cometWipe(specs, t, p, delay, duration, box) {
    if (p.mode === 'B') { wipeSpec(specs, t, p, delay, duration); return; }
    const len = t.len, el = t.el, N = 18;
    const copies = cometCopies(t, box);
    const dMax = Math.max(...copies.map(c => c.d));
    const G = 2 * (len + dMax) + 20;                        // see cometReveal
    const dash = len + 1;
    el.style.strokeDasharray = `${px(dash)} ${px(G)}`;
    for (const c of copies) c.el.style.strokeDasharray = `${px(c.d)} ${px(G)}`;
    const S1 = len + dMax + 2;                               // run on until the remnants are off too
    const main = [], cps = copies.map(() => []);
    for (let k = 0; k <= N; k++) {
      const s = S1 * penCurve(k / N), off = k / N;
      // A keeps [s, len]; R keeps [0, len - s]
      main.push({ offset: off, strokeDashoffset: px(p.mode === 'A' ? -s : s) });
      // remnant copies: A shows [s - d, s]; R shows [len - s, len - s + d]
      copies.forEach((c, j) => cps[j].push({ offset: off, strokeDashoffset: px(p.mode === 'A' ? -(s - c.d) : -(len - s)) }));
    }
    specs.push({ el, kf: main, delay, duration, easing: 'linear' });
    copies.forEach((c, j) => specs.push({ el: c.el, kf: cps[j], delay, duration, easing: 'linear' }));
  }

  // Where the fan's pen work begins and ends, so a host animation (e.g. thin meteor lines flowing
  // in / out) can hand over seamlessly: `start` is where the very first stroke's pen sets off,
  // `end` is where the very last stroke's pen finishes (fan) — fanOut clears in the same order, so
  // it begins at `start` and its last remnant vanishes at `end`. Points are in svg user units.
  function fanAnchors(ctx) {
    const { box } = ctx;
    const { entries } = fanPlan(ctx, 1500);
    let first = entries[0], last = entries[0];
    for (const e of entries) {
      if (e.p.v < first.p.v) first = e;                       // the stroke the sweep reaches first
      if (e.delay + e.duration > last.delay + last.duration) last = e;
    }
    const endOf = e => {
      const { t, p } = e;
      if (p.mode === 'A') return t.el.getPointAtLength(t.len);
      if (p.mode === 'R') return t.el.getPointAtLength(0);
      const a = t.el.getPointAtLength(0), z = t.el.getPointAtLength(t.len);         // B: the later head
      return p.s0 > t.len - p.s0 ? a : z;
    };
    const e = endOf(last);
    return {
      pivot: { x: box.x + box.w / 2, y: box.y + box.h * 1.25 },
      start: { x: first.p.o[0], y: first.p.o[1] },
      end: { x: e.x, y: e.y },
    };
  }

  function fan(ctx, opts = {}) {
    const { box } = ctx;
    const { entries, after } = fanPlan(ctx, 1500);
    const specs = [];
    for (const { t, p, delay, duration } of entries) cometReveal(specs, t, p, delay, duration, box);
    // a tint fades in once the lines drawn over it are nearly finished, never ahead of them
    const overlaps = (a, b) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;
    for (const t of ctx.fills) {
      let done = after(t.box);
      for (const e of entries) if (overlaps(e.t.box, t.box)) done = Math.max(done, e.delay + 0.85 * e.duration);
      specs.push({ el: t.el, kf: [{ fillOpacity: 0 }, { fillOpacity: fillOpacityOf(t.el) }], delay: done, duration: 450, easing: STD });
    }
    return commit(specs, 2600, spd(opts), opts.delay || 0);
  }

  function fanOut(ctx, opts = {}) {
    const { box } = ctx;
    const { entries, first } = fanPlan(ctx, 1500);
    const specs = [];
    for (const { t, p, delay, duration } of entries) cometWipe(specs, t, p, delay, duration, box);
    for (const t of ctx.fills)
      specs.push({ el: t.el, kf: [{ fillOpacity: fillOpacityOf(t.el) }, { fillOpacity: 0 }], delay: first(t.box), duration: 600, easing: STD });
    return commit(specs, 1500, spd(opts), opts.delay || 0);
  }

  // ------------------------------------------------------------------------------------------------
  // 2. converge — 汇聚
  function converge(ctx, opts = {}) {
    const { box, strokes, fills } = ctx;
    const axis = axisOf(ctx);
    const half = Math.max(axis - box.x, box.x + box.w - axis);
    const groups = bundles(strokes, t => [t.cx, t.top], box);
    const specs = [];
    for (const t of strokes) {
      const el = t.el, g = groups.get(t);
      const ad = Math.min(1, Math.abs(t.cx - axis) / half);
      const spread = g.size > 1 ? g.rank / (g.size - 1) : 0;          // 0 = lead (outer) strand
      // horizontal stretch about the drawing's axis: an element's centre is pushed out by
      // sx·(distance from the axis) and the element itself is widened by sx, so a fan of strands
      // starts splayed and gathers in; the lead strand of a bundle splays a little more
      const sx = 0.085 * (1 + 0.45 * (1 - spread));
      const dy = -(0.016 + 0.012 * ad) * box.h;
      const delay = 900 * Math.pow(ad, 0.85) + 60 * hash(t.i) + (g.size > 1 ? 150 * (1 - spread) : 0);
      const duration = 1150;
      el.style.transformBox = 'fill-box';
      el.style.transformOrigin = `${px(axis - t.box.x)} 0px`;           // the axis, in fill-box space
      specs.push({ el, kf: [{ transform: `translate(0px, ${px(dy)}) scale(${(1 + sx).toFixed(4)}, 1)` }, { transform: 'translate(0px, 0px) scale(1, 1)' }], delay, duration, easing: GLIDE });
      specs.push({ el, kf: [{ opacity: 0 }, { opacity: t.op }], delay, duration: duration * 0.72, easing: FADE });
    }
    let end = 0;
    for (const s of specs) end = Math.max(end, s.delay + s.duration);
    for (const t of fills)
      specs.push({ el: t.el, kf: [{ opacity: 0 }, { opacity: t.op }], delay: end * 0.68, duration: end * 0.32, easing: STD });
    return commit(specs, 2000, spd(opts));
  }

  // ------------------------------------------------------------------------------------------------
  // 3. rise — 升起
  function rise(ctx, opts = {}) {
    const { box, items, root } = ctx;
    let nyMin = Infinity, nyMax = -Infinity;
    for (const t of items) { nyMin = Math.min(nyMin, t.ny); nyMax = Math.max(nyMax, t.ny); }
    const span = Math.max(1e-6, nyMax - nyMin);
    const specs = [];
    for (const t of items) {
      const el = t.el;
      const up = 1 - (t.ny - nyMin) / span;                     // 0 = lowest top edge, 1 = topmost
      // jitter shrinks towards the top so the very topmost element is reliably the last to land
      const delay = 880 * Math.pow(up, 1.1) + 60 * (1 - up) * hash(t.i, 3) + (t.stroked ? 0 : 140);
      const duration = 1050;
      const dy = (0.032 + 0.012 * hash(t.i, 7)) * box.h;
      el.style.transformBox = 'fill-box';
      el.style.transformOrigin = '50% 100%';
      specs.push({ el, kf: [{ transform: `translate(0px, ${px(dy)})` }, { transform: 'translate(0px, 0px)' }], delay, duration, easing: GLIDE });
      specs.push({ el, kf: [{ opacity: 0 }, { opacity: t.op }], delay, duration: duration * 0.85, easing: MIST });
    }
    let end = 0;
    for (const s of specs) end = Math.max(end, s.delay + s.duration);
    root.style.transformBox = 'view-box';
    root.style.transformOrigin = '50% 50%';
    specs.push({ el: root, kf: [{ transform: `translate(0px, ${px(0.012 * box.h)})` }, { transform: 'translate(0px, 0px)' }], delay: 0, duration: end, easing: 'cubic-bezier(.3,0,.2,1)' });
    return commit(specs, 2000, spd(opts));
  }

  return { draw, erase, fanAnchors, fan, fanOut, converge, rise };
})();

// ---- exit effects ----------------------------------------------------------------
const OUT = (() => {
  // NJU landmark splash — EXIT effects (used by nju-splash.js → animateOut(svg, name, opts)).
  //
  // Every exit starts from the finished static drawing (its t=0 state sets nothing that changes
  // the picture) and ends with nothing visible. All three are built only from Element.animate()
  // calls created synchronously, sequenced with `delay`, `fill: 'both'` — so they are seekable,
  // pausable and deterministic (no timers, no Math.random; variety comes from an index hash).
  // Staggers are normalised by position (content bounds / distance from the axis), never by path
  // count, so the total duration is the same for every drawing. opts.speed (default 1) divides
  // every duration and delay. Animated properties: opacity (always back from item.op), transform,
  // stroke-dasharray / stroke-dashoffset.
  //
  //   undraw   (收笔)  ≈ 0.90 s  The reverse of a pen drawing. Faint tint fills fade out first
  //                             (0–0.3 s), then every strand retracts toward its highest point —
  //                             the upper end of a drop, the apex of an arch, the end nearest the
  //                             axis for a flat line, and BOTH upper ends for a U-shaped outline —
  //                             via stroke-dasharray/-dashoffset. The retraction sweeps from the
  //                             bottom of the picture to the top, so the drawing is rolled up into
  //                             its peaks; each shrinking tip fades as it lands, and the topmost
  //                             strokes vanish last. (Closed contours such as a finial just fade.)
  //   disperse (飘散)  ≈ 0.82 s  The reverse of a converging bundle. Tint fills dissolve in place
  //                             (0–0.26 s); strands drift outward away from the drawing's visual
  //                             axis — farther and earlier the further out they are, so bundles
  //                             fan apart while keeping their order — lift slightly and fade out;
  //                             the strands on the axis are the last to go.
  //   zoom     (穿越)  ≈ 0.72 s  The whole drawing (ctx.root) scales 1 → 1.42 toward the viewer
  //                             around a focal point slightly above the drawing's centre (ease-in),
  //                             holding full opacity for the first 35 % and then fading out — walking
  //                             into the building as the app UI takes over. The lower strokes thin
  //                             out a touch earlier than the upper ones (the foreground passes
  //                             first), which adds a little depth.
  //
  // Note (Chromium): as soon as ANY opacity/transform animation exists on an SVG descendant,
  // Chromium composites the SVG; when the drawing is shown smaller than its viewBox size at
  // DPR 1 that composited raster is slightly softer than the plain static paint. This happens
  // for every WAAPI effect (a single no-op opacity animation is enough), not because of these
  // exits; at or above native size the difference is invisible.

  const speedOf = (opts) => (opts && opts.speed > 0 ? +opts.speed : 1);

  // Deterministic 0..1 hash from an index (+ a salt), used instead of Math.random.
  const hash = (i, k = 0) => {
    const x = Math.sin((i + 1) * 12.9898 + (k + 1) * 78.233) * 43758.5453;
    return x - Math.floor(x);
  };

  const clamp01 = (v) => (v < 0 ? 0 : v > 1 ? 1 : v);

  // Vertical/horizontal extent of what is actually drawn (the viewBox may carry margins).
  function contentBounds(ctx) {
    const list = ctx.items.length ? ctx.items : [{ top: ctx.box.y, bottom: ctx.box.y + ctx.box.h, box: ctx.box }];
    let top = Infinity, bottom = -Infinity, left = Infinity, right = -Infinity;
    for (const t of list) {
      top = Math.min(top, t.top); bottom = Math.max(bottom, t.bottom);
      left = Math.min(left, t.box.x); right = Math.max(right, t.box.x + t.box.w);
    }
    return { top, bottom, left, right, h: Math.max(1e-6, bottom - top), w: Math.max(1e-6, right - left) };
  }

  // The drawing's visual vertical axis: the middle of whatever reaches the very top (a spire tip,
  // a finial, a flat roof line spanning the width). For a symmetric drawing this is the viewBox
  // centre; for an off-centre peak (南大星's spire) it follows the peak.
  function axisX(ctx, cb) {
    let lo = Infinity, hi = -Infinity;
    for (const t of ctx.items) {
      if (t.top > cb.top + 0.03 * cb.h) continue;
      lo = Math.min(lo, t.box.x); hi = Math.max(hi, t.box.x + t.box.w);
    }
    return lo <= hi ? (lo + hi) / 2 : ctx.cx;
  }

  // A stroke's outline as [arcLength, x, y] samples (≤ ~6 user units apart), in the element's
  // own units, scaled so the last arc length equals getTotalLength(). Parsed in JS from the `d`
  // attribute (M L H V C Q Z, absolute or relative) because getPointAtLength() is far too slow to
  // call hundreds of times when the exit starts; anything else falls back to a few
  // getPointAtLength() samples.
  function profile(el, L) {
    const d = el.getAttribute('d') || '';
    const toks = d.match(/[a-zA-Z]|[-+]?(?:\d*\.\d+|\d+\.?)(?:[eE][-+]?\d+)?/g) || [];
    const pts = [];
    let i = 0, cmd = '', x = 0, y = 0, sx = 0, sy = 0, len = 0, ok = true;
    const num = () => +toks[i++];
    const add = (nx, ny) => { len += Math.hypot(nx - x, ny - y); x = nx; y = ny; pts.push([len, x, y]); };
    const line = (nx, ny) => {
      const k = Math.min(64, Math.max(1, Math.ceil(Math.hypot(nx - x, ny - y) / 6)));
      const x0 = x, y0 = y;
      for (let j = 1; j <= k; j++) add(x0 + ((nx - x0) * j) / k, y0 + ((ny - y0) * j) / k);
    };
    const curve = (c) => {   // c = [x1,y1,(x2,y2,)x,y] absolute; quadratic when 4 numbers
      const x0 = x, y0 = y, q = c.length === 4;
      const poly = q ? Math.hypot(c[0] - x0, c[1] - y0) + Math.hypot(c[2] - c[0], c[3] - c[1])
        : Math.hypot(c[0] - x0, c[1] - y0) + Math.hypot(c[2] - c[0], c[3] - c[1]) + Math.hypot(c[4] - c[2], c[5] - c[3]);
      const k = Math.min(64, Math.max(2, Math.ceil(poly / 6)));
      for (let j = 1; j <= k; j++) {
        const t = j / k, u = 1 - t;
        if (q) add(u * u * x0 + 2 * u * t * c[0] + t * t * c[2], u * u * y0 + 2 * u * t * c[1] + t * t * c[3]);
        else add(u * u * u * x0 + 3 * u * u * t * c[0] + 3 * u * t * t * c[2] + t * t * t * c[4],
          u * u * u * y0 + 3 * u * u * t * c[1] + 3 * u * t * t * c[3] + t * t * t * c[5]);
      }
    };
    while (i < toks.length && ok) {
      if (/[a-zA-Z]/.test(toks[i])) cmd = toks[i++];
      const rel = cmd === cmd.toLowerCase(), ox = rel ? x : 0, oy = rel ? y : 0;
      switch (cmd.toUpperCase()) {
        case 'M': x = num() + ox; y = num() + oy; sx = x; sy = y;
          if (!pts.length) pts.push([0, x, y]); else ok = false;   // one sub-path only
          cmd = rel ? 'l' : 'L'; break;
        case 'L': { const nx = num() + ox, ny = num() + oy; line(nx, ny); break; }
        case 'H': line(num() + ox, y); break;
        case 'V': line(x, num() + oy); break;
        case 'C': { const c = [num() + ox, num() + oy, num() + ox, num() + oy, num() + ox, num() + oy]; curve(c); break; }
        case 'Q': { const c = [num() + ox, num() + oy, num() + ox, num() + oy]; curve(c); break; }
        case 'Z': line(sx, sy); cmd = ''; if (i < toks.length && !/[a-zA-Z]/.test(toks[i])) ok = false; break;
        default: ok = false;
      }
      if (Number.isNaN(x) || Number.isNaN(y)) ok = false;
    }
    if (ok && pts.length > 1 && len > 0) {
      const k = L / len;
      for (const p of pts) p[0] *= k;
      return pts;
    }
    const n = Math.max(6, Math.min(16, Math.ceil(L / 10))), out = [];
    for (let j = 0; j <= n; j++) { const p = el.getPointAtLength((L * j) / n); out.push([(L * j) / n, p.x, p.y]); }
    return out;
  }

  const anim = (el, keyframes, duration, delay, easing, sp) =>
    el.animate(keyframes, { duration: duration / sp, delay: delay / sp, easing, fill: 'both' });

  // ---------------------------------------------------------------------------------------------
  // 1. undraw (收笔) — strands retract into their peaks, sweeping bottom → top.
  // ---------------------------------------------------------------------------------------------
  function undraw(ctx, opts = {}) {
    const sp = speedOf(opts);
    const cb = contentBounds(ctx);
    const ax = axisX(ctx, cb);
    const out = [];

    // Tint fills go first: a quick, soft fade.
    for (const t of ctx.fills) {
      out.push(anim(t.el, [{ opacity: t.op }, { opacity: 0 }], 300, 0, 'cubic-bezier(.4,0,.2,1)', sp));
    }

    // Sweep timing (ms, before speed): a stroke starts retracting when the "start front" reaches
    // its lowest point and is gone when the "end front" reaches its anchor (highest point).
    const START0 = 40, START_SPAN = 480;   // start front: bottom of the picture → top
    const END0 = 380, END_SPAN = 520;      // end front:   bottom → top, last stroke ends at 900
    const MIN_DUR = 280;

    for (const t of ctx.strokes) {
      const el = t.el, L = t.len;
      // Closed contours (e.g. a finial diamond) and degenerate strokes are not dashed — dashing a
      // closed contour changes how its closing join is rasterised, i.e. a visible jump on frame 1.
      // They simply fade, finishing when the sweep reaches their top.
      if (!(L > 0.5) || /z\s*$/i.test(el.getAttribute('d') || '')) {
        const end = END0 + END_SPAN * (1 - clamp01((t.top - cb.top) / cb.h));
        out.push(anim(el, [{ opacity: t.op }, { opacity: 0 }], 300, end - 300, 'cubic-bezier(.4,0,.8,.6)', sp));
        continue;
      }

      // Profile the stroke once: its anchor (highest point; ties on flat lines go to the point
      // nearest the drawing's vertical axis, so horizontal lines draw in toward the centre), and
      // its lowest point (for U-shapes whose two ends are both up).
      const pts = profile(el, L);
      let a = 0, ay = Infinity, best = Infinity, ymax = -Infinity, ymin = Infinity;
      for (const [s, x, y] of pts) {
        const score = y + 0.12 * Math.abs(x - ax);
        if (score < best - 1e-6) { best = score; a = s; ay = y; }
        if (y > ymax) ymax = y;
        if (y < ymin) ymin = y;
      }
      const y0 = pts[0][2], yL = pts[pts.length - 1][2];
      // Lowest point = middle of the lowest stretch (a flat bottom edge counts as one stretch).
      let lo0 = -1, lo1 = -1;
      for (const [s, , y] of pts) if (y >= ymax - 0.5) { if (lo0 < 0) lo0 = s; lo1 = s; }
      const m = (lo0 + lo1) / 2;
      const hgt = ymax - ymin, endsLow = Math.max(y0, yL);
      // U-shape: both ends near the top, the middle well below (e.g. a box outline drawn
      // left edge → bottom → right edge). It retracts into BOTH upper ends.
      const isU = hgt > 2 && endsLow - ymin < 0.25 * hgt && ymax - endsLow > 0.3 * hgt;
      const topY = isU ? Math.min(y0, yL) : ay;

      const uS = 1 - clamp01((t.bottom - cb.top) / cb.h);  // 0 = bottom of the picture
      const uE = 1 - clamp01((topY - cb.top) / cb.h);      // 1 = top of the picture
      const end = END0 + END_SPAN * uE;
      let start = START0 + START_SPAN * uS;
      if (end - start < MIN_DUR) start = Math.max(0, end - MIN_DUR);
      const dur = end - start;

      let from, to, mid = null;
      if (isU) {
        // One dash longer than the path and one gap that opens at the lowest point m and widens
        // to both ends (finishing just past them): dasharray "D G", gap at [D-off, D-off+G].
        // At rest the zero-length gap sits just past the end of the path (a zero gap inside the
        // path would rasterise slightly differently); it moves to m in the first instant, closed.
        const D = L + 2;
        from = { strokeDasharray: `${D} 0`, strokeDashoffset: '1' };
        mid = { offset: 0.002, strokeDasharray: `${D} 0`, strokeDashoffset: `${D - m}` };
        to = { strokeDasharray: `${D} ${L + 2}`, strokeDashoffset: `${D + 1}` };
      } else {
        // Visible segment [s, e] as dasharray "(e-s) BIG" + dashoffset "-s".
        // Full: [0, L] (dash a touch longer than the path). Gone: [a, a].
        const BIG = 2 * L + 10;
        from = { strokeDasharray: `${L + 1} ${BIG}`, strokeDashoffset: '0' };
        to = { strokeDasharray: `0 ${BIG}`, strokeDashoffset: `${-a}` };
      }
      el.style.strokeDasharray = from.strokeDasharray;
      el.style.strokeDashoffset = from.strokeDashoffset;
      out.push(anim(el, mid ? [from, mid, to] : [from, to], dur, start, 'cubic-bezier(.4,0,.6,1)', sp));

      // The last stretch of each strand fades as it lands in its peak (also hides the zero-length
      // round-cap dot a fully retracted dash would leave).
      const fadeDur = Math.max(140, dur * 0.42);
      out.push(anim(el, [{ opacity: t.op }, { opacity: 0 }], fadeDur, end - fadeDur, 'cubic-bezier(.45,0,.9,.6)', sp));
    }
    return out;
  }

  // ---------------------------------------------------------------------------------------------
  // 2. disperse (飘散) — strands drift outward from the axis, lift and fade; centre goes last.
  // ---------------------------------------------------------------------------------------------
  function disperse(ctx, opts = {}) {
    const sp = speedOf(opts);
    const cb = contentBounds(ctx);
    const ax = axisX(ctx, cb);
    const half = Math.max(1e-6, Math.max(ax - cb.left, cb.right - ax));
    const W = cb.w, H = cb.h;
    const out = [];

    const DUR = 520, STAGGER = 270, JITTER = 30;

    // Tint fills just dissolve in place, early (moving a soft area reads as a sliding block).
    for (const t of ctx.fills) {
      out.push(anim(t.el, [{ opacity: t.op }, { opacity: 0 }], 260, 0, 'cubic-bezier(.4,0,.2,1)', sp));
    }

    for (const t of ctx.strokes) {
      const el = t.el;
      const dx = Math.max(-1, Math.min(1, (t.cx - ax) / half));
      const ad = Math.abs(dx);
      const side = dx === 0 ? 0 : Math.sign(dx);

      // Outward drift is a smooth, monotonic, steepening function of the distance from the axis,
      // so neighbouring strands of a bundle keep their order but fan apart (the reverse of
      // converging); only a whisper of per-strand variety.
      const tx = side * W * (0.01 + 0.095 * Math.pow(ad, 1.5)) * (0.96 + 0.08 * hash(t.i, 0));
      const ty = -H * (0.03 + 0.03 * ad) * (0.92 + 0.16 * hash(t.i, 1));

      // Outer strands leave first, the axis last.
      const delay = STAGGER * (1 - ad) + JITTER * hash(t.i, 2);

      el.style.transformBox = 'fill-box';
      el.style.transformOrigin = '50% 50%';
      out.push(anim(el, [
        { transform: 'translate(0px, 0px)' },
        { transform: `translate(${tx.toFixed(2)}px, ${ty.toFixed(2)}px)` },
      ], DUR, delay, 'cubic-bezier(.4,0,.2,1)', sp));
      out.push(anim(el, [{ opacity: t.op }, { opacity: 0 }], DUR, delay, 'cubic-bezier(.45,0,.7,.55)', sp));
    }
    return out;
  }

  // ---------------------------------------------------------------------------------------------
  // 3. zoom (穿越) — the drawing rushes toward the viewer and dissolves.
  // ---------------------------------------------------------------------------------------------
  function zoom(ctx, opts = {}) {
    const sp = speedOf(opts);
    const cb = contentBounds(ctx);
    const DUR = 720, SCALE = 1.42;
    const fx = (cb.left + cb.right) / 2;   // the drawing's centre…
    const fy = cb.top + 0.42 * cb.h;       // …slightly raised

    const root = ctx.root;
    root.style.transformBox = 'view-box';
    root.style.transformOrigin = `${fx.toFixed(2)}px ${fy.toFixed(2)}px`;
    const out = [
      anim(root, [{ transform: 'scale(1)' }, { transform: `scale(${SCALE})` }], DUR, 0, 'cubic-bezier(.4,0,.8,.6)', sp),
      anim(root, [
        { opacity: 1, offset: 0 },
        { opacity: 1, offset: 0.35, easing: 'cubic-bezier(.3,0,.6,1)' },
        { opacity: 0, offset: 1 },
      ], DUR, 0, 'linear', sp),
    ];

    // A little depth: the lower (foreground) strokes thin out slightly before the upper ones.
    for (const t of ctx.items) {
      const ny = clamp01((t.top - cb.top) / cb.h);
      const start = 0.2 * DUR + 0.12 * DUR * (1 - ny);
      out.push(anim(t.el, [{ opacity: t.op }, { opacity: t.op * 0.35 }], DUR - start, start, 'cubic-bezier(.4,0,.8,.6)', sp));
    }
    return out;
  }

  return { undraw, disperse, zoom };
})();

// ---- core ------------------------------------------------------------------------

// explicit order (module namespace keys come back sorted alphabetically); the first is the default
// erase / fanOut live with the entrances because they reuse draw's pen strokes
const EXITS = { erase: IN.erase, fanOut: IN.fanOut, ...OUT };
export const IN_NAMES = ['draw', 'fan', 'converge', 'rise'].filter(n => n in IN);   // fanAnchors is a helper, not an effect
export const OUT_NAMES = ['erase', 'fanOut', 'undraw', 'disperse', 'zoom'].filter(n => EXITS[n]);

const ROOT = 'data-splash-root';

// Wrap the drawing (everything except <title>/<defs>) in one <g data-splash-root> so effects
// can transform the whole picture. Idempotent.
function rootOf(svg) {
  let g = svg.querySelector(`g[${ROOT}]`);
  if (g) return g;
  g = document.createElementNS('http://www.w3.org/2000/svg', 'g');
  g.setAttribute(ROOT, '');
  for (const n of [...svg.childNodes]) {
    if (n.nodeType === 1 && (n.localName === 'title' || n.localName === 'defs')) continue;
    g.appendChild(n);
  }
  svg.appendChild(g);
  return g;
}

// Collect everything an effect needs. Units are the svg's user units.
export function prepare(svg) {
  const root = rootOf(svg);
  const vb = svg.viewBox.baseVal;
  const box = { x: vb.x, y: vb.y, w: vb.width, h: vb.height };
  const items = [...root.querySelectorAll('path:not([data-splash-temp]):not([data-splash-temp] *)')].map((el, i) => {
    const b = el.getBBox();
    const stroked = el.getAttribute('stroke') !== 'none';
    return {
      el, i, stroked,
      len: stroked ? el.getTotalLength() : 0,
      op: parseFloat(el.getAttribute('opacity') ?? '1'),     // the drawing's own opacity: fade back TO this
      box: { x: b.x, y: b.y, w: b.width, h: b.height },
      cx: b.x + b.width / 2, cy: b.y + b.height / 2,
      top: b.y, bottom: b.y + b.height,
      // 0 at the top of the picture, 1 at the bottom (handy for staggering)
      ny: (b.y - box.y) / box.h, nx: (b.x + b.width / 2 - box.x) / box.w,
    };
  });
  return {
    svg, root, box, cx: box.x + box.w / 2, cy: box.y + box.h / 2,
    items, strokes: items.filter(t => t.stroked), fills: items.filter(t => !t.stroked),
  };
}

// Cancel running splash animations and drop any inline styles the effects set.
export function reset(svg) {
  const root = rootOf(svg);
  for (const el of [root, ...root.querySelectorAll('path')]) {
    for (const a of el.getAnimations()) a.cancel();
    el.removeAttribute('style');
  }
  // helpers an effect added for its own use (e.g. the fan's soft-edged mask) go away again
  for (const el of svg.querySelectorAll('[data-splash-temp]')) {
    for (const n of [el, ...el.querySelectorAll('*')]) for (const a of n.getAnimations()) a.cancel();
    el.remove();
  }
  root.removeAttribute('mask');
}

function bundle(animations) {
  const ends = animations.map(a => {
    const t = a.effect.getComputedTiming();
    return t.endTime;
  });
  return {
    animations,
    duration: Math.max(0, ...ends),
    // settles when every animation has finished OR been cancelled (e.g. animateOut interrupting an
    // entrance) — it never rejects, so callers can simply await it
    finished: Promise.allSettled(animations.map(a => a.finished)).then(() => undefined),
  };
}

const reduced = () =>
  typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;

// Hand-over points of the fan effects for a host animation, in CLIENT (viewport) pixels as well as
// svg user units, plus the default durations: { pivot, start, end, user: {...}, fanMs, fanOutMs }.
// Call it with the splash svg already laid out (it reads getScreenCTM()).
export function fanAnchors(svg, opts = {}) {
  const ctx = prepare(svg);
  const u = IN.fanAnchors(ctx);
  const m = svg.getScreenCTM();
  const toClient = q => (m ? new DOMPoint(q.x, q.y).matrixTransform(m) : q);
  const c = k => { const q = toClient(u[k]); return { x: q.x, y: q.y }; };
  const sp = opts.speed > 0 ? opts.speed : 1;
  return { pivot: c('pivot'), start: c('start'), end: c('end'), user: u, fanMs: 2600 / sp, fanOutMs: 1500 / sp };
}

export function animateIn(svg, name = 'draw', opts = {}) {
  reset(svg);
  const ctx = prepare(svg);
  if (reduced() && !opts.ignoreReducedMotion)
    return bundle([ctx.root.animate([{ opacity: 0 }, { opacity: 1 }], { duration: 300, fill: 'both' })]);
  const fx = IN[name];
  if (!fx) throw new Error(`unknown entrance "${name}", use one of ${IN_NAMES.join(', ')}`);
  const run = bundle(fx(ctx, opts));
  // Chrome keeps elements with held opacity/transform animations in compositing layers, which renders
  // the hairlines a touch softer than the static file. The end values equal the static drawing, so
  // once the entrance has played to the end, drop the animations and inline styles. (Skipped when it
  // was cancelled — e.g. by animateOut — or when the caller wants to keep them.)
  if (!opts.keepAnimations)
    run.finished.then(() => {
      if (run.animations.every(a => a.playState === 'finished')) reset(svg);
    });
  return run;
}

export function animateOut(svg, name = 'erase', opts = {}) {
  reset(svg);
  const ctx = prepare(svg);
  if (reduced() && !opts.ignoreReducedMotion)
    return bundle([ctx.root.animate([{ opacity: 1 }, { opacity: 0 }], { duration: 250, fill: 'both' })]);
  const fx = EXITS[name];
  if (!fx) throw new Error(`unknown exit "${name}", use one of ${OUT_NAMES.join(', ')}`);
  return bundle(fx(ctx, opts));
}

// ================================================================================================
// Loading loop — 扇面加载
// The landmarks take turns, one ~4 s cycle each, forever, until stop(). The meteor and the drawing
// are one continuous flow:
//   in  (分流): a meteor of a few fine gold strands (tiny bright heads, thin fading tails) flies in
//       from the left along the drawing's base; at the lower-left its strands split and turn into the
//       fan's first strokes — each head IS that stroke's pen tip, riding it to the stroke's end, where
//       the strand melts into the line it has drawn. The fan carries on unfolding to the lower-right.
//   hold: the finished pattern stays.
//   out (汇入): the fan folds away from the lower-left; on the last strokes to go (lower-right) a head
//       rides each one's cut, swallowing the line, turns at the base and the strands gather into a
//       meteor that flies off to the right — while the next landmark's meteor is already coming in.
//
//   const loader = createLoader(containerEl, { svgs: [svgText, svgText, ...] });
//   loader.start();
//   ...app ready...
//   await loader.stop();     // lets the running cycle finish, resolves once its meteor has left
//   loader.destroy();        // removes everything the loader added
//
// Every wait is an animation (not a timer), so the whole loop follows the document timeline, and the
// meteors read the fan's own stroke animations, so the heads stay exactly on the pen tips.
const LOADER = {
  fanSpeed: 1.5,          // fan 2600 ms -> ~1730 ms
  fanOutSpeed: 1.5,       // fanOut 1500 ms -> 1000 ms
  hold: 850,              // pattern held in full
  approach: 520,          // the meteor's flight from the left edge to the first stroke
  strands: 4,             // strands in a meteor (= strokes it flows into / out of)
  exitRun: 620,           // flight from the base at the lower-right off to the right
  overlap: 60,            // the next meteor sets off this long after the exit meteor turns onto the base
};

const NS = 'http://www.w3.org/2000/svg';
const waitFor = (ms) => document.documentElement.animate({}, { duration: Math.max(0, ms) }).finished.catch(() => {});

let loaderUid = 0;

// give every id in an svg's markup a unique suffix (and rewrite its references), so the loader's
// copy never collides with another copy of the same drawing elsewhere on the page — duplicate ids
// make url(#…) resolve to the first copy, and if that one is hidden its gradients don't paint
function uniquifyIds(markup, suffix) {
  const ids = [...markup.matchAll(/\bid="([^"]+)"/g)].map(m => m[1]);
  let out = markup;
  for (const id of ids) {
    const esc = id.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    out = out
      .replace(new RegExp(`\\bid="${esc}"`, 'g'), `id="${id}${suffix}"`)
      .replace(new RegExp(`url\\(#${esc}\\)`, 'g'), `url(#${id}${suffix})`)
      .replace(new RegExp(`href="#${esc}"`, 'g'), `href="#${id}${suffix}"`);
  }
  return out;
}

// --- reading a stroke's pen out of the fan / fanOut animation on it ----------------------------
// fan draws an A stroke as [0, s] (dashoffset = len + 1 - s) and an R stroke as [len - s, len]
// (dashoffset = s - len); fanOut keeps [s, len] (A, dashoffset = -s) or [0, len - s] (R,
// dashoffset = s). Returns { mode, track: [[ms from now, s], ...] } or null (not a pen stroke).
function penOf(el, len, reveal) {
  const a = el.getAnimations().find(x => x.effect && x.effect.getKeyframes().some(k => 'strokeDashoffset' in k));
  if (!a) return null;
  const kfs = a.effect.getKeyframes();
  if (kfs.some(k => 'strokeDasharray' in k)) return null;                   // a B stroke: skip
  const tm = a.effect.getComputedTiming(), delay = a.effect.getTiming().delay;
  const t0 = delay - (a.currentTime ?? 0);
  const off = kfs.map(k => parseFloat(k.strokeDashoffset));
  const mode = reveal ? (off[0] > 0 ? 'A' : 'R') : (off[off.length - 1] < 0 ? 'A' : 'R');
  const track = kfs.map((k, j) => {
    const o = off[j];
    const sv = reveal ? (mode === 'A' ? len + 1 - o : len + o) : (mode === 'A' ? -o : o);
    return [t0 + k.computedOffset * tm.duration, sv];
  });
  return { mode, track };
}

// time at which a track first reaches s (linear between keyframes); Infinity if never
function timeAt(track, s) {
  for (let i = 1; i < track.length; i++) {
    const [ta, sa] = track[i - 1], [tb, sb] = track[i];
    if (sb >= s && sa <= s) return sb === sa ? ta : ta + ((s - sa) / (sb - sa)) * (tb - ta);
  }
  return Infinity;
}

// points along a stroke in its pen direction (A: start -> end, R: end -> start), every ~step units
function strokePoints(el, len, mode, step) {
  const n = Math.max(6, Math.min(160, Math.ceil(len / step)));
  const pts = [];
  for (let k = 0; k <= n; k++) {
    const d = (len * k) / n, q = el.getPointAtLength(mode === 'A' ? d : len - d);
    pts.push([q.x, q.y]);
  }
  return pts;
}

const polyLen = pts => pts.reduce((a, p, i) => (i ? a + Math.hypot(p[0] - pts[i - 1][0], p[1] - pts[i - 1][1]) : 0), 0);
const quad = (a, c, b, n) => Array.from({ length: n }, (_, i) => {
  const t = (i + 1) / n, u = 1 - t;
  return [u * u * a[0] + 2 * u * t * c[0] + t * t * b[0], u * u * a[1] + 2 * u * t * c[1] + t * t * b[1]];
});

const cubic = (a, c1, c2, b, n) => Array.from({ length: n }, (_, i) => {
  const t = (i + 1) / n, u = 1 - t;
  return [0, 1].map(j => u * u * u * a[j] + 3 * u * u * t * c1[j] + 3 * u * t * t * c2[j] + t * t * t * b[j]);
});
const unit = (p, q) => { const dx = q[0] - p[0], dy = q[1] - p[1], l = Math.hypot(dx, dy) || 1; return [dx / l, dy / l]; };

// the drawing's base line (its lowest extent), user units
function baseUser(ctx) {
  let b = -Infinity;
  for (const t of ctx.items) b = Math.max(b, t.box.y + t.box.h);
  return b;
}

// one meteor strand riding `pts` (user units, inside the drawing's root group): a bright head and a
// tail of overlapping dashes that fades backwards; `sched` = [[ms from now, head distance], ...]
function strand(root, pts, sched, look) {
  const L = polyLen(pts), G = 2 * L + 400;
  const d = 'M' + pts.map(p => `${p[0].toFixed(2)} ${p[1].toFixed(2)}`).join('L');
  const layers = [
    // [dash length, stroke width, colour, opacity]
    [look.tail * 1.0, look.w, look.color, 0.16],
    [look.tail * 0.6, look.w, look.color, 0.3],
    [look.tail * 0.3, look.w * 1.1, look.color, 0.5],
    [0.01, look.glow, look.head, 0.22],
    [0.01, look.dot, look.head, 1],
  ];
  const t0 = sched[0][0], t1 = sched[sched.length - 1][0], dur = Math.max(1, t1 - t0);
  return layers.map(([dl, w, c, op]) => {
    const p = document.createElementNS(NS, 'path');
    p.setAttribute('data-splash-temp', '');
    p.setAttribute('d', d);
    p.setAttribute('fill', 'none');
    p.setAttribute('stroke', c);
    p.setAttribute('stroke-width', w);
    p.setAttribute('stroke-linecap', 'round');
    p.setAttribute('stroke-linejoin', 'round');
    p.setAttribute('opacity', op);
    p.style.strokeDasharray = `${dl} ${G}`;
    root.appendChild(p);
    // the dash [h - dl, h] ends at the head
    const kf = sched.map(([t, h]) => ({ offset: (t - t0) / dur, strokeDashoffset: `${(-(h - dl)).toFixed(2)}px` }));
    return p.animate(kf, { delay: t0, duration: dur, fill: 'both', easing: 'linear' });
  });
}

// meteor look in user units (px / current scale)
function lookFor(svg, color, head) {
  const k = (svg.getScreenCTM() || { a: 1 }).a || 1;
  return { color, head, w: 0.9 / k, dot: 2.3 / k, glow: 6 / k, tail: 120 / k };
}

// container-edge x (client px) -> user x on the line y (user)
function userX(svg, clientX, yUser) {
  const m = svg.getScreenCTM();
  const yc = new DOMPoint(0, yUser).matrixTransform(m).y;
  return new DOMPoint(clientX, yc).matrixTransform(m.inverse()).x;
}

// IN: strands fly in along the base and flow into the fan's first strokes (call right after fan
// has been created). Returns the animations.
function meteorIn(svg, ctx, cfg, look, leftClientX) {
  const R = 10 / ((svg.getScreenCTM() || { a: 1 }).a || 1);           // corner radius, ~10 px
  const lowY = ctx.box.y + ctx.box.h * 0.62;
  const cands = [];
  for (const t of ctx.strokes) {
    const pen = penOf(t.el, t.len, true);
    if (!pen || t.len < 3 * R) continue;
    const ts = timeAt(pen.track, 0);
    if (!isFinite(ts)) continue;
    const p0 = t.el.getPointAtLength(pen.mode === 'A' ? 0 : t.len);
    cands.push({ t, pen, ts, low: p0.y >= lowY });
  }
  cands.sort((a, b) => (b.low - a.low) || (a.ts - b.ts));
  const pick = cands.slice(0, cfg.strands);
  if (!pick.length) return [];
  const tStart = Math.max(0, Math.min(...pick.map(c => c.ts)) - cfg.approach);   // all strands leave together
  const base = baseUser(ctx), gap = 2.2 / ((svg.getScreenCTM() || { a: 1 }).a || 1);
  const anims = [];
  for (const [ci, c] of pick.entries()) {
    const { t, pen } = c;
    const dy = (ci - (pick.length - 1) / 2) * gap;
    const sp = strokePoints(t.el, t.len, pen.mode, 2.5 * R / 10 * 4);
    const P0 = sp[0];
    // the stroke from arc length R on; the approach runs on the drawing's base line (strands a hair
    // apart) and a cubic, tangent to the stroke, lifts each strand off the base into its stroke
    let acc = 0, k = 1;
    for (; k < sp.length && acc < R; k++) acc += Math.hypot(sp[k][0] - sp[k - 1][0], sp[k][1] - sp[k - 1][1]);
    const onStroke = sp.slice(k - 1), Q = onStroke[0];
    const T = unit(onStroke[0], onStroke[Math.min(onStroke.length - 1, 1)]);
    const rise = Math.max(0, base - Q[1]);
    const xc = Math.min(Q[0] - R, P0[0] - Math.max(R, 0.9 * rise));
    const yb = base + dy;
    const xL = userX(svg, leftClientX, yb);
    const a = [xc, yb], D = Math.hypot(Q[0] - a[0], Q[1] - a[1]);
    const curve = cubic(a, [a[0] + 0.45 * D, yb], [Q[0] - T[0] * 0.45 * D, Q[1] - T[1] * 0.45 * D], Q, 12);
    const pts = [[xL, yb], a, ...curve, ...onStroke.slice(1)];
    const La = a[0] - xL, Lc = polyLen([a, ...curve]);
    const L = polyLen(pts);
    // schedule: straight flight (ease-out into the corner), then glued to the pen tip
    const ts0 = c.ts, tR = timeAt(pen.track, R);
    const sched = [];
    const N = 14;
    for (let i = 0; i <= N; i++) {
      const u = i / N, e = 1 - Math.pow(1 - u, 1.6);                     // decelerating flight
      sched.push([tStart + (ts0 - tStart) * u, La * e]);
    }
    if (isFinite(tR) && tR > ts0) sched.push([tR, La + Lc]);
    for (const [tm, sv] of pen.track) if (tm > (isFinite(tR) ? tR : ts0) && sv > R) sched.push([tm, La + Lc + Math.min(sv, t.len) - R]);
    // after the pen stops, the tail slides into the head and the strand melts into the line
    const tEnd = sched[sched.length - 1][0];
    sched.push([tEnd + 260, L + look.tail + 2]);
    anims.push(...strand(ctx.root, pts, sched.sort((x, y) => x[0] - y[0]), look));
  }
  return anims;
}

// OUT: heads ride the cuts of the last strokes fanOut clears, turn onto the base and fly off right
// together (call right after fanOut has been created). Returns { anims, turnAt } (ms from now when
// the strands are on the base).
function meteorOut(svg, ctx, cfg, look, rightClientX) {
  const R = 10 / ((svg.getScreenCTM() || { a: 1 }).a || 1);
  const lowY = ctx.box.y + ctx.box.h * 0.62;
  const cands = [];
  for (const t of ctx.strokes) {
    const pen = penOf(t.el, t.len, false);
    if (!pen || t.len < 3 * R) continue;
    const tEnd = timeAt(pen.track, t.len - R);
    if (!isFinite(tEnd)) continue;
    const pz = t.el.getPointAtLength(pen.mode === 'A' ? t.len : 0);
    cands.push({ t, pen, tEnd, low: pz.y >= lowY });
  }
  cands.sort((a, b) => (b.low - a.low) || (b.tEnd - a.tEnd));
  const pick = cands.slice(0, cfg.strands);
  if (!pick.length) return { anims: [], turnAt: 0 };
  const tTurn = Math.max(...pick.map(c => c.tEnd));                      // all strands leave the base together
  const base = baseUser(ctx), gap = 2.2 / ((svg.getScreenCTM() || { a: 1 }).a || 1);
  const anims = [];
  for (const [ci, c] of pick.entries()) {
    const { t, pen } = c;
    const dy = (ci - (pick.length - 1) / 2) * gap;
    const sp = strokePoints(t.el, t.len, pen.mode, 2.5 * R / 10 * 4);
    const Pz = sp[sp.length - 1];
    let acc = 0, k = sp.length - 1;
    for (; k > 0 && acc < R; k--) acc += Math.hypot(sp[k][0] - sp[k - 1][0], sp[k][1] - sp[k - 1][1]);
    const onStroke = sp.slice(0, k + 1), Q = onStroke[onStroke.length - 1];
    const T = unit(onStroke[Math.max(0, onStroke.length - 2)], Q);
    const drop = Math.max(0, base - Q[1]);
    const yb = base + dy;
    const b = [Math.max(Q[0] + R, Pz[0] + Math.max(R, 0.9 * drop)), yb];
    const D = Math.hypot(b[0] - Q[0], b[1] - Q[1]);
    const corner = cubic(Q, [Q[0] + T[0] * 0.45 * D, Q[1] + T[1] * 0.45 * D], [b[0] - 0.45 * D, yb], b, 12);
    const xR = userX(svg, rightClientX, yb) + look.tail + 20;
    const pts = [...onStroke, ...corner, [xR, yb]];
    const Ls = polyLen(onStroke), L = polyLen(pts);
    // schedule: on the cut until arc length len - R, wait on the base for the other strands, then fly
    const sched = [];
    for (const [tm, sv] of pen.track) if (sv >= 0 && sv <= t.len - R) sched.push([tm, Math.min(sv, Ls)]);
    if (!sched.length || sched[0][1] > 0) sched.unshift([timeAt(pen.track, 0), 0]);
    const tR = timeAt(pen.track, t.len - R);
    sched.push([tR, Ls]);
    // round the corner while the others catch up, then accelerate away along the base
    const Lcor = polyLen([Q, ...corner]);
    sched.push([Math.max(tR + 1, tTurn), Ls + Lcor]);
    const N = 14;
    for (let i = 1; i <= N; i++) {
      const u = i / N, e = Math.pow(u, 1.7);                                // accelerating flight
      sched.push([Math.max(tR + 1, tTurn) + cfg.exitRun * u, Ls + Lcor + (L - Ls - Lcor + look.tail) * e]);
    }
    anims.push(...strand(ctx.root, pts, sched.sort((x, y) => x[0] - y[0]), look));
  }
  return { anims, turnAt: tTurn };
}

export function createLoader(container, opts = {}) {
  const cfg = { ...LOADER, ...(opts.timing || {}) };
  const color = opts.color || '#A8834A', head = opts.headColor || '#F3E3BE';
  const svgs = opts.svgs || [];
  if (!svgs.length) throw new Error('createLoader: pass opts.svgs, the svg markup of the landmarks');
  const uid = `nju-ld-${++loaderUid}`;
  if (getComputedStyle(container).position === 'static') container.style.position = 'relative';
  container.style.overflow = 'hidden';

  // stage: the drawings, all bottom-aligned in one box so the meteor track is the same height;
  // the meteors are drawn inside each drawing's svg (overflow visible), clipped by the container
  const stage = document.createElement('div');
  stage.setAttribute('data-nju-loader', '');
  Object.assign(stage.style, {
    position: 'absolute', left: '50%', top: '50%', transform: 'translate(-50%, -50%)',
    width: opts.width || 'min(72%, 760px)', aspectRatio: String(opts.aspect || 2.2), pointerEvents: 'none',
  });
  const slots = svgs.map((markup, k) => {
    const slot = document.createElement('div');
    Object.assign(slot.style, { position: 'absolute', inset: '0', visibility: 'hidden' });
    slot.innerHTML = uniquifyIds(markup, `-${uid}-${k}`);
    const svg = slot.querySelector('svg');
    svg.removeAttribute('width'); svg.removeAttribute('height');
    svg.setAttribute('preserveAspectRatio', 'xMidYMax meet');      // uniform scale, bottom-aligned
    Object.assign(svg.style, { width: '100%', height: '100%', display: 'block', overflow: 'visible' });
    if (opts.color) svg.style.color = opts.color;
    stage.appendChild(slot);
    return { slot, svg };
  });
  container.appendChild(stage);

  const edges = () => { const b = container.getBoundingClientRect(); return [b.left - 20, b.right + 20]; };

  let running = false, stopping = false, destroyed = false, loopDone = null, index = opts.startIndex || 0;
  const NOOP = { done: Promise.resolve() };
  const settle = anims => Promise.allSettled(anims.map(a => a.finished));

  // one landmark; resolves (as { done }) when the next cycle may set off — `done` settles once this
  // cycle has fully left (its meteor off-screen, its drawing cleared)
  async function cycle(k) {
    const s = slots[k];
    const turn = (s.turn = (s.turn || 0) + 1);
    const { slot, svg } = s;
    const [left, right] = edges();
    // fan, delayed so the meteor has time to fly in; meteor strands created in the same instant
    const fin = animateIn(svg, 'fan', { speed: cfg.fanSpeed, delay: cfg.approach + 40, ignoreReducedMotion: true });
    slot.style.visibility = 'visible';
    const ctx = prepare(svg), look = lookFor(svg, color, head);
    meteorIn(svg, ctx, cfg, look, left);
    await fin.finished;
    if (destroyed) return NOOP;
    await waitFor(cfg.hold);
    if (destroyed) return NOOP;
    const fo = animateOut(svg, 'fanOut', { speed: cfg.fanOutSpeed, ignoreReducedMotion: true });
    const ctx2 = prepare(svg);
    const out = meteorOut(svg, ctx2, cfg, lookFor(svg, color, head), right);
    const done = Promise.all([settle(out.anims), fo.finished]).then(() => {
      if (s.turn !== turn || destroyed) return;            // a newer cycle owns this drawing now
      slot.style.visibility = 'hidden';
      reset(svg);
    });
    await waitFor(out.turnAt + cfg.overlap);
    return { done };
  }

  // reduced motion: a quiet cross-fade between the static drawings, no meteors
  async function quietCycle(k) {
    const { slot } = slots[k];
    slot.style.visibility = 'visible';
    await slot.animate([{ opacity: 0 }, { opacity: 1 }], { duration: 400, fill: 'both' }).finished.catch(() => {});
    await waitFor(1800);
    await slot.animate([{ opacity: 1 }, { opacity: 0 }], { duration: 400, fill: 'both' }).finished.catch(() => {});
    slot.style.visibility = 'hidden';
    return NOOP;
  }

  async function loop() {
    const quiet = reduced() && !opts.ignoreReducedMotion;
    const pending = [];
    while (!stopping && !destroyed) {
      try {
        const r = await (quiet ? quietCycle : cycle)(index % slots.length);
        pending.push(r.done);
      } catch (e) {
        if (!destroyed) console.error('nju loader:', e);
        break;
      }
      index++;
    }
    await Promise.allSettled(pending);
    running = false;
  }

  return {
    // start the loop (idempotent)
    start() {
      if (running) return this;
      running = true; stopping = false;
      loopDone = loop();
      return this;
    },
    // finish the running cycle (its meteor leaves to the right), then resolve
    stop() {
      stopping = true;
      return loopDone || Promise.resolve();
    },
    // remove everything immediately
    destroy() {
      stopping = true; destroyed = true;
      for (const { svg } of slots) reset(svg);
      stage.remove();
    },
    get index() { return index % slots.length; },
    timing: cfg,
  };
}
