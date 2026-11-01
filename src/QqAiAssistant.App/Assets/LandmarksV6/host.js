import { createLoader } from './splash/nju-splash.js';

// Wrapper only: the supplied module and SVG contents are never rewritten.
const order = ['beidalou', 'nandaxing', 'duxia', 'suzhou'];
const splashEl = document.getElementById('splash');
let loader;
let finishTask;
let destroyed = false;
let errors = 0;
const notify = value => window.chrome?.webview?.postMessage(value);
const fail = () => { errors++; notify({type:'failed', errors}); };
window.addEventListener('error', fail);
window.addEventListener('unhandledrejection', fail);
const originalError = console.error.bind(console);
console.error = (...args) => { originalError(...args); fail(); };

const ready = (async () => {
  const svgs = await Promise.all(order.map(async name => {
    const response = await fetch(`./svg/nju-${name}.svg`, {credentials:'omit'});
    if (!response.ok) throw new Error('Bundled landmark unavailable');
    return response.text();
  }));
  if (destroyed) return;
  loader = createLoader(splashEl, {svgs, color:'#A8834A', startIndex:0,
    width:'min(72%, 760px, calc((100vh - 24px) * 2.2))'}).start();
  notify({type:'ready', first:order[0], order});
})();
ready.catch(fail);

function destroy() {
  destroyed = true;
  loader?.destroy();
  splashEl.remove();
}

window.splashHost = {
  ready,
  finish() {
    return finishTask ??= (async () => {
      await ready;
      if (destroyed) return;
      if (errors) { destroy(); return; }
      await loader.stop();
      destroy();
      notify({type:'finished', errors, remaining:document.querySelectorAll('[data-nju-loader],[data-splash-temp]').length});
    })().catch(() => { fail(); destroy(); });
  },
  destroy,
  get diagnostics() { return {errors, destroyed, index:loader?.index, order, remaining:document.querySelectorAll('[data-nju-loader],[data-splash-temp]').length}; }
};
