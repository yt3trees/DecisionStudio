/* Decision Studio — Shared helpers for image & scanned PDF reading, OCR language-pack guidance,
   and original image / PDF page previews across Home, Ask, Pipeline (Use/Edit), and Profile screens. */
(() => {
  const IMAGE_RE = /\.(png|jpe?g|webp|bmp|gif|tiff?)$/i;
  const PDF_RE = /\.pdf$/i;
  const EXTRACT_RE = /\.(png|jpe?g|webp|bmp|gif|tiff?|pdf|docx|docm|xlsx|xlsm)$/i;

  const isJa = () => (typeof getLang === 'function' ? getLang() : 'en') === 'ja';
  const escHtml = s => (typeof esc === 'function' ? esc(s) : String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])));

  let ocrStatusPromise = null;

  function isImage(name) { return IMAGE_RE.test(String(name || '')); }
  function isPdf(name) { return PDF_RE.test(String(name || '')); }
  function isPreviewable(name) { return isImage(name) || isPdf(name); }
  function isExtractable(name) { return EXTRACT_RE.test(String(name || '')); }

  async function toBase64(file) {
    const bytes = new Uint8Array(await file.arrayBuffer());
    let binary = '';
    for (let i = 0; i < bytes.length; i += 0x8000) {
      binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
    }
    return btoa(binary);
  }

  function currentAiChoice() {
    const backend = document.getElementById('chatBackend')?.value || '';
    const model = document.getElementById('chatModel')?.value || '';
    const engine = backend === 'copilot' ? 'copilot' : 'claude';
    return { engine, model: model || null };
  }

  function getOcrStatus(force = false) {
    if (!ocrStatusPromise || force) {
      ocrStatusPromise = fetch('/api/ocr/status')
        .then(r => (r.ok ? r.json() : null))
        .catch(() => null);
    }
    return ocrStatusPromise;
  }

  async function extractFile(file, opts = {}) {
    const data = await toBase64(file);
    const defaultMode = (typeof IS_MAC !== 'undefined' && IS_MAC) ? 'ai' : 'local';
    const mode = opts.imageReadMode || defaultMode;
    const ai = mode === 'ai' ? currentAiChoice() : { engine: null, model: null };
    const res = await fetch('/api/documents/extract', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        name: file.name,
        data,
        imageReadMode: mode,
        imageAiEngine: opts.imageAiEngine || ai.engine,
        imageAiModel: opts.imageAiModel || ai.model
      })
    });
    const body = await res.json().catch(() => null);
    if (!res.ok) throw new Error(body?.error || ('HTTP ' + res.status));
    return body;
  }

  /**
   * Renders an OCR warning banner when the local Windows OCR Japanese language pack is missing,
   * showing BOTH Windows setup steps and a one-click AI fallback suggestion.
   */
  function warningBannerHtml(code, opts = {}) {
    if (!code) return '';
    const ja = isJa();
    const fallbackBtn = opts.fallbackAttr
      ? `<button type="button" class="btn btn-default btn-sm ai-mark" ${opts.fallbackAttr}>${escHtml(opts.fallbackLabel || (ja ? 'AI で読み直す (Claude / Copilot)' : 'Re-read with AI (Claude / Copilot)'))}</button>`
      : '';
    if (code === 'ocr_unavailable') {
      const mac = typeof IS_MAC !== 'undefined' && IS_MAC;
      const title = mac
        ? (ja ? 'ローカル OCR は macOS では利用できません' : 'Local Windows OCR is not available on macOS')
        : (ja ? 'ローカル OCR を利用できません' : 'Local OCR is unavailable on this system');
      const detail = mac
        ? (ja ? 'macOS で画像やスキャン PDF を読み取るには、AI 読み取り (Claude Code / GitHub Copilot) を利用してください。' : 'To read images and scanned PDFs on macOS, switch to AI reading (Claude Code / GitHub Copilot).')
        : (ja ? 'この環境ではローカル OCR が利用できません。画像やスキャン PDF を読み取るには、AI 読み取り (Claude Code / GitHub Copilot) に切り替えてください。' : 'Local OCR is not available on this OS. Switch to AI reading (Claude Code / GitHub Copilot) to read images and scanned PDFs.');
      return `<div class="ocr-warn-banner" role="status">
        <div class="ocr-warn-head"><strong>${escHtml(title)}</strong>${fallbackBtn}</div>
        <p>${escHtml(detail)}</p>
      </div>`;
    }
    if (code === 'ocr_no_japanese_pack') {
      const mac = typeof IS_MAC !== 'undefined' && IS_MAC;
      const title = mac
        ? (ja ? 'ローカル OCR は macOS では利用できません' : 'Local Windows OCR is not available on macOS')
        : (ja ? 'Windows の日本語 OCR 言語パックが見つかりませんでした' : 'Windows Japanese OCR language pack is not installed');
      const detail = mac
        ? (ja ? 'macOS で画像やスキャン PDF を読み取るには、AI 読み取り (Claude Code / GitHub Copilot) を利用してください。' : 'To read images and scanned PDFs on macOS, switch to AI reading (Claude Code / GitHub Copilot).')
        : (ja ? '日本語の文字が正しく読み取れない場合があります。次のいずれかで対応できます。' : 'Japanese text in images may not be read accurately. You can resolve this in either way:');
      const step1 = mac
        ? (ja ? 'AI 読み取りに切り替える: 既存の Claude Code / GitHub Copilot で日本語や表を精密に読み取る' : 'Switch to AI reading: use your existing Claude Code / GitHub Copilot to read text and tables accurately.')
        : (ja ? 'Windows で追加する (無料・ローカル): 「設定」>「時刻と言語」>「言語と地域」>「日本語」の「…」>「言語のオプション」>「光学式文字認識 (OCR)」をインストールして再実行' : 'Install on Windows (free, local): Settings > Time & language > Language & region > Japanese > Language options > Optical character recognition, then re-run.');
      const step2 = mac
        ? ''
        : (ja ? 'AI 読み取りに切り替える: 既存の Claude Code / GitHub Copilot で表や日本語を精密に読み取る' : 'Switch to AI reading: use your existing Claude Code / GitHub Copilot to read Japanese text and tables accurately.');
      return `<div class="ocr-warn-banner" role="status">
        <div class="ocr-warn-head"><strong>${escHtml(title)}</strong>${fallbackBtn}</div>
        <p>${escHtml(detail)}</p>
        <ul><li>${escHtml(step1)}</li>${step2 ? `<li>${escHtml(step2)}</li>` : ''}</ul>
      </div>`;
    }
    const generic = ja ? `画像読み取りの注意: ${code}` : `Image reading notice: ${code}`;
    return `<div class="ocr-warn-banner" role="status"><div class="ocr-warn-head"><strong>${escHtml(generic)}</strong>${fallbackBtn}</div></div>`;
  }

  /**
   * Renders a preview card for an image or PDF. Call mountPreviews(container) after innerHTML update.
   */
  function previewBoxHtml(url, fileName, opts = {}) {
    if (!url || !isPreviewable(fileName)) return '';
    const ja = isJa();
    const pdf = isPdf(fileName);
    const open = opts.open !== false;
    const title = opts.title || (pdf
      ? (ja ? '元の PDF プレビュー' : 'Original PDF preview')
      : (ja ? '元の画像プレビュー' : 'Original image preview'));
    const zoomHint = ja ? 'クリックで拡大' : 'Click to zoom';
    return `<details class="img-preview-box" data-preview-url="${escHtml(url)}" data-preview-pdf="${pdf ? '1' : '0'}" data-preview-name="${escHtml(fileName)}" data-preview-page="1" ${open ? 'open' : ''}>
      <summary class="img-preview-summary">
        <span>${escHtml(title)}</span>
        <span class="img-preview-meta muted small">${escHtml(fileName)}</span>
      </summary>
      <div class="img-preview-body">
        ${pdf ? `<div class="img-preview-pager hidden">
          <button type="button" class="btn btn-ghost btn-sm" data-preview-act="prev" disabled>◀</button>
          <span class="img-preview-page mono small">1 / 1</span>
          <button type="button" class="btn btn-ghost btn-sm" data-preview-act="next" disabled>▶</button>
        </div>` : ''}
        <div class="img-preview-stage">
          <span class="img-preview-loading muted small">${escHtml(ja ? '読み込み中…' : 'Loading…')}</span>
          <img class="img-preview-img hidden" alt="${escHtml(fileName)}" title="${escHtml(zoomHint)}" />
        </div>
      </div>
    </details>`;
  }

  function openLightbox(src, caption) {
    let dialog = document.getElementById('imagePreviewLightbox');
    if (!dialog) {
      dialog = document.createElement('div');
      dialog.id = 'imagePreviewLightbox';
      dialog.className = 'img-lightbox hidden';
      dialog.innerHTML = `<div class="img-lightbox-backdrop"></div>
        <div class="img-lightbox-inner" role="dialog" aria-modal="true">
          <div class="img-lightbox-bar">
            <span class="img-lightbox-caption mono small"></span>
            <button type="button" class="btn btn-ghost btn-sm img-lightbox-close" aria-label="Close">✕</button>
          </div>
          <div class="img-lightbox-canvas"><img alt="" /></div>
        </div>`;
      dialog.addEventListener('click', e => {
        if (e.target.classList.contains('img-lightbox-backdrop') || e.target.closest('.img-lightbox-close')) {
          dialog.classList.add('hidden');
        }
      });
      document.addEventListener('keydown', e => {
        if (e.key === 'Escape' && !dialog.classList.contains('hidden')) dialog.classList.add('hidden');
      });
      document.body.appendChild(dialog);
    }
    dialog.querySelector('.img-lightbox-caption').textContent = caption || '';
    const img = dialog.querySelector('.img-lightbox-canvas img');
    img.src = src;
    img.alt = caption || '';
    dialog.classList.remove('hidden');
  }

  async function loadPreviewBox(box, page = 1) {
    const baseUrl = box.dataset.previewUrl;
    if (!baseUrl) return;
    const isPdfBox = box.dataset.previewPdf === '1';
    const img = box.querySelector('.img-preview-img');
    const loading = box.querySelector('.img-preview-loading');
    const pager = box.querySelector('.img-preview-pager');
    const pageLabel = box.querySelector('.img-preview-page');
    const prevBtn = box.querySelector('[data-preview-act="prev"]');
    const nextBtn = box.querySelector('[data-preview-act="next"]');
    const reqId = String((Number(box.dataset.previewReq || '0') + 1));
    box.dataset.previewReq = reqId;
    box.dataset.previewPage = String(page);

    if (loading) {
      loading.textContent = isJa() ? '読み込み中…' : 'Loading…';
      loading.classList.remove('hidden');
    }
    if (img) img.classList.add('hidden');

    const sep = baseUrl.includes('?') ? '&' : '?';
    const fullUrl = isPdfBox ? `${baseUrl}${sep}page=${page}` : baseUrl;

    try {
      const res = await fetch(fullUrl);
      if (box.dataset.previewReq !== reqId) return;
      if (!res.ok) throw new Error('HTTP ' + res.status);
      const total = Number(res.headers.get('X-Total-Pages') || '1') || 1;
      const blob = await res.blob();
      if (box.dataset.previewReq !== reqId) return;
      if (box._blobUrl) URL.revokeObjectURL(box._blobUrl);
      const blobUrl = URL.createObjectURL(blob);
      box._blobUrl = blobUrl;
      if (img) {
        img.src = blobUrl;
        img.classList.remove('hidden');
      }
      if (loading) loading.classList.add('hidden');
      if (isPdfBox && pager && pageLabel) {
        box.dataset.previewTotal = String(total);
        pager.classList.toggle('hidden', total <= 1);
        pageLabel.textContent = `${page} / ${total}`;
        if (prevBtn) prevBtn.disabled = page <= 1;
        if (nextBtn) nextBtn.disabled = page >= total;
      }
    } catch {
      if (box.dataset.previewReq !== reqId) return;
      if (loading) {
        loading.textContent = isJa() ? 'プレビューを読み込めませんでした' : 'Could not load preview';
        loading.classList.remove('hidden');
      }
    }
  }

  function mountPreviews(root) {
    if (!root) return;
    root.querySelectorAll('.img-preview-box[data-preview-url]').forEach(box => {
      if (box.dataset.previewBound === '1') return;
      box.dataset.previewBound = '1';
      box.addEventListener('toggle', () => {
        if (box.open && !box.dataset.previewReq) loadPreviewBox(box, 1);
      });
      box.addEventListener('click', e => {
        const act = e.target.closest?.('[data-preview-act]')?.dataset.previewAct;
        if (act === 'prev' || act === 'next') {
          e.preventDefault();
          const cur = Number(box.dataset.previewPage || '1');
          const total = Number(box.dataset.previewTotal || '1');
          const next = act === 'prev' ? Math.max(1, cur - 1) : Math.min(total, cur + 1);
          if (next !== cur) loadPreviewBox(box, next);
          return;
        }
        const img = e.target.closest?.('.img-preview-img');
        if (img && img.src) {
          const page = box.dataset.previewPdf === '1' ? ` (p.${box.dataset.previewPage || 1})` : '';
          openLightbox(img.src, (box.dataset.previewName || '') + page);
        }
      });
      if (box.open) loadPreviewBox(box, 1);
    });
  }

  window.imageUi = {
    isImage,
    isPdf,
    isPreviewable,
    isExtractable,
    toBase64,
    currentAiChoice,
    getOcrStatus,
    extractFile,
    warningBannerHtml,
    previewBoxHtml,
    mountPreviews,
    openLightbox
  };
})();
