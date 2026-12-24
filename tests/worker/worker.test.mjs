// Run: node --test tests/worker/
import { test, mock, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { createHash, createHmac } from 'node:crypto';
import { DatabaseSync } from 'node:sqlite';

const script = new URL('../../DoushaMediaCenter/Cloudflare/Worker/worker.js', import.meta.url).href;
const realFetch = globalThis.fetch;
const SECRET = 'admin-secret';
const STORAGE = '11111111-2222-3333-4444-555555555555';
let instances = 0;

afterEach(() => {
  globalThis.fetch = realFetch;
  mock.restoreAll();
});

// The part of D1 the Worker uses, on node:sqlite.
function fakeD1() {
  const db = new DatabaseSync(':memory:');
  const statement = (sql, values) => ({
    bind: (...bound) => statement(sql, bound),
    first: async () => db.prepare(sql).get(...params(values)) ?? null,
    run: () => db.prepare(sql).run(...params(values)),
  });
  // ?1-style parameters are named ones to node:sqlite.
  const params = values => values.length ? [Object.fromEntries(values.map((v, i) => [`?${i + 1}`, v]))] : [];
  return {
    sqlite: db,
    reads: 0,
    prepare(sql) {
      if (sql.startsWith('SELECT')) this.reads++;
      return statement(sql, []);
    },
    batch: async list => list.map(s => s.run()),
  };
}

// A fresh Worker instance (its own memory cache), with a fake server and bucket behind fetch.
async function setup({ origin, object } = {}) {
  const { default: worker } = await import(`${script}?i=${++instances}`);
  const DB = fakeD1();
  const env = {
    DB,
    ADMIN_SECRET: SECRET,
    ORIGIN_URL: 'https://jelly.example/base/',
    STORAGES: JSON.stringify([{ id: STORAGE, bucket: 'bkt', endpoint: 's3.example', region: 'r1', useHttp: false, forcePathStyle: true, cacheControl: 'max-age=5' }]),
    ['STORAGE_' + STORAGE.replaceAll('-', '').toUpperCase()]: JSON.stringify({ accessKeyId: 'AKID', secretAccessKey: 'SK', sessionToken: null }),
  };
  const calls = { origin: [], object: [] };
  globalThis.fetch = async (url, init) => {
    if (String(url).startsWith('https://jelly.example/')) {
      calls.origin.push({ url, ...init });
      return origin ? origin(JSON.parse(init.body), env) : new Response(null, { status: 403 });
    }
    calls.object.push({ url: String(url), ...init });
    return object ? object(url, init) : new Response('hello', { headers: { 'content-type': 'video/mp4', 'x-amz-id': 'hidden', etag: '"e"' } });
  };
  const send = (path, init) => worker.fetch(new Request('https://w.example' + path, init), env);
  const admin = (path, body, secret = SECRET) => send(path, {
    method: 'POST', headers: { authorization: `Bearer ${secret}`, 'content-type': 'application/json' }, body: JSON.stringify(body),
  });
  return { env, DB, calls, send, admin };
}

const grant = (extra = {}) => ({ ticket: 'ticket-1', userId: 'user-1', storageId: STORAGE, prefix: 'media/a/', expiresAt: Date.now() + 3_600_000, ...extra });
const path = (ticket = 'ticket-1', key = 'media/a/video/720.mp4') => `/m/${ticket}/${STORAGE}/${key}`;

test('a granted request is proxied with a SigV4 signature', async () => {
  const { send, admin, calls } = await setup();
  assert.equal((await admin('/admin/v1/grants', { grants: [grant()] })).status, 200);

  const res = await send(path('ticket-1', 'media/a/video/a%20b.mp4'));
  assert.equal(res.status, 200);
  assert.equal(await res.text(), 'hello');
  assert.equal(res.headers.get('cache-control'), 'max-age=5');
  assert.equal(res.headers.get('access-control-allow-origin'), '*');
  assert.match(res.headers.get('access-control-expose-headers'), /Content-Range/);
  assert.equal(res.headers.get('x-amz-id'), null);
  assert.equal(calls.origin.length, 0);

  const [call] = calls.object;
  assert.equal(call.url, 'https://s3.example/bkt/media/a/video/a%20b.mp4');
  const stamp = call.headers['x-amz-date'];
  const empty = createHash('sha256').update('').digest('hex');
  const canonical = `GET\n/bkt/media/a/video/a%20b.mp4\n\nhost:s3.example\nx-amz-content-sha256:${empty}\nx-amz-date:${stamp}\n\nhost;x-amz-content-sha256;x-amz-date\n${empty}`;
  const scope = `${stamp.slice(0, 8)}/r1/s3/aws4_request`;
  const toSign = `AWS4-HMAC-SHA256\n${stamp}\n${scope}\n${createHash('sha256').update(canonical).digest('hex')}`;
  let key = 'AWS4SK';
  for (const part of [stamp.slice(0, 8), 'r1', 's3', 'aws4_request']) key = createHmac('sha256', key).update(part).digest();
  const signature = createHmac('sha256', key).update(toSign).digest('hex');
  assert.equal(call.headers.authorization,
    `AWS4-HMAC-SHA256 Credential=AKID/${scope},SignedHeaders=host;x-amz-content-sha256;x-amz-date,Signature=${signature}`);
});

test('a miss asks the server once and remembers the answer', async () => {
  const expiresAt = Date.now() + 3_600_000;
  const { send, calls } = await setup({ origin: () => Response.json({ expiresAt }) });
  assert.equal((await send(path())).status, 200);
  assert.equal((await send(path())).status, 200);
  assert.equal(calls.origin.length, 1);
  assert.equal(calls.origin[0].url, 'https://jelly.example/base/dousha/v1/authorize');
  assert.equal(calls.origin[0].headers.authorization, `Bearer ${SECRET}`);
  assert.deepEqual(JSON.parse(calls.origin[0].body), { ticket: 'ticket-1', storageId: STORAGE, prefix: 'media/a/' });
});

test('a refusal is remembered for 10 s', async () => {
  let now = Date.now();
  mock.method(Date, 'now', () => now);
  const { send, calls } = await setup();
  assert.equal((await send(path())).status, 403);
  assert.equal((await send(path())).status, 403);
  assert.equal(calls.origin.length, 1);
  now += 11_000;
  await send(path());
  assert.equal(calls.origin.length, 2);
  assert.equal(calls.object.length, 0);
});

test('an expired grant goes back to the server, and writing removes expired rows', async () => {
  let now = Date.now();
  mock.method(Date, 'now', () => now);
  const { send, admin, calls, DB } = await setup();
  await admin('/admin/v1/grants', { grants: [grant({ expiresAt: now + 1000 })] });
  assert.equal((await send(path())).status, 200);
  now += 2000;
  assert.equal((await send(path())).status, 403);
  assert.equal(calls.origin.length, 1);
  await admin('/admin/v1/grants', { grants: [grant({ ticket: 'ticket-2' })] });
  assert.equal(DB.sqlite.prepare('SELECT count(*) AS n FROM Grant_').get().n, 1);
});

test('revoking by ticket, user, prefix or all takes effect', async () => {
  for (const body of [{ tickets: ['ticket-1'] }, { userIds: ['user-1'] }, { prefixes: [{ storageId: STORAGE, prefix: 'media/a/' }] }, { all: true }]) {
    const { send, admin } = await setup();
    await admin('/admin/v1/grants', { grants: [grant()] });
    assert.equal((await send(path())).status, 200);
    assert.equal((await admin('/admin/v1/revoke', body)).status, 200);
    assert.equal((await send(path())).status, 403, JSON.stringify(body));
  }
});

test('a revoke that reached only the database shows after 15 s', async () => {
  let now = Date.now();
  mock.method(Date, 'now', () => now);
  const { send, admin, DB } = await setup();
  await admin('/admin/v1/grants', { grants: [grant()] });
  await send(path());
  DB.sqlite.exec('DELETE FROM Grant_'); // as another isolate would
  assert.equal((await send(path())).status, 200);
  now += 16_000;
  assert.equal((await send(path())).status, 403);
});

test('Range is passed through and 206 comes back', async () => {
  const { send, admin, calls } = await setup({
    object: () => new Response('ell', { status: 206, headers: { 'content-range': 'bytes 1-3/5', 'content-length': '3' } }),
  });
  await admin('/admin/v1/grants', { grants: [grant()] });
  const res = await send(path(), { headers: { range: 'bytes=1-3' } });
  assert.equal(res.status, 206);
  assert.equal(res.headers.get('content-range'), 'bytes 1-3/5');
  assert.equal(calls.object[0].headers.range, 'bytes=1-3');
});

test('OPTIONS needs no grant and HEAD has no body', async () => {
  const { send, admin, calls } = await setup();
  const preflight = await send(path(), { method: 'OPTIONS' });
  assert.equal(preflight.status, 204);
  assert.equal(preflight.headers.get('access-control-allow-origin'), '*');
  assert.match(preflight.headers.get('access-control-allow-headers'), /Range/);
  assert.equal(calls.origin.length + calls.object.length, 0);

  await admin('/admin/v1/grants', { grants: [grant()] });
  const head = await send(path(), { method: 'HEAD' });
  assert.equal(head.status, 200);
  assert.equal(await head.text(), '');
  assert.equal(calls.object[0].method, 'HEAD');
  assert.equal((await send(path(), { method: 'DELETE' })).status, 405);
});

test('path attacks are refused', async () => {
  const { send, admin, calls } = await setup();
  await admin('/admin/v1/grants', { grants: [grant()] });
  for (const key of ['media/a/..%2fb/x', 'media/a%2F..%2Fb/x', 'media/a/%5C..%5Cb', 'media/a//x', 'media/a/x..y', 'media/a/%00', 'media/a/%zz']) {
    assert.equal((await send(path('ticket-1', key))).status, 400, key);
  }
  for (const key of ['images/a/1280', 'media/a', 'other/a/x']) assert.equal((await send(path('ticket-1', key))).status, 404, key);
  // The URL parser resolves dot segments first: the grant is checked for the resolved directory.
  assert.equal((await send(path('ticket-1', 'media/a/%2e%2e/b/x'))).status, 403);
  assert.equal((await send(path('ticket.1'))).status, 404);
  assert.equal(calls.object.length, 0);
});

test('admin routes need the secret and valid input', async () => {
  const { send, admin, env } = await setup();
  for (const secret of ['', 'wrong', SECRET + 'x']) {
    assert.equal((await admin('/admin/v1/grants', { grants: [grant()] }, secret)).status, 401);
    assert.equal((await admin('/admin/v1/revoke', { all: true }, secret)).status, 401);
  }
  assert.equal((await send(`/admin/v1/object/${STORAGE}/images/s/1280`)).status, 401);
  for (const bad of [{ prefix: 'images/a/' }, { prefix: 'media/../' }, { prefix: 'media/a/b/' }, { ticket: 'a b' }, { expiresAt: '1' }]) {
    assert.equal((await admin('/admin/v1/grants', { grants: [grant(bad)] })).status, 400, JSON.stringify(bad));
  }
  assert.equal((await admin('/admin/v1/revoke', { tickets: 'x' })).status, 400);
  env.ADMIN_SECRET = '';
  assert.equal((await admin('/admin/v1/revoke', { all: true }, '')).status, 503);
});

test('the admin object route serves media/ and images/ only', async () => {
  const { send, calls } = await setup();
  const auth = { headers: { authorization: `Bearer ${SECRET}` } };
  assert.equal((await send(`/admin/v1/object/${STORAGE}/images/sha/1280`, auth)).status, 200);
  assert.equal((await send(`/admin/v1/object/${STORAGE}/media/a/s.vtt`, auth)).status, 200);
  assert.equal((await send(`/admin/v1/object/${STORAGE}/secret/a/b`, auth)).status, 404);
  assert.equal((await send('/admin/v1/object/unknown/images/sha/1280', auth)).status, 404);
  assert.equal(calls.object.length, 2);
});

test('origin errors come back without details and are not remembered', async () => {
  let answer = () => new Response('database password', { status: 500 });
  const { send, env } = await setup({
    origin: () => answer(),
    object: () => new Response('<Error><AWSAccessKeyId>AKID</AWSAccessKeyId></Error>', { status: 403 }),
  });
  let res = await send(path());
  assert.equal(res.status, 502);
  assert.doesNotMatch(await res.text(), /password/);
  answer = () => { throw new Error('connect refused'); };
  assert.equal((await send(path())).status, 503);
  answer = () => Response.json({ expiresAt: Date.now() + 1000 });
  res = await send(path());
  assert.equal(res.status, 502);
  assert.doesNotMatch(await res.text(), /AKID/);
  env.ORIGIN_URL = '';
  assert.equal((await send(path('ticket-9'))).status, 503);
});

test('health', async () => {
  const { send } = await setup();
  assert.deepEqual(await (await send('/health')).json(), { ok: true, version: 1 });
});
