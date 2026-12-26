/* 時刻はすべて小節で書く (1 小節 = 0.5535 秒 × 4 拍)。renderFrame(秒) がその瞬間の絵を作るので、何度描いても同じになる。 */
const BAR = .5535 * 4, START = .095, END = 76;
const sec = b => START + b * BAR, $ = s => document.querySelector(s), $$ = s => [...document.querySelectorAll(s)];
const clamp = x => Math.max(0, Math.min(1, x)), mix = (a, b, k) => a + (b - a) * k;
const out = x => 1 - (1 - x) ** 4, soft = x => x < .5 ? 4 * x ** 3 : 1 - (-2 * x + 2) ** 3 / 2, sine = x => .5 - Math.cos(Math.PI * x) / 2;
const back = x => 1 + 2.1 * (x - 1) ** 3 + 1.1 * (x - 1) ** 2;
const seg = (b, a, z, ease = soft) => ease(clamp((b - a) / (z - a)));
/* 折れ線の動き: [[小節, 値...], ...]。値の間は soft でつなぐ。 */
const path = (b, keys, ease = soft) => {
  let i = keys.findIndex(k => b < k[0]);
  if (i === 0) return keys[0].slice(1);
  if (i < 0) return keys[keys.length - 1].slice(1);
  const p = keys[i - 1], n = keys[i], k = seg(b, p[0], n[0], ease);
  return p.slice(1).map((v, j) => mix(v, n[j + 1], k));
};
const rand = (n => () => (n = n * 16807 % 2147483647) / 2147483647)(20261226);
const CUES = window.CUES = []; // 効果音: { t: 秒, kind, v }
const cue = (b, kind, v = 1) => CUES.push({ t: +sec(b).toFixed(4), kind, v });

/* ---------- 1,000 枚のカード ---------- */
const N = 1000, COLS = 40, PX = 42, PY = 26.4, GX = 960, GY = 590, HOME = 12 * COLS + 20;
const cv = $('#tiles'), DPR = window.devicePixelRatio || 1; cv.width = 1920 * DPR; cv.height = 1080 * DPR;
const g = cv.getContext('2d');
const tiles = Array.from({ length: N }, (_, i) => ({ i, c: i % COLS, r: Math.floor(i / COLS), jit: rand(), spin: rand() }));
{ // 迷った 63 件。最初の 1 枚は選ばない。
  const picks = new Set(); while (picks.size < 63) { const i = Math.floor(rand() * N); if (i !== HOME) picks.add(i); }
  let a = 0, y = 0; tiles.forEach(x => { x.you = picks.has(x.i); x.k = x.you ? y++ : a++; });
}
/* 近い順に声を割り当てる: 中央が最初の 1 枚。 */
[...tiles].sort((a, b) => Math.hypot((a.c - 20) * 1.6, a.r - 12) - Math.hypot((b.c - 20) * 1.6, b.r - 12)).forEach((x, n) => { x.text = VOICES[n % VOICES.length]; x.far = n; });
const zoomAt = b => Math.exp(mix(Math.log(25), 0, seg(b, .55, 2.95, x => mix(sine(x), soft(x), .35))));
const waveAt = x => 4.08 + 1.5 * ((x.r + x.c / COLS) / 25) + .1 * x.jit; // この小節で答えが付く
const LOGO = { x: 960, y: 340, s: 300 };
const colours = { plain: [255, 255, 255], done: [44, 105, 173], you: [255, 196, 46] };
const blend = (a, b, k) => `rgb(${a.map((v, i) => Math.round(mix(v, b[i], k))).join()})`;
const round = (x, y, w, h, r) => { g.beginPath(); g.roundRect(x, y, w, h, r); g.fill(); };

function wrap(text, width) { // g.font を決めてから呼ぶ
  const lines = []; let line = '';
  for (const ch of text) { if (g.measureText(line + ch).width > width && !'、。」?!'.includes(ch)) { lines.push(line); line = ''; } line += ch; }
  return [...lines, line];
}

function tilePlace(x, b) {
  const z = zoomAt(b), cx = GX, cy = mix(600, GY, seg(b, .8, 2.9));
  // カメラは最初の 1 枚の中心から、全体の中心へ移る。
  const fx = mix((20 - 19.5) * PX, 0, seg(b, .8, 2.9)), fy = 0;
  let X = cx + ((x.c - 19.5) * PX - fx) * z, Y = cy + ((x.r - 12) * PY - fy) * z, w = 38 * z, h = 22.6 * z, a = 1, rot = 0;
  // 分かれる: 青は左に詰まり、黄は右で大きくなる。
  const s = seg(b, 6 + .16 * x.jit, 6.42 + .16 * x.jit, soft);
  if (s > 0) {
    const L = x.you ? [1350 + x.k % 7 * 68, 322 + Math.floor(x.k / 7) * 67.5, 58, 57] : [140 + Math.floor(x.k / 25) * 29.6, 304 + x.k % 25 * 25.2, 25, 21];
    X = mix(X, L[0], s); Y = mix(Y, L[1], s) - Math.sin(s * Math.PI) * (x.you ? 90 : 14); w = mix(w, L[2], s); h = mix(h, L[3], s);
  }
  // ロゴになる: 青は四角いタイルに、黄は言葉の下の線に集まる。
  const m = seg(b, 7.72 + .3 * x.jit, 8.12 + .3 * x.jit, soft);
  if (m > 0) {
    const L = x.you ? [670 + (x.k + .5) * 580 / 63, 789, 580 / 63 + .8, 22] : [LOGO.x - 150 + (x.k % 31 + .5) * 300 / 31, LOGO.y - 150 + (Math.min(29, Math.floor(x.k / 31)) + .5) * 10, 300 / 31 + .6, 10.6];
    const swirl = Math.sin(m * Math.PI) * 210;
    X = mix(X, L[0], m) + Math.cos(x.spin * 6.28) * swirl; Y = mix(Y, L[1], m) + Math.sin(x.spin * 6.28) * swirl * .7; w = mix(w, L[2], m); h = mix(h, L[3], m); rot = Math.sin(m * Math.PI) * (x.spin - .5) * 3;
  }
  return { X, Y, w, h, a, rot, z, m };
}

/* 最後: 画面の外から戻ってきて、もう一度ロゴになる。 */
function returnPlace(x, b) {
  const m = seg(b, 31.02 + .42 * x.jit, 31.55 + .43 * x.jit, soft), ang = x.spin * 6.283, R = mix(1250, 0, m);
  const L = x.you ? [670 + (x.k + .5) * 580 / 63, 789, 580 / 63 + .8, 22] : [LOGO.x - 150 + (x.k % 31 + .5) * 300 / 31, LOGO.y - 150 + (Math.min(29, Math.floor(x.k / 31)) + .5) * 10, 300 / 31 + .6, 10.6];
  return { X: L[0] + Math.cos(ang + (1 - m) * 1.4) * R, Y: L[1] + Math.sin(ang + (1 - m) * 1.4) * R, w: mix(30, L[2], m), h: mix(20, L[3], m), rot: (1 - m) * (x.spin - .5) * 5, m };
}

function drawTiles(b) {
  g.setTransform(DPR, 0, 0, DPR, 0, 0); g.clearRect(0, 0, 1920, 1080);
  const again = b > 31;
  if (b > 9.9 && !again) return;
  let answered = 0;
  for (const x of tiles) {
    const p = again ? returnPlace(x, b) : tilePlace(x, b);
    const k = again ? 1 : seg(b, waveAt(x), waveAt(x) + .1, x => x);
    if (k > .5) answered++;
    if (p.X < -p.w || p.X > 1920 + p.w || p.Y < -p.h || p.Y > 1080 + p.h) continue;
    if (!again && p.m >= 1 && b > 8.62 && !x.you) continue; // ロゴの絵に替わった
    if (again && b > 32.02 && !x.you) continue;
    let fade = again || x.i === HOME ? 1 : seg(b, .62 + .4 * x.jit, 1.02 + .4 * x.jit, v => v); // 最初は 1 枚だけを見せる
    if (fade <= 0) continue;
    if (!again && x.you && b > 9.72) fade = 1 - seg(b, 9.72, 9.86);
    const hit = again ? 0 : Math.sin(clamp((b - waveAt(x)) / .28) * Math.PI);
    g.save(); g.globalAlpha = x.fade = fade; g.translate(p.X, p.Y); g.rotate(p.rot); const s = 1 + hit * .34; g.scale(s, s);
    const flat = !again && b < 4;
    if (flat && p.z > 1.6) { g.shadowColor = 'rgba(20,34,45,.16)'; g.shadowBlur = Math.min(30, p.z * 1.6) * DPR; g.shadowOffsetY = Math.min(12, p.z * .6) * DPR; }
    g.fillStyle = k <= 0 ? '#fff' : blend(colours.plain, x.you ? colours.you : colours.done, k);
    round(-p.w / 2, -p.h / 2, p.w, p.h, Math.min(p.w, p.h) * (p.m || again ? mix(.18, .02, again ? p.m : p.m) : .16));
    g.shadowColor = 'transparent';
    if (!again && k < 1 && b < 5.9) card(x, p, 1 - k);
    g.restore();
  }
  // 見出しの下にカードが重ならないよう、上を地の色でぼかす。
  if (b < 6) { const m = g.createLinearGradient(0, 0, 0, 262); m.addColorStop(0, '#e6ebee'); m.addColorStop(.86, '#e6ebee'); m.addColorStop(1, 'rgba(230,235,238,0)'); g.fillStyle = m; g.fillRect(0, 0, 1920, 262); }
  return answered;
}

function card(x, p, alpha) {
  alpha *= x.fade;
  const z = p.z, words = clamp((z - 5) / 2.5), bars = clamp((z - .7) / .8) * (1 - words);
  g.globalAlpha = alpha;
  if (words > 0) {
    g.globalAlpha = alpha * words; g.textBaseline = 'alphabetic';
    g.fillStyle = '#4b5b67'; g.font = `${1.05 * z}px "BIZ UDPGothic"`; g.fillText(`${x.text[0]}　${x.text[1]}`, -16 * z, -6.9 * z);
    g.fillStyle = '#14222d'; g.font = `${1.86 * z}px "BIZ UDPGothic"`;
    (x.lines ||= (() => { const l = wrap(x.text[2], 32 * z); return l.length > 5 ? [...l.slice(0, 4), l[4].slice(0, -1) + '…'] : l; })()).forEach((line, n) => g.fillText(line, -16 * z, (-3.4 + n * 3.05) * z));
  }
  if (bars > 0 || z <= 1.5) {
    g.globalAlpha = alpha * (words ? bars : 1); g.fillStyle = '#c3ced5';
    for (let n = 0; n < 3; n++) g.fillRect(-16 * z, (-6 + n * 4.6) * z, [30, 32, 19][n] * z * (1 - (x.jit * 7 % 1) * .3), 1.7 * z);
  }
}

/* ---------- 画面の窓 ---------- */
const S = { home: 1280, ask: 1040, con: 1280, learn: 1280, new: 1280, guard: 1280 };
const run = (p, n) => `${p}-run${String(n).padStart(2, '0')}`;
const cache = new Map();
const load = n => { if (!cache.has(n)) { const i = new Image(); i.src = `shots/${n}.png`; cache.set(n, i); } return cache.get(n); };
let waits = [];
function show(img, name) {
  if (img.dataset.n !== name) { img.dataset.n = name; img.src = `shots/${name}.png`; }
  waits.push(img.decode().catch(() => { throw new Error('image ' + name); }));
}
const last = (b, list) => { let i = 0; while (i + 1 < list.length && b >= list[i + 1][0]) i++; return i; };
/* list: [[小節, 画像名, 重ねて替わる長さ], ...]。cam: 画像の中の見る範囲 [x, y, 幅]。 */
function screen(win, b, list, cam) {
  const i = last(b, list), [at, name, over = 0] = list[i], w = S[name.split('-')[0]], A = win.querySelector('.a'), B = win.querySelector('.b'), lens = win.querySelector('.lens');
  const [x, y, v] = path(b, cam), z = win.clientWidth / v;
  lens.style.width = w + 'px'; lens.style.transform = `scale(${z}) translate(${-x}px,${-y}px)`;
  const k = over && i ? clamp((b - at) / over) : 1;
  if (k < 1) { show(A, list[i - 1][1]); show(B, name); B.style.opacity = k; } else { show(A, name); B.style.opacity = 0; }
  return (px, py) => [win.offsetLeft + (px - x) * z, win.offsetTop + (py - y) * z, z];
}
function enter(win, b, a, z, dx = 0, dy = 260) {
  const i = seg(b, a, a + .5, out), o = seg(b, z - .16, z, x => x * x);
  win.style.transform = `translate(${dx * (1 - i)}px,${dy * (1 - i) + o * 120}px) scale(${mix(.96, 1, i)})`; win.style.opacity = Math.min(clamp((b - a) / .14), 1 - o);
}

const RUN3 = (() => { const l = []; for (let n = 0; n < 8; n++) l.push([14.86 + n * .075, run('ask', n)]); l.push([15.46, run('ask', 8)]); for (let n = 9; n < 31; n++) l.push([15.58 + (n - 9) * .0195, run('ask', n)]); return l; })();
const W1 = [[0, 'home'], [10.98, 'home-file', .08], [12.3, 'home-q1'], [12.72, 'home-q2'], [13.12, 'home-q3'], [13.86, 'ask-ready', .1], [14.36, 'ask-confirm', .06], ...RUN3, [16, 'ask-done'], [16.86, 'ask-look', .06]];
const C1 = [[9.9, 150, 8, 980], [10.9, 150, 8, 980], [11.2, 226, 118, 820], [11.95, 226, 118, 820], [12.25, 250, 188, 700], [13.5, 250, 196, 700], [13.72, 236, 196, 740], [13.861, 236, 196, 740], [13.862, 0, 0, 1040], [14.34, 0, 0, 1040], [14.6, 0, 46, 1040], [14.86, 0, 46, 1040],
  [15.4, 6, 44, 1028], [16.02, 0, 40, 1040], [16.3, 6, 58, 640], [16.84, 6, 58, 640], [17.2, 6, 76, 1028], [18, 6, 96, 1028]];
const TYPE = [['解約しそう?', 12.3, 12.62], ['何についての声?', 12.72, 13.04], ['不満の強さは?', 13.12, 13.42]];

const RUN_C = Array.from({ length: 16 }, (_, n) => [18.45 + n * .068, run('con', n)]);
const SLIDE = Array.from({ length: 15 }, (_, n) => [22.72 + Math.acos(1 - n / 7) / Math.PI * .92, `learn-s${String(n).padStart(2, '0')}`]);
const W2 = [[0, 'con-ready'], ...RUN_C, [19.52, 'con-done'], [20.08, 'con-cell', .06], [20.72, 'con-found', .08], ...[[21.95, 'learn-s00'], ...SLIDE.slice(1)], [24.95, 'new-before'], [25.72, 'new-after', .08], [26.95, 'guard-log']];
const C2 = [[18, 0, 60, 1060], [19.55, 0, 60, 1060], [19.95, 180, 176, 820], [20.12, 180, 176, 820], [20.36, 600, 206, 710], [20.74, 600, 206, 710], [21.02, 738, 262, 560], [21.949, 738, 262, 560],
  [21.95, 197, 58, 950], [23.7, 197, 58, 950], [24.1, 200, 62, 942], [24.949, 200, 62, 942], [24.95, 0, 46, 930], [25.71, 0, 46, 930], [25.72, 0, 48, 1000], [26.2, 4, 52, 990], [26.949, 4, 52, 990],
  [26.95, 18, 96, 930], [27.55, 18, 96, 930], [27.95, 20, 186, 640], [29, 20, 190, 640]];

/* カーソル: 押す場所は撮影時に測った位置 (画像の中の座標)。 */
function cursor(b, moves, clicks, at) {
  const [x, y] = path(b, moves.map(([t, p, q, free]) => { const s = free ? [p, q] : at(p, q); return [t, s[0], s[1]]; }), soft);
  const c = $('#cursor'), from = moves[0][0], to = moves[moves.length - 1][0];
  c.style.opacity = Math.min(seg(b, from, from + .1, v => v), 1 - seg(b, to - .08, to, v => v));
  const press = Math.max(0, ...clicks.map(t => 1 - Math.abs(b - t) / .07));
  c.style.transform = `translate(${x - 6}px,${y - 4}px) scale(${1 - .2 * press})`;
}
function ring(b, a, z, box, at, pad = 7, colour = '#ffc42e') {
  if (b < a || b > z) return;
  const [x, y, k] = at(box[0] - pad, box[1] - pad), r = $('#ring'), i = seg(b, a, a + .16, back);
  Object.assign(r.style, { opacity: Math.min(seg(b, a, a + .06, v => v), 1 - seg(b, z - .08, z, v => v)), left: x + 'px', top: y + 'px', width: (box[2] + pad * 2) * k + 'px', height: (box[3] + pad * 2) * k + 'px', transform: `scale(${mix(1.25, 1, i)})`, borderColor: colour });
}

/* ---------- 1 コマを描く ---------- */
const timed = $$('[data-in]').map(e => ({ e, a: +e.dataset.in, z: +e.dataset.out, big: e.classList.contains('big') }));
window.renderFrame = async t => {
  waits = [];
  const b = (t - START) / BAR;
  const on = { hook: b < 7.9, title: b > 7.9 && b < 9.95 || b > 31.3, steps: b >= 9.85 && b < 18, more: b >= 17.95 && b < 29, fit: b >= 28.95 && b < 31.6 };
  for (const k in on) $('#' + k).style.visibility = on[k] ? 'visible' : 'hidden';
  for (const { e, a, z } of timed) {
    const i = seg(b, a, a + .24, out), o = seg(b, z - .1, z, v => v * v);
    e.style.opacity = b < a || b >= z ? 0 : Math.min(seg(b, a, a + .1, v => v), 1 - o);
    e.style.transform = `translateY(${(1 - i) * 46 - o * 26}px)`;
  }
  const answered = drawTiles(b);
  $('#count').textContent = Math.min(N, Math.round((1840 / (PX * zoomAt(b))) * (700 / (PY * zoomAt(b))) * .86) < 3 ? 1 : b > 2.72 ? N : Math.round(Math.min(N, 1840 / (PX * zoomAt(b)) * 700 / (PY * zoomAt(b)) * .86))).toLocaleString();

  // 題名
  const first = b < 12, base = first ? 8.3 : 31.86, mark = $('.mark');
  const pop = seg(b, base, base + .34, back), leave = first ? seg(b, 9.68, 9.95, v => v * v) : 0;
  mark.style.opacity = first ? seg(b, 8.36, 8.6, v => v) * (1 - leave) : seg(b, 31.9, 32.02, v => v);
  mark.style.transform = `scale(${first ? mix(.94, 1, pop) - leave * .3 : 1 + .09 * Math.sin(clamp((b - 32) / .3) * Math.PI)}) translateY(${-leave * 160}px)`;
  const nm = seg(b, first ? 8.42 : 32, (first ? 8.42 : 32) + .3, out), tg = seg(b, first ? 8.62 : 32.2, (first ? 8.62 : 32.2) + .3, out);
  Object.assign($('.name').style, { opacity: nm * (1 - leave), transform: `translateY(${(1 - nm) * 50 - leave * 60}px)` });
  Object.assign($('.tag').style, { opacity: tg * (1 - leave), transform: `translateY(${(1 - tg) * 36 - leave * 40}px)` });
  Object.assign($('.end').style, { opacity: first ? 0 : seg(b, 32.5, 32.75, v => v), transform: `translateY(${(1 - seg(b, 32.5, 32.85, out)) * 30}px)` });
  $('#brand').style.opacity = Math.min(seg(b, 9.95, 10.15, v => v), 1 - seg(b, 28.75, 28.9, v => v));
  $('#note').style.opacity = Math.min(seg(b, 10.3, 10.5, v => v), 1 - seg(b, 28.75, 28.9, v => v));
  Object.assign($('#note').style, b < 18 ? { top: '188px', bottom: 'auto', margin: '0 112px 0 auto' } : { top: 'auto', bottom: '20px', margin: '0 auto' });
  $('#cursor').style.opacity = 0; $('#ring').style.opacity = 0;

  if (on.steps) {
    const w = $('#w1'); enter(w, b, 9.95, 18);
    const at = screen(w, b, W1, C1);
    // ① ファイルを運んで落とす
    const f = $('#file'), [dx, dy] = at(560, 214), k = seg(b, 10.3, 10.86, soft), drop = seg(b, 10.94, 11.06, v => v);
    const fx = mix(1990, dx - 60, k), fy = mix(900, dy - 40, k) - Math.sin(k * Math.PI) * 60;
    f.style.opacity = b > 10.28 && b < 11.07 ? 1 - drop : 0; f.style.transform = `translate(${fx}px,${fy}px) rotate(${mix(9, 0, k) - (1 - drop) * 2}deg) scale(${1 - drop * .5})`;
    if (b < 11.3) cursor(b, [[10.28, 2040, 960, 1], [10.86, dx + 30, dy + 34, 1], [10.98, dx + 30, dy + 34, 1], [11.3, dx + 260, dy + 210, 1]], [10.94], at);
    ring(b, 10.7, 11.25, [263, 152.3, 744, b < 11 ? 134.2 : 304.1], at, 3, '#6fa8e6');
    // ② 1 文字ずつ書く: まだ書いていない分を入力欄の色で隠す
    const ty = $('#typing'), n = TYPE.findIndex(x => b >= x[1] && b < x[2]);
    ty.style.display = n < 0 ? 'none' : 'block';
    if (n >= 0) { const [text, a, z] = TYPE[n], shown = Math.floor((b - a) / (z - a) * text.length) + .15; Object.assign(ty.style, { left: 291 + shown * 14.3 + 'px', top: 249 + n * 22.6 + 'px', width: 180 - shown * 14.3 + 'px', height: '21px' }); }
    if (b > 13.4 && b < 13.86) cursor(b, [[13.42, 560, 440], [13.66, 330, 388], [13.84, 330, 388]], [13.74], at);
    // ③ 始める
    if (b > 13.95 && b < 14.9) cursor(b, [[14, 420, 330], [14.26, 80, 164], [14.4, 80, 164], [14.68, 694, 496], [14.88, 694, 496]], [14.33, 14.8], at);
    ring(b, 16.3, 16.82, [299.8, 94.4, 203.6, 26], at, 5);
    if (b > 16.4 && b < 17.1) cursor(b, [[16.42, 560, 210], [16.7, 400, 110], [16.92, 400, 110], [17.08, 520, 200]], [16.82], at);
  }
  if (on.more) {
    const w = $('#w2'), starts = [18, 22, 25, 27, 29], i = last(b, starts.map(x => [x]));
    enter(w, b, starts[i], starts[i + 1] || 29, 420, 0);
    const at = screen(w, b, W2, C2);
    if (b > 19.6 && b < 21) cursor(b, [[19.62, 760, 620], [19.96, 706, 440], [20.12, 706, 440], [20.5, 930, 460], [20.8, 930, 460], [20.98, 1040, 560]], [20.05, 20.66], at);
    ring(b, 21.1, 21.92, [849, 440.4, 383.9, 40.9], at, 6);
    if (b > 22.45 && b < 23.95) { const x = 228 + 814 * 25 / 47 * seg(b, 22.72, 23.64, sine); cursor(b, [[22.46, 420, 260], [22.7, 228, 162], [22.72, x, 162], [23.66, x, 162], [23.94, 760, 250]], [], at); }
    if (b > 25.25 && b < 25.95) cursor(b, [[25.28, 420, 330], [25.55, 130, 202], [25.72, 130, 202], [25.92, 300, 330]], [25.64], at);
    ring(b, 26.15, 26.9, [168.5, 107.2, 144, 60], at, 4);
    ring(b, 27.95, 28.9, [33, 316.3, 826, 59.8], at, 4, '#fa8787');
  }
  await Promise.all(waits);
};

/* ---------- 効果音のきっかけ ---------- */
for (let i = 0; i < 26; i++) cue(.75 + 2.15 * (i / 26) ** .72, 'flip', .35 + .5 * i / 26);
for (let i = 0; i < 46; i++) cue(4.1 + 1.5 * i / 46, 'tick', i / 46);
cue(5.95, 'whoosh', .8); cue(6.42, 'pop'); cue(7.7, 'whoosh', 1); cue(8.36, 'land'); cue(8.66, 'shine');
cue(9.92, 'whoosh', .6); cue(10.94, 'drop'); cue(11.0, 'pop');
TYPE.forEach(([s, a, z]) => [...s].forEach((_, i) => cue(a + (z - a) * i / s.length, 'key', .7)));
[13.74, 14.33, 14.8, 16.82, 20.05, 20.66, 25.64].forEach(b => cue(b, 'click'));
for (let n = 0; n < 8; n++) cue(14.86 + n * .075, 'tick', n / 31);
for (let n = 9; n < 31; n++) cue(15.58 + (n - 9) * .0195, 'tick', n / 31);
cue(16, 'done'); cue(16.3, 'pop'); cue(17.9, 'whoosh', .6);
for (let n = 0; n < 16; n++) cue(18.45 + n * .068, 'tick', n / 16);
cue(19.52, 'done', .7); cue(21.1, 'shine', .7); cue(21.92, 'whoosh', .6);
for (let n = 1; n < 15; n++) cue(SLIDE[n][0], 'key', .55);
cue(23.75, 'pop'); cue(24.92, 'whoosh', .6); cue(25.76, 'done', .7); cue(26.15, 'pop'); cue(26.92, 'whoosh', .6); cue(27.97, 'stop');
[29.35, 29.6, 30].forEach((b, i) => cue(b, i < 2 ? 'pop' : 'land', .8)); cue(31.02, 'whoosh', 1); cue(32, 'land'); cue(32.18, 'shine');
window.FILM = { end: END, ready: Promise.all([document.fonts.load('84px "UD デジタル 教科書体 NP-B"'), document.fonts.load('40px "BIZ UDPGothic"'), document.fonts.ready]) };
