'use strict';

// ═════════════════════════ 常量 ═════════════════════════

const ATTR_TYPES = {
  text: '单行文本', textarea: '多行文本', integer: '整数', number: '数字',
  boolean: '是/否', date: '日期', datetime: '日期时间', select: '下拉选项', tags: '标签', files: '附件', user: '用户', users: '用户（多个）',
};
// 只用于基本属性、不能新建的类型；集合类型在修改记录中写增减
const BUILTIN_TYPES = ['tags', 'files', 'user', 'users'];
const isSetType = (t) => t === 'tags' || t === 'files' || t === 'users';

// 标签颜色（契约 5.3）：预设色板，也可以自选
const TAG_COLORS = ['#d93025', '#e37400', '#b08800', '#188038', '#0f8b8d', '#1e6fd9', '#7c3aed', '#c2185b', '#6b7280'];

// 附件（契约 6.4）
const UPLOAD_TYPES = ['image/jpeg', 'image/png', 'image/gif', 'image/webp', 'application/pdf'];
const MAX_UPLOAD = 10 * 1024 * 1024;

const SN_RE = /^[A-Z0-9][A-Z0-9._\/-]{0,63}$/;

// 工单严重程度（契约 5.5），按严重程度升序
const SEVERITY = { normal: '一般', urgent: '紧急', critical: '特急' };

// 角色（契约 D25）：用户只能看到跟自己有关的商品和工单；审阅者只读；用户管理和商品属性只有系统管理员能改
const ROLES = { admin: '系统管理员', user: '用户', reviewer: '审阅者' };

// tags：标签字典；files：已知附件的元数据（按 id）；people：已知用户的名字（按 id）
const state = { me: null, attributes: [], attrMap: {}, tags: [], tagMap: {}, files: {}, assignees: [], people: {} };
const canWrite = () => state.me?.role === 'admin' || state.me?.role === 'user';
const isAdmin = () => state.me?.role === 'admin';
const seesAll = () => state.me?.role !== 'user';
const roleBadge = (r) => `<span class="role role-${esc(r)}">${esc(ROLES[r] ?? r)}</span>`;
const READONLY_NOTE = '<div class="readonly-note">你是审阅者：可以查看全部内容，不能修改。</div>';

// ═════════════════════════ 工具 ═════════════════════════

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const pad = (n) => String(n).padStart(2, '0');
const uuid = () => crypto.randomUUID();

function fmtLocal(iso) {
  const d = new Date(iso);
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
}
function toLocalInput(d) {
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
}
function qs(params) {
  const p = Object.entries(params).filter(([, v]) => v !== undefined && v !== null && v !== '');
  return p.length ? '?' + p.map(([k, v]) => `${encodeURIComponent(k)}=${encodeURIComponent(v)}`).join('&') : '';
}
function debounce(fn, ms) {
  let t;
  return (...args) => { clearTimeout(t); t = setTimeout(() => fn(...args), ms); };
}
function itemHref(code) { return `#/item/${encodeURIComponent(code)}`; }
function todayStr() { const d = new Date(); return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`; }
// 日期 yyyy-MM-dd：同年省略年份
function fmtDate(s) { return s && s.slice(0, 4) === String(new Date().getFullYear()) ? s.slice(5) : (s ?? ''); }
function sevBadge(s) { return `<span class="sev sev-${esc(s)}">${esc(SEVERITY[s] ?? s)}</span>`; }
function isOverdue(wo) { return wo.status === 'open' && wo.deadline && wo.deadline < todayStr(); }
function deadlineHtml(wo) {
  if (!wo.deadline) return '<span class="faint">—</span>';
  return `<span class="${isOverdue(wo) ? 'overdue' : ''}" title="${esc(wo.deadline)}">${esc(fmtDate(wo.deadline))}${isOverdue(wo) ? ' 逾期' : ''}</span>`;
}

const isTouch = () => matchMedia('(hover: none)').matches;

let toastTimer;
function toast(msg, isError = false) {
  const el = $('#toast');
  el.textContent = msg;
  el.classList.toggle('error', isError);
  el.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { el.hidden = true; }, isError ? 5000 : 2500);
}

class ApiError extends Error {
  constructor(status, body) {
    super(body?.message || `请求失败（${status}）`);
    this.status = status;
    this.errors = body?.errors || [];
  }
}

// ── 网络：超时、重试、慢网和离线提示、先显示上次的内容、版本检查 ──
// 前端版本由服务端写进 index.html；每个响应头带 X-Patina-Version，不同就说明服务端已更新（见 FrontendVersion.cs）
const APP_VERSION = document.querySelector('meta[name="patina-version"]')?.content ?? '';
const net = { pending: 0, slow: false, slowTimer: 0, stale: false, cached: false, offline: !navigator.onLine, update: '' };
const fresh = new Map(); // 刚从网络拿到的数据：地址 → { data, at }，用于"先显示上次的内容"之后的重新渲染
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function netShow() {
  const el = $('#net');
  if (!el) return;
  if (net.update) {
    el.innerHTML = '有新版本 <button type="button" class="link" id="net-reload">刷新</button>';
    $('#net-reload').onclick = () => location.reload();
  } else {
    el.textContent = net.offline || net.cached ? '已离线 · 显示的是上次的内容'
      : net.stale ? '网络较慢 · 先显示上次的内容，正在更新'
        : net.slow ? '网络较慢，正在加载…' : '';
  }
  el.hidden = !el.textContent;
}
addEventListener('online', () => { net.offline = false; netShow(); if (state.me && !isEditing()) route(); });
addEventListener('offline', () => { net.offline = true; netShow(); });

// 正在填写表单或打开了对话框：这时不自动刷新页面，以免丢掉没保存的内容
function isEditing() {
  return itemView.editing || $$('dialog').some((d) => d.open)
    || /^#\/(new|work-orders\/new|attributes)/.test(location.hash || '#/');
}

// 服务端已更新：没在编辑就直接加载新版本；在编辑时先提示（同一版本只自动加载一次，避免反复刷新）
function checkVersion(res) {
  const v = res.headers.get('X-Patina-Version');
  if (!v || !APP_VERSION || APP_VERSION.startsWith('__') || v === APP_VERSION || net.update === v) return;
  if (!isEditing() && sessionStorage.getItem('patina-reloaded') !== v) {
    sessionStorage.setItem('patina-reloaded', v);
    location.reload();
    return;
  }
  net.update = v;
  netShow();
}

function track(delta) {
  net.pending += delta;
  clearTimeout(net.slowTimer);
  if (net.pending > 0 && !net.slow) net.slowTimer = setTimeout(() => { net.slow = true; netShow(); }, 1500);
  if (net.pending === 0 && net.slow) { net.slow = false; netShow(); }
}

async function fetchWithTimeout(url, init, ms) {
  const ctrl = new AbortController();
  const timer = setTimeout(() => ctrl.abort(), ms);
  try { return await fetch(url, { ...init, signal: ctrl.signal }); } finally { clearTimeout(timer); }
}

let rerenderTimer = 0;
function rerenderSoon(hash) {
  clearTimeout(rerenderTimer);
  rerenderTimer = setTimeout(() => { if ((location.hash || '#/') === hash && state.me && !isEditing()) route(); }, 60);
}

async function readBody(res) {
  const text = await res.text();
  try { return text ? JSON.parse(text) : null; } catch { return { message: text }; }
}

async function api(method, path, body) {
  // 相对路径：部署在子路径（如 /patina/）下也能用
  const url = 'api' + path;
  const isGet = method === 'GET';
  if (isGet) {
    const f = fresh.get(url);
    if (f && Date.now() - f.at < 5000) return f.data;
  }
  const isForm = body instanceof FormData;
  const init = {
    method,
    headers: body && !isForm ? { 'Content-Type': 'application/json' } : {},
    body: isForm ? body : body ? JSON.stringify(body) : undefined,
    credentials: 'same-origin',
  };
  // 超时：读 20 秒，写 30 秒，上传附件 2 分钟。网络出错时重试一次：读总是可以；写只有带 request_id 的（服务端按它去重，不会重复写入）
  const ms = isForm ? 120000 : isGet ? 20000 : 30000;
  const canRetry = isGet || (!!body && !isForm && !!body.request_id);
  const run = async () => {
    try { return await fetchWithTimeout(url, init, ms); } catch (err) {
      if (!canRetry) throw err;
      await sleep(1000);
      return fetchWithTimeout(url, init, ms);
    }
  };
  track(1);
  const pending = run().finally(() => track(-1));

  let res;
  try {
    if (isGet && 'caches' in window) {
      // 0.9 秒内没回来、又有上次的内容：先显示上次的，拿到新的再重新渲染
      res = await Promise.race([pending, sleep(900).then(() => null)]);
      if (!res) {
        const hit = await caches.match(new URL(url, location.href).href).catch(() => null);
        const old = hit ? await hit.json().catch(() => null) : null;
        if (old != null) {
          net.stale = true;
          netShow();
          const hash = location.hash || '#/';
          pending.then(async (r) => {
            checkVersion(r);
            if (r.ok) fresh.set(url, { data: await readBody(r), at: Date.now() });
            // 已无权限或登录失效：删掉缓存再重新渲染，不继续显示旧内容（契约 P8）
            else if ([401, 403, 404].includes(r.status)) await (await caches.open('patina-api')).delete(new URL(url, location.href).href);
            else return;
            rerenderSoon(hash);
          }).catch(() => {}).finally(() => { net.stale = false; netShow(); });
          return old;
        }
        res = await pending;
      }
    } else {
      res = await pending;
    }
  } catch {
    throw new ApiError(0, { message: navigator.onLine ? '网络太慢或服务器没有响应，请稍后再试' : '已离线，请连上网络后再试' });
  }
  checkVersion(res);
  const fromCache = res.headers.get('X-From-Cache') === '1';
  if (fromCache !== net.cached) { net.cached = fromCache; netShow(); }
  const data = await readBody(res);
  if (res.status === 401 && path !== '/login') {
    state.me = null;
    clearDataCache();
    showLogin();
    throw new ApiError(401, { message: '登录已失效，请重新登录' });
  }
  if (res.status === 403) throw new ApiError(403, data?.message ? data : { message: '没有权限：审阅者只能查看，用户管理和商品属性只有系统管理员能改' });
  if (!res.ok) throw new ApiError(res.status, data);
  return data;
}

// 退出、换人登录时清掉缓存的数据（页面框架和附件以外的接口数据）
function clearDataCache() {
  fresh.clear();
  if ('caches' in window) caches.delete('patina-api').catch(() => {});
  navigator.serviceWorker?.controller?.postMessage({ type: 'logout' });
}

// 把服务端的字段错误显示到 [data-err] 上，其余汇总到 .form-error
function showErrors(root, err) {
  $$('[data-err]', root).forEach((el) => { el.textContent = ''; el.closest('.field')?.classList.remove('invalid'); });
  $$('.attr-row', root).forEach((el) => el.classList.remove('has-error'));
  const box = $('.form-error', root);
  if (!err) { if (box) box.hidden = true; return; }
  const rest = [];
  for (const e of err.errors.length ? err.errors : [{ field: '', message: err.message }]) {
    const slot = e.field ? $(`[data-err="${CSS.escape(e.field)}"]`, root) : null;
    if (slot) {
      slot.textContent = slot.textContent ? `${slot.textContent}；${e.message}` : e.message;
      slot.closest('.field')?.classList.add('invalid');
      slot.closest('.attr-row')?.classList.add('has-error');
    } else if (e.message) {
      rest.push(e.message);
    }
  }
  if (box) {
    box.textContent = rest.join('\n');
    box.hidden = rest.length === 0;
  }
}

// ═════════════════════════ 属性与格式化 ═════════════════════════

async function loadAttributes() {
  state.attributes = await api('GET', '/attributes');
  state.attrMap = Object.fromEntries(state.attributes.map((a) => [a.key, a]));
}

function setTags(list) {
  state.tags = list;
  state.tagMap = Object.fromEntries(list.map((t) => [t.id, t]));
}
async function loadTags() { setTags(await api('GET', '/tags')); }
function addFiles(map) { Object.assign(state.files, map ?? {}); }
async function loadAssignees() {
  state.assignees = await api('GET', '/assignees');
  for (const u of state.assignees) state.people[u.id] = u.display_name;
}
function addPeople(map) { Object.assign(state.people, map ?? {}); }
const personName = (id) => state.people[id] ?? `用户 ${id}`;
const namesHtml = (list) => list.map((p) => `<span class="person">${esc(p.name)}</span>`).join('');

// 负责人编辑器：当前负责人（可移除）+ 下拉添加。el._people 为用户 id 列表；ownerSelect 为所有者下拉（同一个人不同时是两者）
function mountPeopleEditor(el, ids, ownerSelect) {
  el._people = [...(ids ?? [])];
  const hint = document.createElement('div');
  hint.className = 'help';
  ownerSelect.after(hint);
  const render = () => {
    const owner = Number(ownerSelect.value);
    el._people = el._people.filter((id) => id !== owner);
    const avail = state.assignees.filter((u) => u.id !== owner && !el._people.includes(u.id));
    el.innerHTML = `
      <div class="marks">${el._people.map((id) => `<span class="mark">${esc(personName(id))}<button type="button" data-rm="${id}" title="移除">×</button></span>`).join('') || '<span class="muted">没有负责人</span>'}</div>
      ${avail.length ? `<select class="people-add" aria-label="添加负责人"><option value="">＋ 添加负责人</option>${avail.map((u) => `<option value="${u.id}">${esc(u.display_name)}${u.id === state.me.id ? '（我）' : ''}</option>`).join('')}</select>` : ''}`;
    $$('[data-rm]', el).forEach((b) => { b.onclick = () => { el._people = el._people.filter((x) => x !== Number(b.dataset.rm)); render(); }; });
    const add = $('.people-add', el);
    if (add) add.onchange = () => { if (add.value) { el._people.push(Number(add.value)); render(); } };
    hint.textContent = seesAll() || owner === state.me.id || el._people.includes(state.me.id) ? ''
      : '保存后你就不再负责它，可能看不到了。要继续处理，请把自己加为负责人';
  };
  ownerSelect.addEventListener('change', render);
  render();
}

// 所有者下拉：启用的管理员和用户；当前所有者已停用时也列出（标注）
function assigneeOptions(selected, current = null) {
  const list = [...state.assignees];
  if (current && !list.some((u) => u.id === current.id)) list.push({ ...current, gone: true });
  return list.map((u) => `<option value="${u.id}"${u.id === selected ? ' selected' : ''}${u.gone ? ' disabled' : ''}>${esc(u.display_name)}${u.id === state.me.id ? '（我）' : ''}${u.gone ? '（已停用）' : ''}</option>`).join('');
}

// 标签按组别分组，保持字典顺序（未分组的在后）
function groupTags(list) {
  const groups = new Map();
  for (const t of list) {
    if (!groups.has(t.group ?? null)) groups.set(t.group ?? null, []);
    groups.get(t.group ?? null).push(t);
  }
  return [...groups];
}
function tagStyle(t) { return t?.color ? `--tag:${t.color}` : ''; }
function tagBadge(t, inner = '') {
  const tip = [t.group, t.description, t.is_active === false ? '已停用' : ''].filter(Boolean).join(' · ');
  return `<span class="mark tag" style="${tagStyle(t)}"${tip ? ` title="${esc(tip)}"` : ''}>${esc(t.name)}${inner}</span>`;
}
// 商品当前的标签：按标签字典的最新定义显示（契约 6.3 T5）
function tagsHtml(ids) { return (ids ?? []).map((id) => tagBadge(state.tagMap[id] ?? { name: `#${id}` })).join(''); }

function fmtSize(n) { return n < 1024 * 1024 ? `${Math.max(1, Math.round(n / 1024))} KB` : `${(n / 1048576).toFixed(1)} MB`; }
const fileUrl = (id) => `api/attachments/${id}`;
const fileName = (id) => state.files[id]?.file_name ?? `附件 ${id}`;
// 一个附件：图片显示缩略图，PDF 显示文件名；点击在新窗口打开
function fileChip(id, removable = false) {
  const m = state.files[id];
  const rm = removable ? `<button type="button" data-rm-file="${id}" title="移除">×</button>` : '';
  if (m?.content_type.startsWith('image/')) {
    return `<span class="file-chip img"><a href="${fileUrl(id)}" target="_blank" rel="noopener" title="${esc(`${m.file_name} · ${fmtSize(m.size)}`)}"><img src="${fileUrl(id)}" alt="${esc(m.file_name)}" loading="lazy" decoding="async"></a>${rm}</span>`;
  }
  return `<span class="file-chip"><a href="${fileUrl(id)}" target="_blank" rel="noopener"${m ? ` title="${esc(fmtSize(m.size))}"` : ''}>📄 ${esc(fileName(id))}</a>${rm}</span>`;
}
function filesHtml(ids) { return ids?.length ? `<span class="files">${ids.map((id) => fileChip(id)).join('')}</span>` : ''; }

// 上传前把较大的图片压缩到长边 ≤ 2000 像素（契约 6.4 F2）；GIF 和 PDF 原样上传。
// iPhone 的 HEIC 照片一律转成 JPEG
const isHeic = (f) => /^image\/hei[cf]/.test(f.type) || /\.hei[cf]$/i.test(f.name);
async function shrinkImage(file) {
  const heic = isHeic(file);
  if (!heic && !/^image\/(jpeg|png|webp)$/.test(file.type)) return file;
  let bmp;
  try { bmp = await createImageBitmap(file); } catch {
    if (heic) throw new Error(`无法读取照片「${file.name}」。可在 iPhone 的 设置 › 相机 › 格式 中选「兼容性最佳」`);
    return file;
  }
  const scale = Math.min(1, 2000 / Math.max(bmp.width, bmp.height));
  if (!heic && scale === 1 && file.size <= 2 * 1024 * 1024) { bmp.close(); return file; }
  const canvas = document.createElement('canvas');
  canvas.width = Math.round(bmp.width * scale);
  canvas.height = Math.round(bmp.height * scale);
  canvas.getContext('2d').drawImage(bmp, 0, 0, canvas.width, canvas.height);
  bmp.close();
  const type = file.type === 'image/png' ? 'image/png' : 'image/jpeg';
  const blob = await new Promise((resolve) => canvas.toBlob(resolve, type, 0.85));
  if (!blob || (!heic && blob.size >= file.size)) return file;
  const name = type === 'image/jpeg' ? `${file.name.replace(/\.(jpe?g|png|webp|hei[cf])$/i, '')}.jpg` : file.name;
  return new File([blob], name, { type });
}

async function uploadFile(file) {
  if (!UPLOAD_TYPES.includes(file.type) && !isHeic(file)) throw new Error(`「${file.name}」不是图片（JPEG、PNG、GIF、WebP）或 PDF`);
  const f = await shrinkImage(file);
  if (f.size > MAX_UPLOAD) throw new Error(`「${file.name}」超过 10 MB`);
  const fd = new FormData();
  fd.append('file', f, f.name);
  const res = await api('POST', '/attachments', fd);
  state.files[res.attachment.id] = res.attachment;
  return res.attachment.id;
}

// 附件编辑器：当前附件（可移除）+ 上传按钮。el._files 为附件 id 列表
function mountFileEditor(el, ids, disabled = false) {
  el._files = [...(ids ?? [])];
  const render = () => {
    el.innerHTML = `
      <div class="files">${el._files.map((id) => fileChip(id, !disabled)).join('') || '<span class="muted">没有附件</span>'}</div>
      ${disabled ? '' : `<div class="file-add">
        <label class="button small">上传图片或 PDF<input type="file" multiple accept="${UPLOAD_TYPES.join(',')}" hidden></label>
        <span class="muted file-status">单个不超过 10 MB，较大的图片会自动压缩</span>
      </div>`}`;
    $$('[data-rm-file]', el).forEach((b) => {
      b.onclick = () => { el._files = el._files.filter((x) => x !== Number(b.dataset.rmFile)); render(); };
    });
    const input = $('input[type=file]', el);
    if (!input) return;
    input.onchange = async () => {
      const files = [...input.files];
      const status = $('.file-status', el);
      for (const [i, f] of files.entries()) {
        status.textContent = `上传中 ${i + 1}/${files.length}：${f.name}`;
        try {
          const id = await uploadFile(f);
          if (!el._files.includes(id)) el._files.push(id);
        } catch (err) { toast(err.message, true); }
      }
      render();
    };
  };
  render();
}

const NEW_ATTR_TYPES = { text: '单行文本', textarea: '多行文本', number: '数字', date: '日期', boolean: '是/否' };

function fmtValue(a, v) {
  switch (a.type) {
    case 'tags': return tagsHtml(v);
    case 'files': return filesHtml(v);
    case 'user': return esc(personName(v));
    case 'users': return namesHtml(v.map((id) => ({ name: personName(id) })));
    case 'boolean': return v ? '是' : '否';
    case 'datetime': return esc(fmtLocal(v));
    case 'number': {
      const s = typeof v === 'number' ? v.toFixed(a.decimals ?? 2) : String(v);
      return esc(a.unit ? `${s} ${a.unit}` : s);
    }
    case 'integer': return esc(a.unit ? `${v} ${a.unit}` : String(v));
    case 'select': return esc(a.options?.find((o) => o.value === v)?.label ?? v);
    default: return esc(v);
  }
}

// 同年省略年份
function fmtShort(iso) {
  const d = new Date(iso);
  const t = `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
  return d.getFullYear() === new Date().getFullYear() ? t : `${d.getFullYear()}-${t}`;
}

// 按字典顺序排序属性 key；字典里没有的排在最后
function byDictionary(a, b) {
  const sa = state.attrMap[a]?.sort_order ?? 1e9;
  const sb = state.attrMap[b]?.sort_order ?? 1e9;
  return sa - sb || a.localeCompare(b);
}

// 依次应用修改记录得到当前状态。changes 为新的在前。
// cur[key] = { a: 定义, v: 值, c: 设置它的记录 }；prevById[记录id][key] = 这条记录之前的值
function deriveState(changes) {
  const cur = {};
  const prevById = {};
  for (const c of [...changes].reverse()) {
    const prev = {};
    for (const [k, v] of Object.entries(c.changes)) {
      const a = c.defs[k] ?? { key: k, label: k, type: 'text' };
      prev[k] = cur[k];
      if (isSetType(a.type)) {
        // 标签、附件、负责人是集合（契约 6.3、6.4），记录中为 id 的增减
        const t = (cur[k]?.v ?? []).filter((x) => !(v?.remove ?? []).includes(x));
        for (const x of v?.add ?? []) if (!t.includes(x)) t.push(x);
        if (t.length) cur[k] = { a, v: t, c }; else delete cur[k];
      } else if (v === null) {
        delete cur[k];
      } else {
        cur[k] = { a, v, c };
      }
    }
    prevById[c.id] = prev;
  }
  return { cur, prevById, last: changes[0] ?? null };
}

const membersMarks = (add, remove) => add.map((n) => `<span class="mark add">+${esc(n)}</span>`).join('') + remove.map((n) => `<span class="mark rm">−${esc(n)}</span>`).join('');

// 事件之一：修改记录的一行。时间、改了什么（旧 → 新）、说明、谁
function changeRow(c, prev, withSn) {
  const parts = Object.entries(c.changes).sort(([a], [b]) => byDictionary(a, b)).map(([k, v]) => {
    const a = c.defs[k] ?? { label: k, type: 'text' };
    if (a.type === 'tags') {
      // 历史中的标签按这条记录保存时的快照显示（契约 4.2）
      const name = (id) => esc(a.tags?.[id]?.name ?? state.tagMap[id]?.name ?? `#${id}`);
      return `<span class="chg"><span class="k">${esc(a.label)}</span>${(v?.add ?? []).map((id) => `<span class="mark add">+${name(id)}</span>`).join('')}${(v?.remove ?? []).map((id) => `<span class="mark rm">−${name(id)}</span>`).join('')}</span>`;
    }
    if (a.type === 'users') {
      return `<span class="chg"><span class="k">${esc(a.label)}</span>${membersMarks((v?.add ?? []).map(personName), (v?.remove ?? []).map(personName))}</span>`;
    }
    if (a.type === 'files') {
      const link = (id, cls, sign) => `<a class="mark ${cls}" href="${fileUrl(id)}" target="_blank" rel="noopener">${sign}${esc(fileName(id))}</a>`;
      return `<span class="chg"><span class="k">${esc(a.label)}</span>${(v?.add ?? []).map((id) => link(id, 'add', '+')).join('')}${(v?.remove ?? []).map((id) => link(id, 'rm', '−')).join('')}</span>`;
    }
    const old = prev?.[k];
    const now = v === null ? '<span class="muted">（清空）</span>' : fmtValue(a, v);
    return `<span class="chg"><span class="k">${esc(a.label)}</span>${old ? `<span class="old">${fmtValue(old.a, old.v)}</span><span class="arrow">→</span>` : ''}${now}</span>`;
  });
  return `
    <div class="chg-row">
      <span class="chg-time" title="${esc(fmtLocal(c.recorded_at))}">${esc(fmtShort(c.recorded_at))}</span>
      ${withSn ? `<a class="sn" href="${itemHref(c.item_code)}">${esc(c.item_code)}</a>` : ''}
      <span class="chg-body">${c.is_create ? '<span class="badge gray">建档</span>' : ''}${parts.join('')}${c.note ? `<span class="chg-note">${esc(c.note)}</span>` : ''}</span>
      <span class="chg-user">${esc(c.user_name)}</span>
    </div>`;
}

// 工单更新事件改了哪些项：项目 旧 → 新（契约 7.2；旧值由服务端从之前的事件推导）
function woChanges(e) {
  const o = e.old ?? {};
  const chg = (label, old, now) => `<span class="chg"><span class="k">${label}</span>${old ? `<span class="old">${old}</span><span class="arrow">→</span>` : ''}${now}</span>`;
  const parts = [];
  if (e.title) parts.push(chg('标题', o.title ? esc(o.title) : '', esc(e.title)));
  if (e.severity) parts.push(chg('严重程度', o.severity ? esc(SEVERITY[o.severity] ?? o.severity) : '', sevBadge(e.severity)));
  if (e.deadline) parts.push(chg('截止', o.deadline ? esc(fmtDate(o.deadline)) : '', esc(fmtDate(e.deadline))));
  if (e.assignee_name) parts.push(chg('所有者', o.assignee_name ? esc(o.assignee_name) : '', esc(e.assignee_name)));
  if (e.members) parts.push(chg('负责人', '', membersMarks(e.members.add.map((p) => p.name), e.members.remove.map((p) => p.name))));
  return parts;
}

// 创建工单事件里的所有者、负责人
const createPeople = (e) => [
  ...(e.assignee_name ? [`所有者 ${esc(e.assignee_name)}`] : []),
  ...(e.members?.add.length ? [`负责人 ${esc(e.members.add.map((p) => p.name).join('、'))}`] : []),
];

// 事件之二：工单事件的一行。点击打开工单预览
function woEventRow(e, withSn) {
  const parts = [];
  if (e.action === 'create') {
    parts.push(`创建「${esc(e.title)}」`, sevBadge(e.severity));
    if (e.deadline) parts.push(`截止 ${esc(fmtDate(e.deadline))}`);
    parts.push(...createPeople(e));
  } else {
    parts.push(`「${esc(e.wo_title)}」${e.action === 'close' ? '关闭' : '更新'}`);
    const chg = woChanges(e);
    if (chg.length) parts.push(chg.join(''));
  }
  return `
    <div class="chg-row wo-row" data-wo="${esc(e.wo_id)}" title="点击查看工单">
      <span class="chg-time" title="${esc(fmtLocal(e.recorded_at))}">${esc(fmtShort(e.recorded_at))}</span>
      ${withSn ? (e.item_code ? `<a class="sn" href="${itemHref(e.item_code)}">${esc(e.item_code)}</a>` : '<span class="sn faint">—</span>') : ''}
      <span class="chg-body"><span class="wo-tag">工单</span><span class="wo-no">${esc(e.wo_no)}</span>
        <span class="wo-what">${parts.join(' · ')}${e.summary ? `<span class="muted">：</span>${esc(e.summary)}` : ''}</span>${(e.attachments ?? []).map((id) => `<a class="wo-file" href="${fileUrl(id)}" target="_blank" rel="noopener">📎 ${esc(fileName(id))}</a>`).join('')}</span>
      <span class="chg-user">${esc(e.user_name)}</span>
    </div>`;
}

// 点击工单事件或工单行时打开工单预览
function bindWorkOrderClicks(root) {
  root.addEventListener('click', (ev) => {
    if (ev.target.closest('a')) return;
    const row = ev.target.closest('[data-wo]');
    if (row) openWorkOrder(row.dataset.wo);
  });
}

// ═════════════════════════ 登录 ═════════════════════════

function showLogin() {
  $('#topbar').hidden = true;
  $('#app').innerHTML = `
    <div class="login panel">
      <form class="panel-body" id="login-form">
        <div class="logo"><img src="icon-180.png" alt=""><h1>Patina</h1></div>
        <div class="error-box form-error" hidden></div>
        <input name="username" placeholder="用户名" autocomplete="username" autocapitalize="off" autocorrect="off" spellcheck="false" required>
        <input name="password" type="password" placeholder="密码" autocomplete="current-password" required>
        <button class="primary" type="submit">登录</button>
      </form>
    </div>`;
  const form = $('#login-form');
  form.username.focus();
  form.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const btn = $('button', form);
    btn.disabled = true;
    try {
      clearDataCache();
      state.me = await api('POST', '/login', { username: form.username.value, password: form.password.value });
      await startApp();
    } catch (err) {
      showErrors(form, err);
    } finally {
      btn.disabled = false;
    }
  });
}

function applyMe() {
  $('#topbar').hidden = false;
  $('#me-name').textContent = state.me.display_name;
  $('#me-role').innerHTML = roleBadge(state.me.role);
  document.body.classList.toggle('readonly', !canWrite());
  document.body.classList.toggle('admin', isAdmin());
}

async function startApp() {
  applyMe();
  await Promise.all([loadAttributes(), loadTags(), loadAssignees()]);
  route();
}

// ═════════════════════════ 路由 ═════════════════════════

async function route() {
  if (!state.me) return;
  const hash = location.hash || '#/';
  const nav = hash.startsWith('#/events') || hash.startsWith('#/changes') ? 'events'
    : hash.startsWith('#/work-orders') ? 'work-orders' : hash.startsWith('#/attributes') ? 'attributes'
      : hash.startsWith('#/tags') ? 'tags' : hash.startsWith('#/users') ? 'users' : hash.startsWith('#/more') ? 'more' : 'items';
  // 手机上标签、商品属性、用户收在"更多"里
  const inMore = ['tags', 'attributes', 'users', 'more'].includes(nav);
  $$('[data-nav]').forEach((a) => a.classList.toggle('active', a.dataset.nav === nav || (a.dataset.nav === 'more' && inMore)));
  try {
    let m;
    if ((m = hash.match(/^#\/item\/(.+)$/))) return await renderItem(decodeURIComponent(m[1]));
    if (/^#\/(new|work-orders\/new)/.test(hash) && !canWrite()) {
      $('#app').innerHTML = READONLY_NOTE;
      return;
    }
    if ((m = hash.match(/^#\/new(?:\/(.*))?$/))) return await renderNewItem(decodeURIComponent(m[1] ?? ''));
    if ((m = hash.match(/^#\/work-orders\/new(?:\/(.*))?$/))) return await renderNewWorkOrder(decodeURIComponent(m[1] ?? ''));
    if (hash.startsWith('#/work-orders')) return await renderWorkOrders();
    if (hash.startsWith('#/events') || hash.startsWith('#/changes')) return await renderEvents();
    if (hash.startsWith('#/attributes')) return await renderAttributes();
    if (hash.startsWith('#/tags')) return await renderTags();
    if (hash.startsWith('#/more')) return renderMore();
    if (hash.startsWith('#/users')) return await renderUsers();
    return await renderItems();
  } catch (err) {
    if (err.status !== 401) $('#app').innerHTML = `<div class="error-box">${esc(err.message)}</div>`;
  }
}

// ═════════════════════════ 商品列表 ═════════════════════════

const itemsFilter = { q: '', tag: '' };

async function renderItems() {
  const f = itemsFilter;
  $('#app').innerHTML = `
    <div class="page-head">
      <h1>商品</h1><span class="sub" id="items-sub"></span><span class="spacer"></span>
      <a class="button primary w-only" href="#/new">＋ 新建商品</a>
    </div>
    <div class="filters">
      <input id="i-q" type="search" placeholder="SN 片段，或任一属性的值" value="${esc(f.q)}" style="width:220px" spellcheck="false" autocapitalize="off" autocorrect="off">
      <select id="i-tag"><option value="">全部标签</option></select>
      <button id="i-clear" class="link" type="button">清除筛选</button>
    </div>
    <div class="notice" id="i-new" hidden></div>
    <div class="panel table-wrap">
      <table class="items item-table">
        <thead><tr><th>SN</th><th>名称</th><th>标签</th><th>所有者</th><th>最近修改</th><th class="num">次数</th></tr></thead>
        <tbody id="i-body"><tr><td colspan="6" class="loading">加载中…</td></tr></tbody>
      </table>
    </div>`;

  const load = async () => {
    const body = $('#i-body');
    try {
      const page = await api('GET', '/items' + qs({ q: f.q, tag: f.tag }));
      setTags(page.tags);
      // 标签筛选：按组别分组，只列出有商品在用的标签
      const usable = page.tags.filter((t) => t.use_count > 0 || String(t.id) === f.tag);
      $('#i-tag').innerHTML = '<option value="">全部标签</option>' + groupTags(usable).map(([g, list]) => `
        <optgroup label="${esc(g ?? '未分组')}">${list.map((t) => `<option value="${t.id}"${String(t.id) === f.tag ? ' selected' : ''}>${esc(t.name)}（${t.use_count}）</option>`).join('')}</optgroup>`).join('');
      $('#items-sub').textContent = `${page.total} 个商品` + (page.total > page.items.length ? `，显示最近修改的 ${page.items.length} 个` : '');

      // 关键词像一个 SN 但没有这个商品：提示新建
      const code = f.q.trim().toUpperCase();
      const box = $('#i-new');
      box.hidden = !(code && SN_RE.test(code) && !page.items.some((i) => i.item_code === code));
      if (!box.hidden) {
        box.innerHTML = `没有找到 SN 为 <b class="mono">${esc(code)}</b> 的商品${seesAll() ? '' : '，或没有权限查看'}。
          <a class="button primary small" href="#/new/${encodeURIComponent(code)}">新建商品 ${esc(code)}</a>`;
      }

      body.innerHTML = page.items.map((i) => `
        <tr data-code="${esc(i.item_code)}">
          <td class="sn">${esc(i.item_code)}</td>
          <td class="info">${i.name ? `<b>${esc(i.name)}</b>` : ''}</td>
          <td class="marks">${tagsHtml(i.tags)}</td>
          <td class="c-owner"${i.members.length ? ` title="负责人 ${esc(i.members.map((p) => p.name).join('、'))}"` : ''}>${esc(i.owner?.name ?? '—')}${i.members.length ? ` <span class="faint">+${i.members.length}</span>` : ''}</td>
          <td class="muted last">${esc(fmtShort(i.last_at))} · ${esc(i.last_user)}</td>
          <td class="num c-num">${i.change_count}</td>
        </tr>`).join('')
        || `<tr><td colspan="6" class="empty">${Object.values(f).some(Boolean) ? '没有符合条件的商品' : seesAll() ? '还没有商品。点右上角「新建商品」，或在顶部扫码。' : '还没有跟你有关的商品。你建的，以及把你设为所有者或负责人的，会显示在这里。点右上角「新建商品」，或在顶部扫码。'}</td></tr>`;
    } catch (err) {
      body.innerHTML = `<tr><td colspan="6"><div class="error-box">${esc(err.message)}</div></td></tr>`;
    }
  };

  $('#i-q').oninput = debounce((ev) => { f.q = ev.target.value.trim(); load(); }, 250);
  $('#i-tag').onchange = (ev) => { f.tag = ev.target.value; load(); };
  $('#i-clear').onclick = () => { Object.keys(f).forEach((k) => { f[k] = ''; }); renderItems(); };
  $('#i-body').addEventListener('click', (ev) => {
    const tr = ev.target.closest('tr[data-code]');
    if (tr) location.hash = itemHref(tr.dataset.code);
  });
  await load();
}

// ═════════════════════════ 属性表单（建档与维护共用） ═════════════════════════

// 一个属性的输入框。value：要显示的值
function attrInput(a, value) {
  const name = esc(a.key);
  const v = value ?? '';
  switch (a.type) {
    case 'user':
      return `<select name="${name}">${assigneeOptions(v || state.me.id, v ? { id: v, display_name: personName(v) } : null)}</select>`;
    case 'text':
      return `<input name="${name}" maxlength="${a.max_length}" value="${esc(v)}">`;
    case 'textarea':
      return `<textarea name="${name}" rows="2" maxlength="${a.max_length}">${esc(v)}</textarea>`;
    case 'integer':
    case 'number': {
      const step = a.type === 'integer' ? 1 : 'any';
      const input = `<input name="${name}" type="number" step="${step}" value="${esc(v)}">`;
      return a.unit ? `<div class="with-unit">${input}<span>${esc(a.unit)}</span></div>` : input;
    }
    case 'boolean':
      return `<select name="${name}"><option value="">（不填）</option>
        <option value="true"${v === true ? ' selected' : ''}>是</option><option value="false"${v === false ? ' selected' : ''}>否</option></select>`;
    case 'date':
      return `<input name="${name}" type="date" value="${esc(v)}">`;
    case 'datetime':
      return `<input name="${name}" type="datetime-local" value="${v ? toLocalInput(new Date(v)) : ''}">`;
    case 'select': {
      const opts = [...a.options];
      if (v && !opts.some((o) => o.value === v)) opts.push({ value: v, label: v });
      return `<select name="${name}"><option value="">（不填）</option>
        ${opts.map((o) => `<option value="${esc(o.value)}"${o.value === v ? ' selected' : ''}>${esc(o.label)}</option>`).join('')}</select>`;
    }
    default:
      return `<input name="${name}" value="${esc(v)}">`;
  }
}

// 标签编辑器（契约 8.4）：当前标签（可移除）+ 输入框（提示已有标签，回车添加，没有的保存时新建）+ 标签库。
// el._tags 中数字为已有标签的 id，字符串为要新建的标签名称
function renderTagEditor(el, a) {
  const tags = el._tags;
  const avail = state.tags.filter((t) => t.is_active && !tags.includes(t.id));
  const listId = `tag-names-${a.key}`;
  el.innerHTML = `
    <div class="marks">${tags.map((x, i) => {
      const rm = `<button type="button" data-rm="${i}" title="移除">×</button>`;
      return typeof x === 'number' ? tagBadge(state.tagMap[x] ?? { name: `#${x}` }, rm)
        : `<span class="mark tag new" title="保存时新建这个标签">${esc(x)}<small>新</small>${rm}</span>`;
    }).join('') || '<span class="muted">没有标签</span>'}</div>
    ${a.is_inactive ? '' : `<div class="tag-add">
      <input class="tag-input" list="${esc(listId)}" placeholder="输入名称回车添加，没有的会新建" maxlength="64">
      <datalist id="${esc(listId)}">${avail.map((t) => `<option value="${esc(t.name)}">${esc(t.group ?? '')}</option>`).join('')}</datalist>
      ${avail.length ? `<details class="tag-lib"${el._libOpen ? ' open' : ''}><summary>从标签库选择</summary>
        ${groupTags(avail).map(([g, list]) => `<div class="tag-group"><span class="k">${esc(g ?? '未分组')}</span>
          ${list.map((t) => `<button type="button" class="mark-opt" data-add="${t.id}" style="${tagStyle(t)}"${t.description ? ` title="${esc(t.description)}"` : ''}>+ ${esc(t.name)}</button>`).join('')}</div>`).join('')}
      </details>` : ''}
    </div>`}`;
  $$('[data-rm]', el).forEach((b) => { b.onclick = () => { el._tags = tags.filter((_, i) => i !== Number(b.dataset.rm)); renderTagEditor(el, a); }; });
  $$('[data-add]', el).forEach((b) => { b.onclick = () => { el._tags = [...tags, Number(b.dataset.add)]; renderTagEditor(el, a); }; });
  const lib = $('.tag-lib', el);
  if (lib) lib.ontoggle = () => { el._libOpen = lib.open; };
  const input = $('.tag-input', el);
  if (input) {
    input.onkeydown = (ev) => {
      if (ev.key !== 'Enter') return;
      ev.preventDefault();
      const name = input.value.replace(/[\r\n]+/g, ' ').trim();
      if (!name) return;
      const t = state.tags.find((x) => x.name.toLowerCase() === name.toLowerCase());
      if (t && !t.is_active) { toast(`标签「${t.name}」已停用，不能添加`, true); return; }
      if (t) { if (!el._tags.includes(t.id)) el._tags = [...el._tags, t.id]; }
      else if (!el._tags.some((x) => typeof x === 'string' && x.toLowerCase() === name.toLowerCase())) el._tags = [...el._tags, name];
      renderTagEditor(el, a);
      $('.tag-input', el)?.focus();
    };
  }
}

// 表单中出现的属性：启用的全部属性 + 已停用但当前有值的属性（只能清空）
function formAttrs(cur) {
  return state.attributes
    .filter((x) => x.is_active || cur[x.key])
    .sort((x, y) => y.is_system - x.is_system)
    .map((x) => ({ ...x.definition, is_inactive: !x.is_active, is_system: x.is_system }));
}

// 分组标题：基本属性之后、第一个用户定义的属性之前
const groupTitle = (list, i, x) => (!x.is_system && (i === 0 || list[i - 1].is_system)
  ? '<div class="section-title wide">其他属性</div>' : '');

// 属性表单的 HTML。cur：当前状态；draft：用户已填写但未保存的值（重新渲染时保留）
function attrFieldsHtml(attrs, cur, draft) {
  return attrs.map((a, i) => {
    const value = draft && a.key in draft ? draft[a.key] : cur[a.key]?.v;
    const wide = a.type === 'textarea' || a.type === 'tags' || a.type === 'files';
    return `${groupTitle(attrs, i, a)}
      <div class="field${wide ? ' wide' : ''}">
        <label>${esc(a.label)}${a.key === 'name' || a.key === 'owner' ? '<span class="req">*</span>' : ''}${a.is_inactive ? ' <span class="muted">（已停用）</span>' : ''}</label>
        ${a.type === 'tags' ? `<div class="tag-editor" data-key="${esc(a.key)}"></div>`
          : a.type === 'files' ? `<div class="file-editor" data-key="${esc(a.key)}"></div>`
            : a.type === 'users' ? `<div class="people-editor" data-key="${esc(a.key)}"></div>` : attrInput(a, value)}
        ${a.help ? `<div class="help">${esc(a.help)}</div>` : ''}
        <div class="err" data-err="changes.${esc(a.key)}"></div>
      </div>`;
  }).join('');
}

function bindTagEditors(root, attrs, cur, draft) {
  const valueOf = (a) => (draft && a.key in draft ? draft[a.key] : cur[a.key]?.v) ?? [];
  for (const a of attrs.filter((x) => x.type === 'tags')) {
    const el = $(`.tag-editor[data-key="${CSS.escape(a.key)}"]`, root);
    el._tags = [...valueOf(a)];
    renderTagEditor(el, a);
  }
  for (const a of attrs.filter((x) => x.type === 'files')) {
    mountFileEditor($(`.file-editor[data-key="${CSS.escape(a.key)}"]`, root), valueOf(a), a.is_inactive);
  }
  for (const a of attrs.filter((x) => x.type === 'users')) {
    mountPeopleEditor($(`.people-editor[data-key="${CSS.escape(a.key)}"]`, root), valueOf(a), $('select[name=owner]', root));
  }
}

// 读出表单中每个属性的值：空为 null；标签、附件、负责人为数组
function readValues(form, attrs) {
  const out = {};
  for (const a of attrs) {
    if (isSetType(a.type)) {
      const el = $(`.${{ tags: 'tag', files: 'file', users: 'people' }[a.type]}-editor[data-key="${CSS.escape(a.key)}"]`, form);
      if (el) out[a.key] = [...{ tags: el._tags, files: el._files, users: el._people }[a.type]];
      continue;
    }
    const input = form.elements.namedItem(a.key);
    if (!input) continue;
    const raw = input.value.trim();
    if (raw === '') { out[a.key] = null; continue; }
    switch (a.type) {
      case 'integer': case 'number': case 'user': out[a.key] = Number(raw); break;
      case 'boolean': out[a.key] = raw === 'true'; break;
      case 'datetime': out[a.key] = new Date(raw).toISOString(); break;
      default: out[a.key] = raw;
    }
  }
  return out;
}

// 与当前状态比较，只留下改动的项；标签、附件、负责人按集合比较，转成 {add, remove}
function diffValues(cur, values, attrs) {
  const changes = {};
  for (const a of attrs) {
    if (!(a.key in values)) continue;
    const before = cur[a.key]?.v ?? null;
    const after = values[a.key];
    if (isSetType(a.type)) {
      const b = before ?? [];
      const n = after ?? [];
      const add = n.filter((x) => !b.includes(x));
      const remove = b.filter((x) => !n.includes(x));
      if (add.length || remove.length) changes[a.key] = { add, remove };
    } else if (JSON.stringify(before) !== JSON.stringify(after)) {
      changes[a.key] = after;
    }
  }
  return changes;
}

// "＋ 新属性"：加入全局属性字典，然后重新渲染表单（保留已填写的内容）
function newAttrHtml() {
  return `
    <div class="new-attr a-only">
      <button type="button" class="link" data-new-attr>＋ 新属性</button>
      <div class="new-attr-form" hidden>
        <input data-na="label" placeholder="属性名称，如 颜色" maxlength="32">
        <select data-na="type">${Object.entries(NEW_ATTR_TYPES).map(([k, v]) => `<option value="${k}">${v}</option>`).join('')}</select>
        <button type="button" data-na-add>添加</button>
        <button type="button" class="link" data-na-cancel>取消</button>
        <div class="err" data-err="label"></div>
      </div>
    </div>`;
}

function bindNewAttr(form, rerender) {
  const box = $('.new-attr-form', form);
  $('[data-new-attr]', form).onclick = () => { box.hidden = false; $('[data-na=label]', box).focus(); };
  $('[data-na-cancel]', form).onclick = () => { box.hidden = true; };
  const add = async () => {
    try {
      const created = await api('POST', '/attributes', { label: $('[data-na=label]', box).value, type: $('[data-na=type]', box).value });
      await loadAttributes();
      toast(`已新增属性「${created.definition.label}」，所有商品都可以填写`);
      rerender(created.key);
    } catch (err) { showErrors(box, err); }
  };
  $('[data-na-add]', form).onclick = add;
  $('[data-na=label]', box).onkeydown = (ev) => { if (ev.key === 'Enter') { ev.preventDefault(); add(); } };
}

// ═════════════════════════ 新建商品 ═════════════════════════

async function renderNewItem(code, draft = null) {
  await Promise.all([loadAttributes(), loadTags(), loadAssignees()]);
  const attrs = formAttrs({});
  const requestId = uuid();
  $('#app').innerHTML = `
    <div class="page-head"><a href="#/">← 商品</a><h1>新建商品</h1><span class="sub">扫码或输入 SN，填写已知的信息。以后都可以在商品页「维护」。</span></div>
    <form class="panel register-form" id="new-form" novalidate>
      <div class="panel-body form">
        <div class="error-box form-error" hidden></div>
        <div class="field">
          <label>SN<span class="req">*</span></label>
          <input name="__sn" class="mono upper" value="${esc(draft?.__sn ?? code)}" placeholder="扫码或输入" autocomplete="off" spellcheck="false">
          <div class="err" data-err="item_code"></div>
        </div>
        <div class="attr-form">${attrFieldsHtml(attrs, {}, draft)}</div>
        ${newAttrHtml()}
        <div class="field">
          <label>说明</label>
          <input name="__note" maxlength="500" placeholder="选填，如 采购单号、来源" value="${esc(draft?.__note ?? '')}">
          <div class="err" data-err="note"></div>
        </div>
        <div class="form-actions">
          <a class="button" href="#/">取消</a>
          <button class="primary" type="submit">建档</button>
        </div>
      </div>
    </form>`;

  const form = $('#new-form');
  bindTagEditors(form, attrs, {}, draft);
  const keep = () => ({ ...readValues(form, attrs), __sn: form.__sn.value, __note: form.__note.value });
  bindNewAttr(form, (key) => {
    renderNewItem(code, keep());
    $(`[name="${CSS.escape(key)}"]`)?.focus();
  });

  // 扫码枪在 SN 后发送的回车：跳到下一项，不提交
  form.__sn.addEventListener('keydown', (ev) => {
    if (ev.key === 'Enter') { ev.preventDefault(); form.elements.namedItem('name')?.focus(); }
  });
  (form.__sn.value ? form.elements.namedItem('name') : form.__sn)?.focus();

  form.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const btn = $('button[type=submit]', form);
    const values = Object.fromEntries(Object.entries(readValues(form, attrs))
      .filter(([, v]) => v !== null && !(Array.isArray(v) && v.length === 0)));
    btn.disabled = true;
    try {
      const res = await api('POST', '/items', {
        request_id: requestId, item_code: form.__sn.value, values, note: form.__note.value,
      });
      const mine = seesAll() || values.owner === state.me.id || values.members?.includes(state.me.id);
      toast(`已建档 ${res.item_code}${mine ? '' : `，已交给 ${personName(values.owner)}`}`);
      location.hash = mine ? itemHref(res.item_code) : '#/';
    } catch (err) {
      if (err.status === 409) {
        const sn = form.__sn.value.trim().toUpperCase();
        err.errors = [{ field: 'item_code', message: `${err.message}。` }];
        showErrors(form, err);
        if (err.message.includes('已建档')) $('[data-err=item_code]', form).innerHTML += ` <a href="${itemHref(sn)}">打开 ${esc(sn)}</a>`;
      } else {
        showErrors(form, err);
      }
      btn.disabled = false;
    }
  });
}

// ═════════════════════════ 商品页 ═════════════════════════

const itemView = { code: null, data: null, editing: false, historyOpen: false };

async function renderItem(rawCode) {
  const code = rawCode.trim().toUpperCase();
  if (itemView.code !== code) Object.assign(itemView, { code, editing: false, historyOpen: false });
  let data;
  try {
    data = await api('GET', '/item' + qs({ code }));
  } catch (err) {
    if (err.status !== 404) throw err;
    $('#app').innerHTML = `
      <div class="page-head"><h1 class="item-title">${esc(code)}</h1></div>
      <div class="panel empty">
        ${esc(err.message)}。
        <div style="margin-top:12px" class="w-only"><a class="button primary" href="#/new/${encodeURIComponent(code)}">新建这个商品</a></div>
      </div>`;
    return;
  }
  setItemData(data);
  showItem();
}

function setItemData(data) {
  itemView.data = data;
  setTags(data.tags);
  addFiles(data.attachments);
  addPeople(data.people);
}

function showItem(draft = null) {
  const { item, changes, work_orders: orders, work_order_events: woEvents, can_edit: canEdit } = itemView.data;
  if (!canEdit) itemView.editing = false;
  const s = deriveState(changes);
  // 事件 = 修改记录 + 所绑工单的工单事件，按时间倒序合并（契约 D23）
  const events = [
    ...changes.map((c) => ({ at: c.recorded_at, src: 1, id: c.id, html: changeRow(c, s.prevById[c.id], false) })),
    ...woEvents.map((e) => ({ at: e.recorded_at, src: 2, id: e.id, html: woEventRow(e, false) })),
  ].sort((a, b) => (a.at < b.at ? 1 : a.at > b.at ? -1 : b.src - a.src || b.id - a.id));
  const open = orders.filter((o) => o.status === 'open');
  // 页头：名称作标题，SN 和建档、最近修改信息在下；标签紧随其后（契约 8.3：属性全部显示，名称和标签放在页头显示）
  const name = s.cur.name?.v;
  $('#app').innerHTML = `
    <div class="crumb"><a href="#/">商品</a> / <span class="mono">${esc(item.item_code)}</span></div>
    <div class="item-head">
      <div class="titles">
        <h1${name ? '' : ' class="item-title"'}>${esc(name ?? item.item_code)}</h1>
        <div class="meta"><span class="mono">${esc(item.item_code)}</span> · 建档于 ${esc(fmtLocal(item.created_at))} · ${esc(item.created_by)}${s.last && changes.length > 1 ? ` · 最近修改 ${esc(fmtShort(s.last.recorded_at))} · ${esc(s.last.user_name)}` : ''}</div>
      </div>
      <div class="actions" id="item-actions">${canEdit ? `
        <a class="button" href="#/work-orders/new/${encodeURIComponent(itemView.code)}">新建工单</a>
        <button class="primary" id="maintain" type="button">维护</button>` : canWrite() ? '<span class="muted">你负责它的工单，所以能查看</span>' : ''}
      </div>
    </div>
    <div class="item-tags" id="item-tags">${s.cur.tags ? fmtValue(s.cur.tags.a, s.cur.tags.v) : '<span class="faint">没有标签</span>'}</div>
    <section class="state plain" id="state-panel"></section>
    ${open.length ? `<section class="panel open-wo">
      <div class="panel-head"><h2>处理中的工单</h2><span class="muted">${open.length} 个</span></div>
      <div class="wo-list">${open.map((o) => `
        <div class="wo-item" data-wo="${esc(o.wo_id)}" title="点击查看工单">
          ${sevBadge(o.severity)}<b>${esc(o.title)}</b><span class="muted">截止 ${deadlineHtml(o)}</span>
          <span class="muted assignee">所有者 ${esc(o.assignee_name)}</span>
          <span class="wo-summary">${esc(o.summary ?? '')}</span>
        </div>`).join('')}</div>
    </section>` : ''}
    <details class="history panel" id="history"${itemView.historyOpen ? ' open' : ''}>
      <summary>事件 <span class="muted">${events.length} 条</span></summary>
      <div class="chg-list">${events.map((x) => x.html).join('')}</div>
    </details>`;
  $('#history').addEventListener('toggle', (ev) => { itemView.historyOpen = ev.target.open; });
  if (canEdit) $('#maintain').onclick = () => { itemView.editing = true; showMaintainForm(s); };
  bindWorkOrderClicks($('#app'));
  if (itemView.editing) showMaintainForm(s, draft); else showStateCard(s);
}

function showStateCard(s) {
  // 全部属性都显示（契约 8.3）：基本属性、启用的用户定义属性，以及已停用但当前有值的属性；没有值显示 —
  const attrs = formAttrs(s.cur);
  const extra = Object.keys(s.cur).filter((k) => !state.attrMap[k]).sort(byDictionary)
    .map((k) => ({ ...s.cur[k].a, is_system: false }));
  // 名称、标签已在页头显示
  const list = [...attrs, ...extra].filter((a) => a.key !== 'name' && a.key !== 'tags');
  const panel = $('#state-panel');
  panel.className = 'state plain';
  $('#item-actions').hidden = false;
  $('#item-tags').hidden = false;
  panel.innerHTML = `
      <div class="kv-grid">
        ${list.map((a, i) => {
          const c = s.cur[a.key];
          // 多行文本占两列；附件有图片时占整行，其余各占一列
          const span = a.type === 'textarea' ? ' span2' : a.type === 'files' && c ? ' wide' : '';
          return `${groupTitle(list, i, a)}<div class="kv${span}"${c ? ` title="${esc(`${fmtLocal(c.c.recorded_at)} · ${c.c.user_name}`)}"` : ''}>
            <span class="k">${esc(c?.a.label ?? a.label)}</span><span class="v">${c ? fmtValue(c.a, c.v) : '<span class="faint">—</span>'}</span></div>`;
        }).join('')}
      </div>`;
  panel.onclick = (ev) => {
    const kv = ev.target.closest('.kv[title]');
    if (kv && isTouch() && !ev.target.closest('a')) toast(`${$('.k', kv).textContent}：${kv.title}`);
  };
}

function showMaintainForm(s, draft = null) {
  // 所有者、负责人只有所有者和系统管理员能改（契约 U6）
  const attrs = formAttrs(s.cur).filter((a) => itemView.data.can_manage || (a.key !== 'owner' && a.key !== 'members'));
  const requestId = uuid();
  const panel = $('#state-panel');
  panel.className = 'panel state';
  $('#item-actions').hidden = true;
  $('#item-tags').hidden = true;
  panel.innerHTML = `
    <form id="maintain-form" novalidate>
      <div class="panel-head">
        <h2>维护</h2><span class="muted">直接修改，只保存改动的项</span>
      </div>
      <div class="panel-body form">
        <div class="error-box form-error" hidden></div>
        <div class="attr-form">${attrFieldsHtml(attrs, s.cur, draft)}</div>
        ${newAttrHtml()}
        <div class="field">
          <label>说明</label>
          <input name="__note" maxlength="500" placeholder="选填，如 销售给客户A、展会借用" value="${esc(draft?.__note ?? '')}">
          <div class="err" data-err="note"></div>
        </div>
        <div class="err" data-err="changes"></div>
        <div class="form-actions">
          <button type="button" id="cancel-maintain">取消</button>
          <button class="primary" type="submit">保存</button>
        </div>
      </div>
    </form>`;
  const form = $('#maintain-form');
  bindTagEditors(form, attrs, s.cur, draft);
  bindNewAttr(form, (key) => {
    showItem({ ...readValues(form, attrs), __note: form.__note.value });
    $(`#maintain-form [name="${CSS.escape(key)}"]`)?.focus();
  });
  $('#cancel-maintain').onclick = () => { itemView.editing = false; showItem(); };
  if (!draft) form.querySelector('input, textarea, select')?.focus();

  form.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const changes = diffValues(s.cur, readValues(form, attrs), attrs);
    if (!Object.keys(changes).length) {
      showErrors(form, { errors: [{ field: 'changes', message: '没有改动' }] });
      return;
    }
    const btn = $('button[type=submit]', form);
    btn.disabled = true;
    try {
      await api('POST', '/item/changes' + qs({ code: itemView.code }), {
        request_id: requestId, changes, note: form.__note.value,
      });
      toast(`已保存：改了 ${Object.keys(changes).length} 项`);
      itemView.editing = false;
      await renderItem(itemView.code); // 转交后可能已经看不到，会显示提示
    } catch (err) {
      showErrors(form, err);
      btn.disabled = false;
    }
  });
}

// ═════════════════════════ 全部事件 ═════════════════════════

async function renderEvents() {
  $('#app').innerHTML = `
    <div class="page-head"><h1>事件</h1><span class="sub">${seesAll() ? '所有' : '跟你有关的'}商品的建档、维护和工单事件，新的在前。点击工单事件查看工单</span></div>
    <div class="panel"><div class="chg-list" id="stream"></div>
      <div class="more"><button id="more" type="button" hidden>加载更多</button></div></div>`;
  bindWorkOrderClicks($('#stream'));
  let before = null;
  const load = async () => {
    const page = await api('GET', '/events' + qs({ before, limit: 50 }));
    addFiles(page.attachments);
    addPeople(page.people);
    $('#stream').insertAdjacentHTML('beforeend', page.events
      .map((e) => (e.type === 'change' ? changeRow(e.change, e.change.prev, true) : woEventRow(e.work_order, true))).join('')
      || (before ? '' : '<div class="empty">还没有事件</div>'));
    before = page.next_before;
    $('#more').hidden = !before;
  };
  $('#more').onclick = load;
  await load();
}

// ═════════════════════════ 工单列表 ═════════════════════════

const woFilter = { q: '', status: 'open', severity: '', assignee: '' };

async function renderWorkOrders() {
  await loadAssignees();
  const f = woFilter;
  const opt = (map, value) => Object.entries(map).map(([k, v]) => `<option value="${k}"${k === value ? ' selected' : ''}>${v}</option>`).join('');
  $('#app').innerHTML = `
    <div class="page-head">
      <h1>工单</h1><span class="sub" id="wo-sub"></span><span class="spacer"></span>
      <a class="button primary w-only" href="#/work-orders/new">＋ 新建工单</a>
    </div>
    <div class="filters">
      <input id="w-q" type="search" placeholder="标题、简介、SN 或编号" value="${esc(f.q)}" style="width:220px" autocapitalize="off" autocorrect="off">
      <select id="w-status">${opt({ open: '处理中', closed: '已关闭', all: '全部状态' }, f.status)}</select>
      <select id="w-sev"><option value="">全部严重程度</option>${opt(SEVERITY, f.severity)}</select>
      <select id="w-assignee"><option value="">全部人员</option>${canWrite() ? `<option value="me"${f.assignee === 'me' ? ' selected' : ''}>我的</option>` : ''}
        ${state.assignees.map((u) => `<option value="${u.id}"${String(u.id) === f.assignee ? ' selected' : ''}>${esc(u.display_name)}</option>`).join('')}</select>
    </div>
    <div class="panel table-wrap">
      <table class="items wo-table">
        <thead><tr><th>编号</th><th>标题</th><th>严重程度</th><th>截止</th><th>商品</th><th>所有者</th><th>状态</th><th>最新简介</th><th>最近更新</th></tr></thead>
        <tbody id="w-body"><tr><td colspan="9" class="loading">加载中…</td></tr></tbody>
      </table>
    </div>`;
  const load = async () => {
    const body = $('#w-body');
    try {
      const page = await api('GET', '/work-orders' + qs(f));
      $('#wo-sub').textContent = `${page.total} 个工单` + (page.total > page.work_orders.length ? `，显示前 ${page.work_orders.length} 个` : '');
      body.innerHTML = page.work_orders.map((o) => `
        <tr data-wo="${esc(o.wo_id)}">
          <td class="sn">${esc(o.wo_no)}</td>
          <td class="info"><b>${esc(o.title)}</b></td>
          <td class="c-sev">${sevBadge(o.severity)}</td>
          <td class="c-deadline">${o.deadline ? `<span class="m-only muted">截止 </span>` : ''}${deadlineHtml(o)}</td>
          <td class="c-item">${o.item_code ? `<a class="sn" href="${itemHref(o.item_code)}">${esc(o.item_code)}</a> <span class="muted">${esc(o.item_name ?? '')}</span>` : '<span class="faint">—</span>'}</td>
          <td class="c-assignee assignee"${o.members.length ? ` title="负责人 ${esc(o.members.map((p) => p.name).join('、'))}"` : ''}>${esc(o.assignee_name)}${o.members.length ? ` <span class="faint">+${o.members.length}</span>` : ''}</td>
          <td class="c-status">${o.status === 'open' ? '<span class="badge">处理中</span>' : '<span class="badge gray">已关闭</span>'}</td>
          <td class="summary-cell">${esc(o.summary ?? '')}</td>
          <td class="muted last">${esc(fmtShort(o.last_at))} · ${esc(o.last_user)}</td>
        </tr>`).join('')
        || `<tr><td colspan="9" class="empty">${f.q || f.severity || f.assignee || f.status !== 'open' ? '没有符合条件的工单' : '没有处理中的工单'}</td></tr>`;
    } catch (err) {
      body.innerHTML = `<tr><td colspan="9"><div class="error-box">${esc(err.message)}</div></td></tr>`;
    }
  };
  $('#w-q').oninput = debounce((ev) => { f.q = ev.target.value.trim(); load(); }, 250);
  $('#w-status').onchange = (ev) => { f.status = ev.target.value; load(); };
  $('#w-sev').onchange = (ev) => { f.severity = ev.target.value; load(); };
  $('#w-assignee').onchange = (ev) => { f.assignee = ev.target.value; load(); };
  bindWorkOrderClicks($('#w-body'));
  await load();
}

// ═════════════════════════ 新建工单 ═════════════════════════

async function renderNewWorkOrder(code) {
  await loadAssignees();
  const requestId = uuid();
  const back = code ? itemHref(code) : '#/work-orders';
  $('#app').innerHTML = `
    <div class="page-head"><a href="${back}">← ${code ? esc(code) : '工单'}</a><h1>新建工单</h1></div>
    <form class="panel register-form" id="wo-form" novalidate>
      <div class="panel-body form">
        <div class="error-box form-error" hidden></div>
        <div class="field">
          <label>标题<span class="req">*</span></label>
          <input name="title" maxlength="100" placeholder="如 频繁卡纸、屏幕亮点">
          <div class="err" data-err="title"></div>
        </div>
        <div class="field">
          <label>严重程度<span class="req">*</span></label>
          <div class="sev-pick">${Object.entries(SEVERITY).map(([k, v], i) => `
            <label class="check"><input type="radio" name="severity" value="${k}"${i === 0 ? ' checked' : ''}>${sevBadge(k)}</label>`).join('')}</div>
          <div class="err" data-err="severity"></div>
        </div>
        <div class="field">
          <label>截止日期</label>
          <input name="deadline" type="date" style="max-width:200px">
          <div class="err" data-err="deadline"></div>
        </div>
        <div class="field">
          <label>所有者<span class="req">*</span></label>
          <select name="assignee_id" style="max-width:280px">${assigneeOptions(state.me.id)}</select>
          <div class="err" data-err="assignee_id"></div>
        </div>
        <div class="field">
          <label>负责人</label>
          <div class="people-editor" data-members></div>
          <div class="err" data-err="members"></div>
        </div>
        <div class="field">
          <label>商品 SN</label>
          <input name="item_code" class="mono upper" value="${esc(code)}" placeholder="选填，创建后不能修改" list="wo-item-suggest" autocomplete="off" spellcheck="false" style="max-width:280px">
          <datalist id="wo-item-suggest"></datalist>
          <div class="err" data-err="item_code"></div>
        </div>
        <div class="field">
          <label>简介</label>
          <textarea name="summary" rows="3" maxlength="500" placeholder="选填，如 客户来电反映，待上门检查"></textarea>
          <div class="err" data-err="summary"></div>
        </div>
        <div class="field">
          <label>附件</label>
          <div class="file-editor" id="wo-files"></div>
          <div class="err" data-err="attachments"></div>
        </div>
        <div class="done-box">
          <label class="check"><input type="checkbox" name="done">已完成<span class="muted">（事情已经处理好，只是补记一下：创建后直接关闭）</span></label>
          <div class="field" data-conclusion hidden>
            <label>结论<span class="req">*</span></label>
            <textarea name="conclusion" rows="2" maxlength="500" placeholder="如 现场更换搓纸轮，客户确认正常"></textarea>
            <div class="err" data-err="conclusion"></div>
          </div>
        </div>
        <div class="form-actions">
          <a class="button" href="${back}">取消</a>
          <button class="primary" type="submit">创建</button>
        </div>
      </div>
    </form>`;
  const form = $('#wo-form');
  mountFileEditor($('#wo-files'), []);
  mountPeopleEditor($('[data-members]', form), [], form.elements.assignee_id);
  // 只提示自己能改的商品（契约 G11）
  form.elements.item_code.addEventListener('input', debounce(async (ev) => {
    const q = ev.target.value.trim();
    if (!q) return;
    const items = await api('GET', '/suggest/items' + qs({ q, editable: true })).catch(() => []);
    $('#wo-item-suggest').innerHTML = items.map((i) => `<option value="${esc(i)}">`).join('');
  }, 200));
  form.elements.title.focus();
  form.elements.item_code.addEventListener('keydown', (ev) => { if (ev.key === 'Enter') { ev.preventDefault(); form.elements.summary.focus(); } });
  form.elements.done.onchange = () => {
    const done = form.elements.done.checked;
    $('[data-conclusion]', form).hidden = !done;
    $('button[type=submit]', form).textContent = done ? '创建并关闭' : '创建';
    if (done) form.elements.conclusion.focus();
  };
  form.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const btn = $('button[type=submit]', form);
    btn.disabled = true;
    try {
      const res = await api('POST', '/work-orders', {
        request_id: requestId, title: form.elements.title.value, severity: form.elements.severity.value,
        deadline: form.elements.deadline.value, item_code: form.elements.item_code.value, summary: form.elements.summary.value,
        attachments: $('#wo-files')._files, assignee_id: Number(form.elements.assignee_id.value) || null,
        members: $('[data-members]', form)._people,
        done: form.elements.done.checked, conclusion: form.elements.done.checked ? form.elements.conclusion.value : null,
      });
      toast(`已${form.elements.done.checked ? '创建并关闭' : '创建'}工单 ${res.wo_id.slice(0, 8).toUpperCase()}`);
      const sn = form.elements.item_code.value.trim().toUpperCase();
      if (sn) { itemView.code = null; location.hash = itemHref(sn); } else location.hash = '#/work-orders';
    } catch (err) {
      showErrors(form, err);
      btn.disabled = false;
    }
  });
}

// ═════════════════════════ 工单预览 ═════════════════════════

async function openWorkOrder(id) {
  const dlg = $('#wo-dialog');
  let data;
  try {
    [data] = await Promise.all([api('GET', '/work-order' + qs({ id })), canWrite() ? loadAssignees() : null]);
  } catch (err) {
    if (!dlg.open || err.status !== 404) toast(err.message, true);
    return false;
  }
  const o = data.work_order;
  addFiles(data.attachments);
  addPeople(Object.fromEntries(o.members.map((p) => [p.id, p.name])));
  const evLine = (e) => {
    const what = [];
    if (e.action === 'create') what.push(...createPeople(e));
    else if (woChanges(e).length) what.push(woChanges(e).join(''));
    return `<div class="wo-ev">
      <span class="chg-time">${esc(fmtShort(e.recorded_at))}</span>
      <span><b>${{ create: '创建', update: '更新', close: '关闭' }[e.action]}</b>${what.length ? ' · ' + what.join(' · ') : ''}
        ${e.summary ? `<div class="wo-ev-summary">${esc(e.summary)}</div>` : ''}${filesHtml(e.attachments)}</span>
      <span class="chg-user">${esc(e.user_name)}</span></div>`;
  };
  dlg.innerHTML = `
    <div class="dlg-head">
      <span class="wo-no">${esc(o.wo_no)}</span>
      <h2>${esc(o.title)}</h2>
      ${o.status === 'open' ? '<span class="badge">处理中</span>' : '<span class="badge gray">已关闭</span>'}
      <span class="spacer"></span>
      <button type="button" class="link" data-close title="关闭预览">✕</button>
    </div>
    <div class="dlg-body">
      <div class="kv-grid">
        <div class="kv"><span class="k">严重程度</span><span class="v">${sevBadge(o.severity)}</span></div>
        <div class="kv"><span class="k">截止日期</span><span class="v">${deadlineHtml(o)}</span></div>
        <div class="kv"><span class="k">所有者</span><span class="v">${esc(o.assignee_name)}</span></div>
        <div class="kv"><span class="k">负责人</span><span class="v">${o.members.length ? namesHtml(o.members) : '<span class="faint">—</span>'}</span></div>
        <div class="kv"><span class="k">商品</span><span class="v">${o.item_code ? `<a href="${itemHref(o.item_code)}" data-close>${esc(o.item_code)}</a> <span class="muted">${esc(o.item_name ?? '')}</span>` : '<span class="faint">—</span>'}</span></div>
        <div class="kv"><span class="k">创建</span><span class="v">${esc(fmtLocal(o.created_at))} · ${esc(o.created_by)}</span></div>
      </div>
      <h3 class="wo-ev-title">工单事件 <span class="muted">${data.events.length} 条</span></h3>
      <div class="wo-evs">${data.events.map(evLine).join('')}</div>
      ${o.status === 'open' && !o.can_edit && canWrite() ? '<div class="readonly-note">你负责它绑定的商品，所以能查看这个工单；更新和关闭由工单的所有者、负责人处理。</div>' : ''}
      ${o.status === 'open' && o.can_edit ? `
      <div class="form-actions wo-act-bar">
        <button type="button" class="primary" data-act="update">更新</button>
        <button type="button" class="danger-outline" data-act="close">关闭工单</button>
      </div>
      <form class="wo-act" novalidate hidden>
        <input type="hidden" name="action" value="update">
        <h3 class="wo-act-title" data-act-title>更新工单</h3>
        <div class="error-box form-error" hidden></div>
        <div class="upd-only wo-act-grid">
          <div class="field"><label>标题</label><input name="title" maxlength="100" value="${esc(o.title)}"><div class="err" data-err="title"></div></div>
          <div class="field"><label>严重程度</label><select name="severity">${Object.entries(SEVERITY).map(([k, v]) => `<option value="${k}"${k === o.severity ? ' selected' : ''}>${v}</option>`).join('')}</select></div>
          <div class="field"><label>截止日期</label><input name="deadline" type="date" value="${esc(o.deadline ?? '')}"><div class="err" data-err="deadline"></div></div>
          ${o.can_manage ? `<div class="field"><label>所有者</label><select name="assignee_id">${assigneeOptions(o.assignee_id, { id: o.assignee_id, display_name: o.assignee_name })}</select><div class="err" data-err="assignee_id"></div></div>
          <div class="field wide"><label>负责人</label><div class="people-editor" data-members></div><div class="err" data-err="members"></div></div>` : ''}
        </div>
        <div class="field">
          <label data-summary-label>最新状态<span class="req">*</span></label>
          <textarea name="summary" rows="2" maxlength="500" placeholder="如 配件已到，约明天上门"></textarea>
          <div class="err" data-err="summary"></div>
          <div class="err" data-err="action"></div>
        </div>
        <div class="field">
          <label>附件</label>
          <div class="file-editor" data-wo-files></div>
          <div class="err" data-err="attachments"></div>
        </div>
        <div class="form-actions"><button type="button" data-cancel>取消</button><button class="primary" type="submit">保存</button></div>
      </form>` : ''}
    </div>`;
  $$('[data-close]', dlg).forEach((el) => el.addEventListener('click', () => dlg.close()));
  dlg.onclick = (ev) => { if (ev.target === dlg) dlg.close(); };

  const form = $('.wo-act', dlg);
  if (form) {
    const requestId = uuid();
    mountFileEditor($('[data-wo-files]', form), []);
    const bar = $('.wo-act-bar', dlg);
    // 默认只看；点"更新"或"关闭工单"才展开对应的表单（取消则收起，已填的内容清掉）
    const memberIds = o.members.map((p) => p.id);
    const openForm = (action) => {
      form.reset();
      if (o.can_manage) {
        $$('.help', form).forEach((h) => h.remove());
        const sel = form.elements.assignee_id;
        sel.replaceWith(sel.cloneNode(true)); // 去掉上次打开时绑定的事件
        form.elements.assignee_id.value = o.assignee_id;
        mountPeopleEditor($('[data-members]', form), memberIds, form.elements.assignee_id);
      }
      form.elements.action.value = action;
      mountFileEditor($('[data-wo-files]', form), []);
      showErrors(form, null);
      sync();
      bar.hidden = true;
      form.hidden = false;
      form.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
      form.elements.summary.focus({ preventScroll: true });
    };
    $$('[data-act]', bar).forEach((b) => { b.onclick = () => openForm(b.dataset.act); });
    $('[data-cancel]', form).onclick = () => { form.hidden = true; bar.hidden = false; };
    const sync = () => {
      const closing = form.elements.action.value === 'close';
      $('[data-act-title]', form).textContent = closing ? '关闭工单' : '更新工单';
      $('.upd-only', form).hidden = closing;
      $('[data-summary-label]', form).innerHTML = `${closing ? '结论' : '最新状态'}<span class="req">*</span>`;
      form.elements.summary.placeholder = closing ? '如 已更换定影器，客户确认正常' : '如 配件已到，约明天上门';
      $('button[type=submit]', form).textContent = closing ? '关闭工单' : '保存';
      $('button[type=submit]', form).classList.toggle('danger', closing);
    };
    form.addEventListener('submit', async (ev) => {
      ev.preventDefault();
      const closing = form.elements.action.value === 'close';
      // 只提交改了的项
      const body = {
        request_id: requestId, action: closing ? 'close' : 'update', summary: form.elements.summary.value,
        attachments: $('[data-wo-files]', form)._files,
      };
      if (!closing) {
        if (form.elements.title.value.trim() !== o.title) body.title = form.elements.title.value;
        if (form.elements.severity.value !== o.severity) body.severity = form.elements.severity.value;
        if (form.elements.deadline.value !== (o.deadline ?? '')) body.deadline = form.elements.deadline.value;
        if (o.can_manage) {
          if (Number(form.elements.assignee_id.value) !== o.assignee_id) body.assignee_id = Number(form.elements.assignee_id.value);
          const now = $('[data-members]', form)._people;
          const add = now.filter((x) => !memberIds.includes(x));
          const remove = memberIds.filter((x) => !now.includes(x));
          if (add.length || remove.length) body.members = { add, remove };
        }
        if (o.deadline && !form.elements.deadline.value) {
          showErrors(form, { errors: [{ field: 'deadline', message: '截止日期设置后不能清空' }] });
          return;
        }
      }
      const btn = $('button[type=submit]', form);
      btn.disabled = true;
      try {
        await api('POST', '/work-order/events' + qs({ id: o.wo_id }), body);
        toast(closing ? `已关闭工单 ${o.wo_no}` : `已更新工单 ${o.wo_no}`);
        if (!await openWorkOrder(o.wo_id)) dlg.close(); // 转交后可能已经看不到
        route(); // 刷新背后的页面
      } catch (err) {
        showErrors(form, err);
        btn.disabled = false;
      }
    });
  }
  if (!dlg.open) dlg.showModal();
  return true;
}

// ═════════════════════════ 更多（手机） ═════════════════════════

function renderMore() {
  $('#app').innerHTML = `
    <div class="page-head"><h1>更多</h1></div>
    <div class="panel menu">
      <a href="#/tags">标签</a>
      <a href="#/attributes">商品属性</a>
      <a href="#/users" class="a-only">用户</a>
    </div>
    <div class="panel menu" style="margin-top:16px">
      <div class="menu-me">${esc(state.me.display_name)}（${esc(state.me.username)}）${roleBadge(state.me.role)}</div>
      <a href="#/more" id="more-pw">修改密码</a>
      <button type="button" class="danger-text" id="more-logout">退出登录</button>
    </div>`;
  $('#more-pw').onclick = (ev) => { ev.preventDefault(); openPasswordDialog(); };
  $('#more-logout').onclick = logout;
}

// ═════════════════════════ 用户（只有系统管理员） ═════════════════════════

async function renderUsers() {
  if (!isAdmin()) {
    $('#app').innerHTML = '<div class="readonly-note">用户管理只有系统管理员能使用。</div>';
    return;
  }
  const users = await api('GET', '/users');
  $('#app').innerHTML = `
    <div class="page-head">
      <a class="m-only" href="#/more">← 更多</a>
      <h1>用户</h1>
      <span class="sub">${users.length} 个。系统管理员管理用户和商品属性；用户只能看到跟自己有关的商品和工单；审阅者能看全部，不能修改。用户不能删除，不再使用请停用</span>
      <span class="spacer"></span>
      <button class="primary" id="new-user" type="button">＋ 新建用户</button>
    </div>
    <div class="panel table-wrap">
      <table class="items user-table">
        <thead><tr><th>用户名</th><th>显示名</th><th>角色</th><th>状态</th><th class="num">处理中的工单</th><th>最近修改</th></tr></thead>
        <tbody id="u-body">${users.map((u) => `
          <tr data-user="${u.id}"${u.is_active ? '' : ' class="inactive"'} title="点击编辑">
            <td class="sn">${esc(u.username)}</td>
            <td class="c-name">${esc(u.display_name)}${u.id === state.me.id ? ' <span class="muted">（我）</span>' : ''}</td>
            <td class="c-role">${roleBadge(u.role)}</td>
            <td>${u.is_active ? '<span class="badge">启用</span>' : '<span class="badge gray">已停用</span>'}</td>
            <td class="num c-open">${u.open_work_orders || '<span class="faint">0</span>'}</td>
            <td class="muted last">${esc(fmtShort(u.updated_at))}${u.updated_by ? ` · ${esc(u.updated_by)}` : ''}</td>
          </tr>`).join('')}</tbody>
      </table>
    </div>`;
  $('#new-user').onclick = () => openUserDialog(null);
  $('#u-body').onclick = (ev) => {
    const tr = ev.target.closest('tr[data-user]');
    if (tr) openUserDialog(users.find((u) => u.id === Number(tr.dataset.user)));
  };
}

function openUserDialog(u) {
  const dlg = $('#dlg');
  const self = u?.id === state.me.id;
  dlg.innerHTML = `
    <form novalidate>
      <div class="dlg-head"><h2>${u ? `编辑用户 <span class="mono muted">${esc(u.username)}</span>` : '新建用户'}</h2><span class="spacer"></span>
        <button type="button" class="link" data-close title="关闭">✕</button></div>
      <div class="dlg-body form">
        <div class="error-box form-error" hidden></div>
        ${u ? '' : `<div class="field"><label>用户名<span class="req">*</span></label>
          <input name="username" maxlength="32" autocomplete="off" autocapitalize="off" autocorrect="off" spellcheck="false" placeholder="登录用，如 zhang；创建后不能修改">
          <div class="err" data-err="username"></div></div>`}
        <div class="field"><label>显示名<span class="req">*</span></label>
          <input name="display_name" maxlength="64" value="${esc(u?.display_name ?? '')}" placeholder="如 张工"><div class="err" data-err="display_name"></div></div>
        <div class="field"><label>角色<span class="req">*</span></label>
          <div class="sev-pick">${Object.entries(ROLES).map(([k, v]) => `
            <label class="check"><input type="radio" name="role" value="${k}"${(u?.role ?? 'user') === k ? ' checked' : ''}${self ? ' disabled' : ''}>${v}</label>`).join('')}</div>
          <div class="help">系统管理员：看和改全部，管理用户和商品属性。用户：录入商品、处理工单，只能看到自己是所有者或负责人的。审阅者：能看全部，不能修改，不能做所有者、负责人。${self ? '不能修改自己的角色。' : ''}</div>
          <div class="err" data-err="role"></div></div>
        <div class="field"><label>${u ? '重置密码' : '初始密码<span class="req">*</span>'}</label>
          <input name="password" type="text" autocomplete="new-password" spellcheck="false" placeholder="${u ? '不填则不变；' : ''}至少 8 位，告诉对方后请其登录后自行修改">
          <div class="err" data-err="password"></div></div>
        ${u ? `<label class="check"><input type="checkbox" name="active"${u.is_active ? ' checked' : ''}${self ? ' disabled' : ''}>启用<span class="muted">（停用后立即退出登录，不能再登录；历史记录照常显示）</span></label>
          <div class="err" data-err="is_active"></div>` : ''}
        <div class="form-actions"><button type="button" data-close>取消</button><button class="primary" type="submit">保存</button></div>
      </div>
    </form>`;
  const form = $('form', dlg);
  const el = form.elements;
  $$('[data-close]', dlg).forEach((b) => { b.onclick = () => dlg.close(); });
  dlg.onclick = (ev) => { if (ev.target === dlg) dlg.close(); };
  form.onsubmit = async (ev) => {
    ev.preventDefault();
    const btn = $('button[type=submit]', form);
    btn.disabled = true;
    try {
      if (u) {
        const body = { display_name: el.display_name.value, password: el.password.value || null };
        if (!self) Object.assign(body, { role: el.role.value, is_active: el.active.checked });
        await api('PUT', `/users/${u.id}`, body);
        toast(`已保存用户「${el.display_name.value.trim()}」`);
        if (self) { state.me = await api('GET', '/me'); applyMe(); }
      } else {
        const created = await api('POST', '/users', {
          username: el.username.value, display_name: el.display_name.value, role: el.role.value, password: el.password.value,
        });
        toast(`已新建用户 ${created.username}`);
      }
      dlg.close();
      await loadAssignees();
      await renderUsers();
    } catch (err) {
      showErrors(form, err);
      btn.disabled = false;
    }
  };
  dlg.showModal();
  (u ? el.display_name : el.username).focus();
}

function openPasswordDialog() {
  const dlg = $('#dlg');
  dlg.innerHTML = `
    <form novalidate>
      <div class="dlg-head"><h2>修改密码</h2><span class="spacer"></span>
        <button type="button" class="link" data-close title="关闭">✕</button></div>
      <div class="dlg-body form">
        <div class="error-box form-error" hidden></div>
        <input name="username" autocomplete="username" value="${esc(state.me.username)}" hidden>
        <div class="field"><label>当前密码<span class="req">*</span></label>
          <input name="old_password" type="password" autocomplete="current-password"><div class="err" data-err="old_password"></div></div>
        <div class="field"><label>新密码<span class="req">*</span></label>
          <input name="new_password" type="password" autocomplete="new-password" placeholder="至少 8 位"><div class="err" data-err="new_password"></div></div>
        <div class="field"><label>再输入一次<span class="req">*</span></label>
          <input name="again" type="password" autocomplete="new-password"><div class="err" data-err="again"></div></div>
        <div class="help">改完后，其他设备上的登录会失效，需要用新密码重新登录。</div>
        <div class="form-actions"><button type="button" data-close>取消</button><button class="primary" type="submit">保存</button></div>
      </div>
    </form>`;
  const form = $('form', dlg);
  const el = form.elements;
  $$('[data-close]', dlg).forEach((b) => { b.onclick = () => dlg.close(); });
  dlg.onclick = (ev) => { if (ev.target === dlg) dlg.close(); };
  form.onsubmit = async (ev) => {
    ev.preventDefault();
    if (el.new_password.value !== el.again.value) {
      showErrors(form, { errors: [{ field: 'again', message: '两次输入的新密码不一样' }] });
      return;
    }
    const btn = $('button[type=submit]', form);
    btn.disabled = true;
    try {
      await api('POST', '/me/password', { old_password: el.old_password.value, new_password: el.new_password.value });
      dlg.close();
      toast('密码已修改');
    } catch (err) {
      showErrors(form, err);
      btn.disabled = false;
    }
  };
  dlg.showModal();
  el.old_password.focus();
}

// ═════════════════════════ 标签（标签字典） ═════════════════════════

async function renderTags() {
  await loadTags();
  $('#app').innerHTML = `
    <div class="page-head">
      <a class="m-only" href="#/more">← 更多</a>
      <h1>标签</h1>
      <span class="sub">${state.tags.length} 个。名称不能重复；改名、改颜色只影响当前显示，历史事件按当时的样子显示。不再使用请停用</span>
      <span class="spacer"></span>
      <button class="primary w-only" id="new-tag" type="button">＋ 新建标签</button>
    </div>
    <div class="panel table-wrap">
      <table class="items tag-table">
        <thead><tr><th>标签</th><th>组别</th><th>描述</th><th>备注</th><th class="num">商品</th><th>状态</th></tr></thead>
        <tbody id="t-body">${state.tags.map((t) => `
          <tr data-tag="${t.id}"${t.is_active ? '' : ' class="inactive"'}${canWrite() ? ' title="点击编辑"' : ''}>
            <td>${tagBadge(t)}</td>
            <td class="c-group">${esc(t.group ?? '')}</td>
            <td class="summary-cell">${esc(t.description ?? '')}</td>
            <td class="summary-cell muted">${esc(t.remark ?? '')}</td>
            <td class="num c-count">${t.use_count ? `<a href="#/" data-filter="${t.id}" title="查看带这个标签的商品">${t.use_count}</a>` : '<span class="faint">0</span>'}</td>
            <td>${t.is_active ? '<span class="badge">启用</span>' : '<span class="badge gray">已停用</span>'}</td>
          </tr>`).join('') || '<tr><td colspan="6" class="empty">还没有标签</td></tr>'}</tbody>
      </table>
    </div>`;
  $('#new-tag').onclick = () => openTagDialog(null);
  $('#t-body').onclick = (ev) => {
    const filter = ev.target.closest('[data-filter]');
    if (filter) {
      ev.preventDefault();
      Object.assign(itemsFilter, { q: '', tag: filter.dataset.filter });
      location.hash = '#/';
      return;
    }
    const tr = ev.target.closest('tr[data-tag]');
    if (tr && canWrite()) openTagDialog(state.tagMap[tr.dataset.tag]);
  };
}

function openTagDialog(t) {
  const dlg = $('#tag-dialog');
  const groups = [...new Set(state.tags.map((x) => x.group).filter(Boolean))];
  let color = t?.color ?? '';
  dlg.innerHTML = `
    <form class="tag-form" novalidate>
      <div class="dlg-head"><h2>${t ? '编辑标签' : '新建标签'}</h2><span class="spacer"></span>
        <button type="button" class="link" data-close title="关闭">✕</button></div>
      <div class="dlg-body form">
        <div class="error-box form-error" hidden></div>
        <div class="field"><label>名称<span class="req">*</span></label>
          <input name="name" maxlength="64" value="${esc(t?.name ?? '')}" placeholder="如 已售出、LJ-M404、客户A"><div class="err" data-err="name"></div></div>
        <div class="field"><label>组别</label>
          <input name="group" maxlength="32" list="tag-groups" value="${esc(t?.group ?? '')}" placeholder="选填，如 状态、位置、型号、客户">
          <datalist id="tag-groups">${groups.map((g) => `<option value="${esc(g)}">`).join('')}</datalist>
          <div class="err" data-err="group"></div></div>
        <div class="field"><label>颜色</label>
          <div class="swatches">
            <button type="button" class="swatch none" data-color="" title="默认颜色">—</button>
            ${TAG_COLORS.map((c) => `<button type="button" class="swatch" data-color="${c}" style="--tag:${c}" title="${c}"></button>`).join('')}
            <input type="color" name="custom" title="其他颜色" value="${esc(color || '#1e6fd9')}">
            <span class="preview"></span>
          </div>
          <div class="err" data-err="color"></div></div>
        <div class="field"><label>描述</label>
          <input name="description" maxlength="200" value="${esc(t?.description ?? '')}" placeholder="选填：这个标签表示什么"><div class="err" data-err="description"></div></div>
        <div class="field"><label>备注</label>
          <textarea name="remark" rows="2" maxlength="500">${esc(t?.remark ?? '')}</textarea><div class="err" data-err="remark"></div></div>
        ${t ? `<label class="check"><input type="checkbox" name="active"${t.is_active ? ' checked' : ''}>启用<span class="muted">（停用后不能再添加到商品，已有的照常显示）</span></label>` : ''}
        <div class="form-actions"><button type="button" data-close>取消</button><button class="primary" type="submit">保存</button></div>
      </div>
    </form>`;
  const form = $('form', dlg);
  const el = form.elements;
  const sync = () => {
    $$('.swatch', form).forEach((b) => b.classList.toggle('on', b.dataset.color === color));
    $('.preview', form).innerHTML = tagBadge({ name: el.name.value.trim() || '预览', color: color || null });
  };
  $$('.swatch', form).forEach((b) => { b.onclick = () => { color = b.dataset.color; sync(); }; });
  el.custom.oninput = () => { color = el.custom.value; sync(); };
  el.name.oninput = sync;
  sync();
  $$('[data-close]', dlg).forEach((b) => { b.onclick = () => dlg.close(); });
  dlg.onclick = (ev) => { if (ev.target === dlg) dlg.close(); };
  form.onsubmit = async (ev) => {
    ev.preventDefault();
    const body = {
      name: el.name.value, group: el.group.value, color, description: el.description.value, remark: el.remark.value,
      is_active: t ? el.active.checked : true,
    };
    const btn = $('button[type=submit]', form);
    btn.disabled = true;
    try {
      const saved = t ? await api('PUT', `/tags/${t.id}`, body) : await api('POST', '/tags', body);
      dlg.close();
      toast(t ? `已保存标签「${saved.name}」` : `已新建标签「${saved.name}」`);
      await renderTags();
    } catch (err) {
      showErrors(form, err);
      btn.disabled = false;
    }
  };
  dlg.showModal();
  el.name.focus();
}

// ═════════════════════════ 商品属性（属性字典） ═════════════════════════

async function renderAttributes() {
  await loadAttributes();
  const app = $('#app');
  app.innerHTML = `
    <div class="page-head">
      <a class="m-only" href="#/more">← 更多</a>
      <h1>商品属性</h1>
      <span class="sub">所有商品共用这些属性，全部显示在商品页。名称、标签、备注、附件是基本属性，不能停用；其他是用户定义的属性。类型创建后不可修改；属性不能删除，不再使用请停用</span>
    </div>
    ${isAdmin() ? '' : '<div class="readonly-note">商品属性只有系统管理员能修改。</div>'}
    <form id="attr-form" class="editor-layout" novalidate>
      <div class="error-box form-error" hidden></div>
      <fieldset class="plain"${isAdmin() ? '' : ' disabled'}>
      <div class="panel">
        <div class="panel-body form">
          <div class="attr-list" id="attr-list"></div>
          <div class="a-only"><button type="button" id="add-attr">＋ 添加属性</button></div>
        </div>
      </div>
      </fieldset>
      <div class="form-actions a-only"><button class="primary" type="submit">保存</button></div>
      <div class="muted a-only" style="text-align:right">修改名称和设置只影响之后录入的事件；已有事件按各自保存时的定义显示。</div>
    </form>`;

  const editor = new AttrEditor($('#attr-list'), state.attributes);
  editor.render();
  $('#add-attr').onclick = () => editor.add();

  const form = $('#attr-form');
  form.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const btn = $('button[type=submit]', form);
    btn.disabled = true;
    try {
      await api('PUT', '/attributes', editor.value());
      toast('属性已保存');
      await renderAttributes();
    } catch (err) {
      showErrors(form, err);
      btn.disabled = false;
    }
  });
}

function attrSettings(a) {
  const s = [];
  if (a.max_length) s.push(`最长 ${a.max_length}`);
  if (a.min != null) s.push(`最小 ${a.min}`);
  if (a.max != null) s.push(`最大 ${a.max}`);
  if (a.type === 'number') s.push(`${a.decimals} 位小数`);
  if (a.unit) s.push(`单位 ${a.unit}`);
  if (a.options) s.push(a.options.map((o) => o.label).join(' / '));
  if (a.help) s.push(`提示：${a.help}`);
  return s.join('，');
}

class AttrEditor {
  constructor(el, attrs) {
    this.el = el;
    this.rows = attrs.map((x) => ({
      ...x.definition,
      existing: true,
      is_active: x.is_active,
      is_system: x.is_system,
      optionsText: x.definition.options?.map((o) => (o.value === o.label ? o.value : `${o.value}=${o.label}`)).join('\n') ?? '',
    }));
  }

  add() {
    this.rows.push({ key: '', label: '', type: 'text', is_active: true, optionsText: '' });
    this.render();
    $$('.attr-row', this.el).at(-1)?.querySelector('[data-f=label]')?.focus();
  }

  render() {
    this.el.innerHTML = this.rows.map((r, i) => `
      <div class="attr-row${r.is_active ? '' : ' inactive'}" data-i="${i}">
        <div class="main">
          <input data-f="label" placeholder="显示名，如 库位" value="${esc(r.label)}" maxlength="32">
          <input data-f="key" placeholder="key，如 bin" value="${esc(r.key)}" spellcheck="false"${r.existing ? ' readonly title="key 创建后不可修改"' : ''}>
          <select data-f="type"${r.existing ? ' disabled title="类型创建后不可修改"' : ''}>
            ${Object.entries(ATTR_TYPES).filter(([k]) => !BUILTIN_TYPES.includes(k) || r.type === k)
              .map(([k, v]) => `<option value="${k}"${k === r.type ? ' selected' : ''}>${v}</option>`).join('')}
          </select>
          ${r.is_system ? '<span class="badge gray" title="基本属性不能停用">基本</span>'
            : `<label class="check"><input type="checkbox" data-f="is_active"${r.is_active ? ' checked' : ''}>启用</label>`}
          <div class="tools">
            <button type="button" data-move="-1" title="上移"${i === 0 ? ' disabled' : ''}>↑</button>
            <button type="button" data-move="1" title="下移"${i === this.rows.length - 1 ? ' disabled' : ''}>↓</button>
            ${r.existing ? '' : '<button type="button" data-remove title="移除">✕</button>'}
          </div>
        </div>
        <div class="extra">${this.extraHtml(r)}
          <input class="wide" data-f="help" placeholder="录入提示（选填），显示在输入框下方" value="${esc(r.help ?? '')}" maxlength="100">
        </div>
        <div class="err-line" data-err="attributes[${i}]"></div>
      </div>`).join('');

    $$('.attr-row', this.el).forEach((rowEl) => {
      const r = this.rows[Number(rowEl.dataset.i)];
      $$('[data-f]', rowEl).forEach((input) => {
        const f = input.dataset.f;
        const handler = () => {
          r[f] = input.type === 'checkbox' ? input.checked : input.value;
          if (f === 'type' || f === 'is_active') this.render();
        };
        input.addEventListener(input.tagName === 'SELECT' || input.type === 'checkbox' ? 'change' : 'input', handler);
      });
      $$('[data-move]', rowEl).forEach((b) => {
        b.onclick = () => {
          const i = Number(rowEl.dataset.i);
          const j = i + Number(b.dataset.move);
          [this.rows[i], this.rows[j]] = [this.rows[j], this.rows[i]];
          this.render();
        };
      });
      const rm = $('[data-remove]', rowEl);
      if (rm) rm.onclick = () => { this.rows.splice(Number(rowEl.dataset.i), 1); this.render(); };
    });
  }

  extraHtml(r) {
    const num = (f, label, ph, step = 'any') =>
      `<label class="check">${label}<input type="number" step="${step}" data-f="${f}" placeholder="${ph}" value="${esc(r[f] ?? '')}"></label>`;
    const unit = `<label class="check">单位<input data-f="unit" placeholder="如 件" value="${esc(r.unit ?? '')}" maxlength="16"></label>`;
    switch (r.type) {
      case 'text': return num('max_length', '最长', '默认 100', 1);
      case 'textarea': return num('max_length', '最长', '默认 500', 1);
      case 'integer': return num('min', '最小', '不限', 1) + num('max', '最大', '不限', 1) + unit;
      case 'number': return num('min', '最小', '不限') + num('max', '最大', '不限') + num('decimals', '小数位', '默认 2', 1) + unit;
      case 'tags': return '<span class="muted">标签在「<a href="#/tags">标签</a>」页管理：名称、组别、颜色、描述</span>';
      case 'user': return '<span class="muted">一个用户。能看能改，可以转交、增减负责人</span>';
      case 'users': return '<span class="muted">多个用户。能看能改，不能改名单</span>';
      case 'files': return '<span class="muted">图片（JPEG、PNG、GIF、WebP）和 PDF，单个不超过 10 MB</span>';
      case 'select': return `<textarea data-f="optionsText" rows="3" placeholder="每行一个选项：值=显示名，如&#10;WH1=一号仓&#10;WH2=二号仓">${esc(r.optionsText)}</textarea>`;
      default: return '';
    }
  }

  value() {
    const n = (v) => (v === '' || v === null || v === undefined ? undefined : Number(v));
    return this.rows.map((r) => {
      const a = { key: r.key.trim(), label: r.label.trim(), type: r.type };
      if (r.help?.trim()) a.help = r.help.trim();
      if (r.type === 'text' || r.type === 'textarea') a.max_length = n(r.max_length);
      if (r.type === 'integer' || r.type === 'number') {
        a.min = n(r.min);
        a.max = n(r.max);
        if (r.unit?.trim()) a.unit = r.unit.trim();
      }
      if (r.type === 'number') a.decimals = n(r.decimals);
      if (r.type === 'select') {
        a.options = r.optionsText.split('\n').map((line) => line.trim()).filter(Boolean).map((line) => {
          const at = line.indexOf('=');
          return at < 0 ? { value: line, label: line } : { value: line.slice(0, at).trim(), label: line.slice(at + 1).trim() };
        });
      }
      return { definition: a, is_active: r.is_system ? true : !!r.is_active };
    });
  }
}

// ═════════════════════════ 流体玻璃 ═════════════════════════
// 浮层（顶栏、底部标签栏、对话框、提示条、主按钮）的高光跟随鼠标或手指：写入 --gx / --gy（相对元素左上角的像素）。
// Chrome / Edge 额外启用折射（SVG 位移滤镜，见 app.css 的 html.lg-refract）；系统要求减少动态效果时不跟随。
(function liquidGlass() {
  if (window.chrome && !/iPhone|iPad/.test(navigator.userAgent)) {
    // 位移图：中间不偏移（128），靠近四边时朝内取样，像玻璃边缘把背后的内容折进来
    const map = `<svg xmlns='http://www.w3.org/2000/svg' width='200' height='200' preserveAspectRatio='none'>
      <defs>
        <linearGradient id='x'><stop offset='0' stop-color='#f00'/><stop offset='.1' stop-color='#800000'/><stop offset='.9' stop-color='#800000'/><stop offset='1' stop-color='#000'/></linearGradient>
        <linearGradient id='y' x2='0' y2='1'><stop offset='0' stop-color='#0f0'/><stop offset='.22' stop-color='#008000'/><stop offset='.78' stop-color='#008000'/><stop offset='1' stop-color='#000'/></linearGradient>
      </defs>
      <rect width='200' height='200' fill='url(#x)'/><rect width='200' height='200' fill='url(#y)' style='mix-blend-mode:screen'/></svg>`;
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('aria-hidden', 'true');
    svg.style.cssText = 'position:absolute;width:0;height:0;overflow:hidden';
    svg.innerHTML = `<filter id="lg-refract" x="0" y="0" width="100%" height="100%" color-interpolation-filters="sRGB">
      <feImage href="data:image/svg+xml,${encodeURIComponent(map)}" preserveAspectRatio="none" result="map"/>
      <feDisplacementMap in="SourceGraphic" in2="map" scale="18" xChannelSelector="R" yChannelSelector="G"/></filter>`;
    document.body.appendChild(svg);
    document.documentElement.classList.add('lg-refract');
  }
  const still = matchMedia('(prefers-reduced-motion: reduce)');
  let x = 0, y = 0, target = null, frame = 0;
  const paint = () => {
    frame = 0;
    if (still.matches) return;
    const els = [$('#topbar'), $('#nav'), $('#toast:not([hidden])'), ...$$('dialog[open]'),
      target?.closest?.('button.primary, a.button.primary'), ...$$('.form-actions')];
    for (const el of els) {
      if (!el) continue;
      const r = el.getBoundingClientRect();
      if (!r.width || r.bottom < -200 || r.top > innerHeight + 200) continue;
      el.style.setProperty('--gx', `${Math.round(x - r.left)}px`);
      el.style.setProperty('--gy', `${Math.round(y - r.top)}px`);
    }
  };
  const move = (ev) => {
    x = ev.clientX; y = ev.clientY; target = ev.target;
    if (!frame) frame = requestAnimationFrame(paint);
  };
  addEventListener('pointermove', move, { passive: true });
  addEventListener('pointerdown', move, { passive: true });
})();

// ═════════════════════════ 启动 ═════════════════════════

$('#item-search').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  const input = $('#item-search-input');
  const v = input.value.trim();
  if (!v) return;
  const code = v.toUpperCase();
  if (SN_RE.test(code)) {
    try {
      await api('GET', '/item' + qs({ code }));
      input.value = '';
      location.hash = itemHref(code);
      return;
    } catch (err) {
      if (err.status !== 404) { toast(err.message, true); return; }
    }
  }
  Object.assign(itemsFilter, { q: v, tag: '' });
  input.value = '';
  if ((location.hash || '#/') === '#/') renderItems(); else location.hash = '#/';
});
$('#item-search-input').addEventListener('input', debounce(async (ev) => {
  const q = ev.target.value.trim();
  if (!q) return;
  try {
    const items = await api('GET', '/suggest/items' + qs({ q }));
    $('#item-suggest').innerHTML = items.map((i) => `<option value="${esc(i)}">`).join('');
  } catch { /* 忽略提示失败 */ }
}, 200));
async function logout() {
  await api('POST', '/logout').catch(() => {});
  state.me = null;
  clearDataCache();
  location.hash = '#/';
  showLogin();
}
$('#logout').onclick = logout;
$('#me-name').onclick = openPasswordDialog;
window.addEventListener('hashchange', route);

// 主屏应用没有下拉刷新：离开一会儿再回来时，重新加载当前页。
// 正在填写表单或打开了对话框时不刷新，以免丢掉没保存的内容
let hiddenAt = 0;
document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'hidden') { hiddenAt = Date.now(); return; }
  if (!state.me || Date.now() - hiddenAt < 30000) return;
  // 角色可能已被管理员修改：先刷新自己的信息（停用时会回到登录页）；服务端更新过时，响应头会触发加载新版本
  if (!isEditing()) api('GET', '/me').then((me) => { state.me = me; applyMe(); route(); }).catch(() => {});
});

// Service Worker：缓存页面框架和数据，网络慢、断网时也能打开（见 sw.js）
if ('serviceWorker' in navigator && window.isSecureContext) {
  navigator.serviceWorker.register('sw.js').catch(() => {});
  navigator.serviceWorker.ready.then((r) => r.active?.postMessage({ type: 'version', version: APP_VERSION })).catch(() => {});
}
netShow();

(async () => {
  try {
    state.me = await api('GET', '/me');
    await startApp();
  } catch (err) {
    if (err.status !== 401) $('#app').innerHTML = `<div class="error-box">${esc(err.message)}</div>`;
  }
})();
