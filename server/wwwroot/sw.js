// Patina · Service Worker：让主屏应用在网络慢、断网时也能打开，并保证服务端更新后用上新版本。
//
// 页面框架（index.html）：每次先向服务端确认（network-first，4 秒超时），拿不到才用上次缓存的——服务端一更新，下次打开就是新版本。
// 带版本号的文件（app.js?v=…、app.css?v=…）：地址变了就是新文件，直接用缓存；旧版本的文件在新版本启用后清掉。
// 其余静态文件（图标、manifest）：先用缓存，同时后台更新。
// 附件：每次先向服务端确认（要检查权限；没变化时服务端返回 304，不重新下载），断网时用缓存。
// 服务端说没有权限或不存在（401、403、404）时，删掉对应的缓存。
// 其他数据接口（GET /api/…）：先走网络，成功就存一份；断网时返回上次存的那份（响应头 X-From-Cache: 1）。
// 写操作（POST / PUT）不经过缓存。退出登录时页面会清空数据缓存（patina-api）。

const SHELL = 'patina-shell';
const ASSETS = 'patina-assets';
const API = 'patina-api';
const FILES = 'patina-files';

self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', (ev) => ev.waitUntil(self.clients.claim()));

// 页面告诉我们当前版本：删掉其他版本的 app.js / app.css
self.addEventListener('message', (ev) => {
  const msg = ev.data || {};
  if (msg.type === 'version') {
    ev.waitUntil(caches.open(ASSETS).then(async (c) => {
      for (const req of await c.keys()) {
        if (new URL(req.url).searchParams.get('v') !== msg.version) await c.delete(req);
      }
    }));
  } else if (msg.type === 'logout') {
    ev.waitUntil(Promise.all([caches.delete(API), caches.delete(FILES)]));
  }
});

const timeout = (ms) => new Promise((_, reject) => setTimeout(() => reject(new Error('timeout')), ms));

async function put(cacheName, req, res) {
  if (!res || !res.ok || res.type === 'opaque') return;
  const c = await caches.open(cacheName);
  await c.put(req, res);
}

// 用网络的结果更新缓存：成功就存，没有权限或不存在就删
async function sync(cacheName, req, res) {
  if ([401, 403, 404].includes(res.status)) await (await caches.open(cacheName)).delete(req);
  else await put(cacheName, req, res);
}

async function fromCache(cacheName, req, opts) {
  const c = await caches.open(cacheName);
  return c.match(req, opts);
}

self.addEventListener('fetch', (ev) => {
  const req = ev.request;
  if (req.method !== 'GET') return;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;
  const scope = new URL(self.registration.scope);
  if (!url.pathname.startsWith(scope.pathname)) return;
  const rel = url.pathname.slice(scope.pathname.length);

  // 页面框架（在新窗口打开的附件也是 navigate，不能当成页面框架存起来）
  if ((req.mode === 'navigate' && !rel.startsWith('api/')) || rel === '' || rel === 'index.html') {
    ev.respondWith((async () => {
      const key = new Request(scope.href);
      try {
        const res = await Promise.race([fetch(req, { cache: 'no-cache' }), timeout(4000)]);
        if (res.ok) ev.waitUntil(put(SHELL, key, res.clone()));
        return res;
      } catch {
        return (await fromCache(SHELL, key)) || new Response('网络不可用，且没有缓存的页面', { status: 503, headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
      }
    })());
    return;
  }

  // 附件
  if (rel.startsWith('api/attachments/')) {
    ev.respondWith((async () => {
      const key = url.href;
      try {
        const res = await fetch(key, { cache: 'no-cache', credentials: 'same-origin' });
        ev.waitUntil(sync(FILES, key, res.clone()));
        return res;
      } catch (err) {
        const hit = await fromCache(FILES, key);
        if (hit) return hit;
        throw err;
      }
    })());
    return;
  }

  // 数据接口
  if (rel.startsWith('api/')) {
    ev.respondWith((async () => {
      try {
        const res = await fetch(req);
        ev.waitUntil(sync(API, req, res.clone()));
        return res;
      } catch (err) {
        const hit = await fromCache(API, req);
        if (!hit) throw err;
        const headers = new Headers(hit.headers);
        headers.set('X-From-Cache', '1');
        return new Response(await hit.blob(), { status: hit.status, headers });
      }
    })());
    return;
  }

  // 带版本号的文件
  if (url.searchParams.has('v')) {
    ev.respondWith((async () => {
      const hit = await fromCache(ASSETS, req);
      if (hit) return hit;
      const res = await fetch(req);
      ev.waitUntil(put(ASSETS, req, res.clone()));
      return res;
    })());
    return;
  }

  // 其余静态文件：先用缓存，后台更新
  if (rel === 'sw.js') return;
  ev.respondWith((async () => {
    const hit = await fromCache(SHELL, req);
    const net = fetch(req).then((res) => { ev.waitUntil(put(SHELL, req, res.clone())); return res; });
    if (hit) { net.catch(() => {}); return hit; }
    return net;
  })());
});
