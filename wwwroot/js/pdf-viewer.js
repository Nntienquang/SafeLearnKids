/* SafeLearn Kids · lesson PDFs rendered inside the page with PDF.js.
   The child never leaves the lesson, so the study-time heartbeat keeps counting while they read.
   Pages are drawn when scrolled into view; PDF scripts never run (isEvalSupported:false, no viewer scripting). */
const BASE = '/vendor/pdfjs-4.10.38/';
let library = null;

async function pdfjs() {
  if (!library) {
    library = await import(BASE + 'pdf.min.mjs');
    library.GlobalWorkerOptions.workerSrc = BASE + 'pdf.worker.min.mjs';
  }
  return library;
}

function button(label, text) {
  const b = document.createElement('button');
  b.type = 'button';
  b.className = 'sl-btn sl-btn-sm';
  b.setAttribute('aria-label', label);
  b.textContent = text;
  return b;
}

async function mount(box) {
  const url = box.dataset.pdf;
  const status = box.querySelector('[data-pdf-status]');
  const pages = box.querySelector('[data-pdf-pages]');
  const bar = box.querySelector('[data-pdf-bar]');
  try {
    const lib = await pdfjs();
    const doc = await lib.getDocument({ url, isEvalSupported: false, enableXfa: false }).promise;
    const count = Math.min(doc.numPages, 80);
    // Zoom in whole steps of 20%, so repeated clicks do not pile up rounding errors (BUG-082).
    let step = 5;
    let zoom = 1;
    status.textContent = doc.numPages + ' trang' + (doc.numPages > count ? ' (hiển thị ' + count + ' trang đầu)' : '');
    const slots = [];
    const draw = async (slot) => {
      // A viewer inside a closed <details> has no width yet: draw it when it is shown.
      if (!pages.clientWidth) return;
      const want = zoom;
      if (slot.task) { slot.task.cancel(); slot.task = null; }
      const page = await doc.getPage(slot.number);
      if (want !== zoom) return;
      const base = page.getViewport({ scale: 1 });
      const width = Math.max(240, pages.clientWidth - 8) * want;
      const viewport = page.getViewport({ scale: width / base.width });
      const ratio = window.devicePixelRatio || 1;
      const canvas = document.createElement('canvas');
      canvas.width = Math.floor(viewport.width * ratio);
      canvas.height = Math.floor(viewport.height * ratio);
      canvas.style.width = Math.floor(viewport.width) + 'px';
      canvas.style.height = Math.floor(viewport.height) + 'px';
      canvas.setAttribute('role', 'img');
      canvas.setAttribute('aria-label', 'Trang ' + slot.number);
      // A quicker zoom click cancels the older render, which must not paint over the newer one.
      const task = page.render({ canvasContext: canvas.getContext('2d'), viewport, transform: ratio !== 1 ? [ratio, 0, 0, ratio, 0, 0] : null });
      slot.task = task;
      try { await task.promise; } catch (error) { if (error && error.name === 'RenderingCancelledException') return; throw error; }
      if (slot.task !== task || want !== zoom) return;
      slot.task = null;
      slot.el.replaceChildren(canvas);
      slot.drawn = want;
    };
    if ('ResizeObserver' in window) {
      let last = pages.clientWidth;
      new ResizeObserver(() => { const w = pages.clientWidth; if (w && !last) redraw(); last = w; }).observe(pages);
    }
    const watcher = new IntersectionObserver((entries) => {
      entries.forEach((entry) => {
        const slot = slots.find((item) => item.el === entry.target);
        if (entry.isIntersecting && slot && slot.drawn !== zoom) draw(slot).catch(() => { slot.el.textContent = 'Không vẽ được trang ' + slot.number; });
      });
    }, { root: pages, rootMargin: '400px 0px' });
    for (let number = 1; number <= count; number++) {
      const el = document.createElement('div');
      el.className = 'pdf-page';
      el.textContent = 'Trang ' + number;
      pages.appendChild(el);
      const slot = { number, el, drawn: 0, task: null };
      slots.push(slot);
      watcher.observe(el);
    }
    const redraw = () => slots.forEach((slot) => { slot.drawn = 0; watcher.unobserve(slot.el); watcher.observe(slot.el); });
    const smaller = button('Thu nhỏ', '−');
    const bigger = button('Phóng to', '+');
    const full = button('Xem toàn màn hình', '⛶ Toàn màn hình');
    smaller.addEventListener('click', () => { step = Math.max(3, step - 1); zoom = step / 5; redraw(); });
    bigger.addEventListener('click', () => { step = Math.min(12, step + 1); zoom = step / 5; redraw(); });
    // Fullscreen stays inside this page, so the lesson keeps counting study time.
    // Browsers without fullscreen for a page element (iPhone Safari) do not get a button that does nothing (BUG-027).
    const enter = box.requestFullscreen || box.webkitRequestFullscreen;
    const current = () => document.fullscreenElement || document.webkitFullscreenElement;
    full.addEventListener('click', () => {
      if (current() === box) (document.exitFullscreen || document.webkitExitFullscreen).call(document);
      else Promise.resolve(enter.call(box)).then(() => setTimeout(redraw, 200)).catch(() => {});
    });
    // Only this viewer's own fullscreen matters: another PDF or a YouTube player going fullscreen is left alone.
    let wasFull = false;
    const changed = () => {
      const now = current() === box;
      if (wasFull && !now) setTimeout(redraw, 200);
      wasFull = now;
    };
    document.addEventListener('fullscreenchange', changed);
    document.addEventListener('webkitfullscreenchange', changed);
    bar.append(smaller, bigger);
    if (enter) bar.append(full);
    box.dataset.ready = 'true';
  } catch (error) {
    // Old browsers or a damaged file: fall back to the browser's own viewer, still inside the page.
    status.textContent = 'Trình xem chưa mở được tài liệu, đang dùng trình xem của trình duyệt.';
    const frame = document.createElement('iframe');
    frame.src = url;
    frame.title = box.dataset.title || 'Tài liệu';
    frame.className = 'pdf-frame';
    pages.replaceChildren(frame);
    box.dataset.ready = 'fallback';
  }
}

document.querySelectorAll('[data-pdf]').forEach((box) => { mount(box); });
