// DoushaMedia media Worker: checks playback grants and proxies the bucket. Deployed by MediaCenter as one module.
// Bindings: D1 DB; secrets ADMIN_SECRET and STORAGE_<ID>; vars ORIGIN_URL and STORAGES.

const VERSION = 1;

// A revoke that arrives at another isolate takes effect here once the positive entry expires: within 15 s.
const GRANT_CACHE_MS = 15_000;
const REFUSAL_CACHE_MS = 10_000;
const CACHE_MAX = 5000;
const ORIGIN_TIMEOUT_MS = 10_000;
const MAX_ITEMS = 1000;
const DEFAULT_CACHE_CONTROL = 'public, max-age=31536000, immutable';
const FORWARD_HEADERS = ['range', 'if-none-match', 'if-modified-since', 'if-range'];
const KEPT_HEADERS = ['content-type', 'content-length', 'content-range', 'accept-ranges', 'etag', 'last-modified'];
const EMPTY_SHA256 = 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855';

const TICKET = /^[A-Za-z0-9_-]{1,128}$/;
const STORAGE_ID = /^[A-Za-z0-9_-]{1,64}$/;
const USER_ID = /^[A-Za-z0-9-]{1,64}$/;

const cache = new Map(); // grant key -> { allowed, until }
let schema = null;

class Fail extends Error {
  constructor(status, message) {
    super(message);
    this.status = status;
  }
}

const json = (status, body) => new Response(JSON.stringify(body), {
  status,
  headers: { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' },
});

const encoder = new TextEncoder();

// ---- SigV4 (header signing) ----

function toHex(bytes) {
  let out = '';
  for (const b of bytes) out += b.toString(16).padStart(2, '0');
  return out;
}

async function sha256(text) {
  return new Uint8Array(await crypto.subtle.digest('SHA-256', encoder.encode(text)));
}

async function hmac(key, data) {
  const raw = typeof key === 'string' ? encoder.encode(key) : key;
  const k = await crypto.subtle.importKey('raw', raw, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  return new Uint8Array(await crypto.subtle.sign('HMAC', k, encoder.encode(data)));
}

function uriEncode(value) {
  let out = '';
  for (const c of encoder.encode(value)) {
    if ((c >= 0x41 && c <= 0x5a) || (c >= 0x61 && c <= 0x7a) || (c >= 0x30 && c <= 0x39)
      || c === 0x2d || c === 0x5f || c === 0x2e || c === 0x7e) {
      out += String.fromCharCode(c);
    } else {
      out += '%' + c.toString(16).toUpperCase().padStart(2, '0');
    }
  }
  return out;
}

async function signHeaders(method, url, region, credentials) {
  const stamp = new Date(Date.now()).toISOString().replace(/[-:]/g, '').replace(/\.\d{3}/, '');
  const headers = { host: url.host, 'x-amz-content-sha256': EMPTY_SHA256, 'x-amz-date': stamp };
  if (credentials.sessionToken) headers['x-amz-security-token'] = credentials.sessionToken;
  const names = Object.keys(headers).sort();
  const canonical = [method, url.pathname, '', names.map(n => `${n}:${headers[n].trim()}\n`).join(''), names.join(';'), EMPTY_SHA256].join('\n');
  const date = stamp.slice(0, 8);
  const scope = `${date}/${region}/s3/aws4_request`;
  const toSign = `AWS4-HMAC-SHA256\n${stamp}\n${scope}\n${toHex(await sha256(canonical))}`;
  let key = await hmac('AWS4' + credentials.secretAccessKey, date);
  for (const part of [region, 's3', 'aws4_request']) key = await hmac(key, part);
  delete headers.host;
  headers.authorization = `AWS4-HMAC-SHA256 Credential=${credentials.accessKeyId}/${scope},SignedHeaders=${names.join(';')},Signature=${toHex(await hmac(key, toSign))}`;
  return headers;
}

// ---- storages ----

function findStorage(env, id) {
  let list;
  try {
    list = JSON.parse(env.STORAGES || '[]');
  } catch {
    throw new Fail(503, '存储未配置');
  }
  const lower = id.toLowerCase();
  return (Array.isArray(list) ? list : []).find(s => String(s.id).toLowerCase() === lower) ?? null;
}

function objectUrl(storage, key) {
  const region = storage.region || 'us-east-1';
  const host = String(storage.endpoint || '').trim().replace(/^https?:\/\//i, '').replace(/\/+$/, '') || `s3.${region}.amazonaws.com`;
  const proto = storage.useHttp ? 'http' : 'https';
  const path = key.split('/').map(uriEncode).join('/');
  return new URL(storage.forcePathStyle === false
    ? `${proto}://${storage.bucket}.${host}/${path}`
    : `${proto}://${host}/${uriEncode(storage.bucket)}/${path}`);
}

function credentialsOf(env, storage) {
  try {
    const c = JSON.parse(env['STORAGE_' + storage.id.replaceAll('-', '').toUpperCase()]);
    if (typeof c.accessKeyId === 'string' && c.accessKeyId && typeof c.secretAccessKey === 'string' && c.secretAccessKey) return c;
  } catch {
    // missing or not JSON
  }
  throw new Fail(503, '存储没有凭据');
}

async function proxy(request, env, storageId, key) {
  const storage = findStorage(env, storageId);
  if (!storage) throw new Fail(404, '存储不存在');
  const url = objectUrl(storage, key);
  const method = request.method;
  const headers = await signHeaders(method, url, storage.region || 'us-east-1', credentialsOf(env, storage));
  for (const name of FORWARD_HEADERS) {
    const value = request.headers.get(name);
    if (value) headers[name] = value; // deliberately not part of the signature
  }
  let res;
  try {
    res = await fetch(url.href, { method, headers });
  } catch {
    throw new Fail(502, '存储无法访问');
  }
  if (!(res.ok || res.status === 304)) {
    await res.body?.cancel();
    if (res.status === 404) throw new Fail(404, '文件不存在');
    if (res.status === 416) {
      const range = res.headers.get('content-range');
      return new Response(null, { status: 416, headers: range ? { 'content-range': range } : {} });
    }
    throw new Fail(res.status === 503 ? 503 : 502, '存储读取失败');
  }
  const out = new Headers();
  for (const name of KEPT_HEADERS) {
    const value = res.headers.get(name);
    if (value) out.set(name, value);
  }
  out.set('cache-control', storage.cacheControl || DEFAULT_CACHE_CONTROL);
  return new Response(method === 'HEAD' || res.status === 304 ? null : res.body, { status: res.status, headers: out });
}

// ---- input ----

// Decoded key segments; anything that could point outside the named directory is refused.
function parseKey(parts, roots) {
  const decoded = parts.map(part => {
    let value;
    try {
      value = decodeURIComponent(part);
    } catch {
      throw new Fail(400, '路径无效');
    }
    if (!value || value === '.' || value.includes('..') || /[/\\\u0000-\u001f\u007f]/.test(value)) throw new Fail(400, '路径无效');
    return value;
  });
  if (decoded.length < 3 || !roots.includes(decoded[0])) throw new Fail(404, '文件不存在');
  return decoded;
}

const isPrefix = value => typeof value === 'string' && /^media\/[^/\\\u0000-\u001f]+\/$/.test(value) && !value.includes('..') && value !== 'media/./';

const matches = (pattern, value) => typeof value === 'string' && pattern.test(value);

const cacheKey = (ticket, storageId, prefix) => `${ticket}\n${storageId.toLowerCase()}\n${prefix}`;

// ---- grants ----

function database(env) {
  if (!schema) {
    schema = env.DB.batch([
      env.DB.prepare('CREATE TABLE IF NOT EXISTS Grant_ (Ticket TEXT NOT NULL, StorageId TEXT NOT NULL, Prefix TEXT NOT NULL, ' +
        'UserId TEXT NOT NULL, ExpiresAt INTEGER NOT NULL, PRIMARY KEY (Ticket, StorageId, Prefix))'),
      env.DB.prepare('CREATE INDEX IF NOT EXISTS Grant_User ON Grant_ (UserId)'),
      env.DB.prepare('CREATE INDEX IF NOT EXISTS Grant_Expires ON Grant_ (ExpiresAt)'),
    ]).catch(error => {
      schema = null;
      throw error;
    });
  }
  return schema.then(() => env.DB);
}

function remember(key, allowed, until) {
  cache.delete(key);
  if (cache.size >= CACHE_MAX) cache.delete(cache.keys().next().value);
  cache.set(key, { allowed, until });
}

async function authorize(env, ticket, storageId, prefix) {
  const key = cacheKey(ticket, storageId, prefix);
  const now = Date.now();
  const hit = cache.get(key);
  if (hit && hit.until > now) {
    if (hit.allowed) return;
    throw new Fail(403, '没有访问权限');
  }

  const db = await database(env);
  const row = await db.prepare('SELECT ExpiresAt FROM Grant_ WHERE Ticket = ?1 AND StorageId = ?2 AND Prefix = ?3')
    .bind(ticket, storageId.toLowerCase(), prefix).first();
  let expiresAt = row?.ExpiresAt;
  if (!(expiresAt > now)) expiresAt = await askOrigin(env, ticket, storageId, prefix);
  if (expiresAt === null) {
    remember(key, false, now + REFUSAL_CACHE_MS);
    throw new Fail(403, '没有访问权限');
  }
  remember(key, true, Math.min(now + GRANT_CACHE_MS, expiresAt));
}

// The server checks the ticket and writes the grant itself; null = refused.
async function askOrigin(env, ticket, storageId, prefix) {
  const origin = String(env.ORIGIN_URL || '').replace(/\/+$/, '');
  if (!origin) throw new Fail(503, '服务器未设置');
  let res;
  try {
    res = await fetch(`${origin}/dousha/v1/authorize`, {
      method: 'POST',
      headers: { authorization: `Bearer ${env.ADMIN_SECRET}`, 'content-type': 'application/json' },
      body: JSON.stringify({ ticket, storageId, prefix }),
      redirect: 'manual',
      signal: AbortSignal.timeout(ORIGIN_TIMEOUT_MS),
    });
  } catch {
    throw new Fail(503, '服务器无法访问');
  }
  if (res.status === 401 || res.status === 403 || res.status === 404) {
    await res.body?.cancel();
    return null;
  }
  if (res.status === 200) {
    const body = await res.json().catch(() => null);
    if (Number.isSafeInteger(body?.expiresAt) && body.expiresAt > Date.now()) return body.expiresAt;
  } else {
    await res.body?.cancel();
  }
  throw new Fail(502, '服务器响应异常');
}

async function requireAdmin(request, env) {
  if (!env.ADMIN_SECRET) throw new Fail(503, 'ADMIN_SECRET 未设置');
  const header = request.headers.get('authorization') ?? '';
  const given = header.startsWith('Bearer ') ? header.slice(7) : '';
  // Digests have one length, so the comparison takes the same time whatever was sent.
  const [a, b] = await Promise.all([sha256(given), sha256(env.ADMIN_SECRET)]);
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a[i] ^ b[i];
  if (diff !== 0) throw new Fail(401, '未授权');
}

async function readBody(request) {
  const body = await request.json().catch(() => null);
  if (typeof body !== 'object' || body === null || Array.isArray(body)) throw new Fail(400, '请求格式错误');
  return body;
}

function list(value, valid) {
  if (value === undefined || value === null) return [];
  if (!Array.isArray(value) || value.length > MAX_ITEMS || !value.every(valid)) throw new Fail(400, '请求格式错误');
  return value;
}

async function writeGrants(request, env) {
  const body = await readBody(request);
  if (!Array.isArray(body.grants)) throw new Fail(400, '请求格式错误');
  const grants = list(body.grants, g => typeof g === 'object' && g !== null && matches(TICKET, g.ticket) && matches(USER_ID, g.userId)
    && matches(STORAGE_ID, g.storageId) && isPrefix(g.prefix) && Number.isSafeInteger(g.expiresAt) && g.expiresAt > 0);
  const rows = grants.map(g => ({ t: g.ticket, s: g.storageId.toLowerCase(), p: g.prefix, u: g.userId, e: g.expiresAt }));
  const db = await database(env);
  await db.batch([
    db.prepare('INSERT OR REPLACE INTO Grant_ (Ticket, StorageId, Prefix, UserId, ExpiresAt) ' +
      "SELECT json_extract(value, '$.t'), json_extract(value, '$.s'), json_extract(value, '$.p'), json_extract(value, '$.u'), " +
      "json_extract(value, '$.e') FROM json_each(?1)").bind(JSON.stringify(rows)),
    db.prepare('DELETE FROM Grant_ WHERE ExpiresAt <= ?1').bind(Date.now()),
  ]);
  for (const g of grants) cache.delete(cacheKey(g.ticket, g.storageId, g.prefix));
  return json(200, {});
}

async function revoke(request, env) {
  const body = await readBody(request);
  const tickets = list(body.tickets, t => matches(TICKET, t));
  const userIds = list(body.userIds, u => matches(USER_ID, u));
  const prefixes = list(body.prefixes, p => typeof p === 'object' && p !== null && matches(STORAGE_ID, p.storageId) && isPrefix(p.prefix));
  if (body.all !== undefined && typeof body.all !== 'boolean') throw new Fail(400, '请求格式错误');
  const db = await database(env);
  const statements = [];
  if (body.all === true) {
    statements.push(db.prepare('DELETE FROM Grant_'));
  } else {
    if (tickets.length) statements.push(db.prepare('DELETE FROM Grant_ WHERE Ticket IN (SELECT value FROM json_each(?1))').bind(JSON.stringify(tickets)));
    if (userIds.length) statements.push(db.prepare('DELETE FROM Grant_ WHERE UserId IN (SELECT value FROM json_each(?1))').bind(JSON.stringify(userIds)));
    for (const p of prefixes) {
      statements.push(db.prepare('DELETE FROM Grant_ WHERE StorageId = ?1 AND Prefix = ?2').bind(p.storageId.toLowerCase(), p.prefix));
    }
  }
  if (statements.length) await db.batch(statements);
  cache.clear();
  return json(200, {});
}

// ---- routes ----

function allow(request, ...methods) {
  if (!methods.includes(request.method)) throw new Fail(405, '不支持的方法');
}

async function media(request, env, segments) {
  if (request.method === 'OPTIONS') {
    return new Response(null, {
      status: 204,
      headers: {
        'access-control-allow-methods': 'GET, HEAD, OPTIONS',
        'access-control-allow-headers': 'Range, If-Range, If-None-Match, If-Modified-Since',
        'access-control-max-age': '86400',
      },
    });
  }
  allow(request, 'GET', 'HEAD');
  const [ticket, storageId, ...rest] = segments;
  if (!matches(TICKET, ticket) || !matches(STORAGE_ID, storageId)) throw new Fail(404, '文件不存在');
  const key = parseKey(rest, ['media']);
  await authorize(env, ticket, storageId, `${key[0]}/${key[1]}/`);
  return proxy(request, env, storageId, key.join('/'));
}

async function route(request, env, segments) {
  if (segments[0] === 'm') return media(request, env, segments.slice(1));
  if (segments[0] === 'health' && segments.length === 1) {
    allow(request, 'GET', 'HEAD');
    return json(200, { ok: true, version: VERSION });
  }
  if (segments[0] === 'admin' && segments[1] === 'v1') {
    await requireAdmin(request, env);
    const name = segments[2];
    if (name === 'grants' && segments.length === 3) {
      allow(request, 'POST');
      return writeGrants(request, env);
    }
    if (name === 'revoke' && segments.length === 3) {
      allow(request, 'POST');
      return revoke(request, env);
    }
    if (name === 'object') {
      allow(request, 'GET', 'HEAD');
      const [storageId, ...rest] = segments.slice(3);
      if (!matches(STORAGE_ID, storageId)) throw new Fail(404, '文件不存在');
      return proxy(request, env, storageId, parseKey(rest, ['media', 'images']).join('/'));
    }
  }
  throw new Fail(404, '未找到');
}

export default {
  async fetch(request, env) {
    const segments = new URL(request.url).pathname.slice(1).split('/');
    let response;
    try {
      response = await route(request, env, segments);
    } catch (error) {
      // No details of the storage, the server or the database leave the Worker.
      response = error instanceof Fail ? json(error.status, { error: error.message }) : json(503, { error: '服务暂时不可用' });
    }
    if (segments[0] === 'm' || segments[0] === 'health') {
      response.headers.set('access-control-allow-origin', '*');
      response.headers.set('access-control-expose-headers', 'Content-Range, Content-Length, Accept-Ranges, ETag');
    }
    return response;
  },
};
