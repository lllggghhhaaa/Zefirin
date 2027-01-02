// Needs a running server: ZEFIRIN_URL and ZEFIRIN_ADMIN_KEY. Creates a project "js-test" and deletes it afterwards.
import assert from 'node:assert/strict';
import { createHmac, randomBytes } from 'node:crypto';
import { ZefirinProject, isWebhookValid } from './zefirin.js';

const url = process.env.ZEFIRIN_URL, key = process.env.ZEFIRIN_ADMIN_KEY;
const admin = (method, path, body) => fetch(url + path, { method, body: body && JSON.stringify(body), headers: { Authorization: `Bearer ${key}`, 'Content-Type': 'application/json' } });
assert.equal((await admin('POST', '/v1/projects', { slug: 'js-test' })).status, 201);
try {
  const files = new ZefirinProject({ url, project: 'js-test', key });
  const stored = await files.put('a/ü 1+.txt', 'hello', { contentType: 'text/plain' });
  assert.equal(await (await files.get('a/ü 1+.txt')).text(), 'hello');
  assert.equal(await (await files.get('a/ü 1+.txt', { from: 1, to: 2 })).text(), 'el');
  assert.equal(await files.get('none'), null);
  assert.equal(await files.info('none'), null);
  assert.equal((await files.info('a/ü 1+.txt')).sha256, stored.sha256);
  await assert.rejects(files.put('a/ü 1+.txt', 'x', { ifNew: true }), { status: 412, code: 'precondition_failed' });
  await files.copy('a/ü 1+.txt', 'b/1');
  await files.move('a/ü 1+.txt', 'b/2');
  const paths = [];
  for await (const file of files.list()) paths.push(file.path);
  assert.deepEqual(paths, ['b/1', 'b/2']);
  assert.deepEqual((await files.listPage('', { folders: true })).folders, ['b/']);
  const found = [];
  for await (const file of files.search('/2')) found.push(file.path);
  assert.deepEqual(found, ['b/2']);
  assert.deepEqual((({ slug, files, bytes }) => [slug, files, bytes])(await files.project()), ['js-test', 2, 10]);
  assert.ok((await files.usage()).requests > 0);
  assert.equal((await files.usageDays(3)).length, 3);
  const config = { ...await files.config(), presets: { small: { width: 100 } } };
  assert.deepEqual((await files.setConfig(config, { dryRun: true })).changes, ['presets']);
  assert.equal((await files.config()).presets, undefined);
  await files.setConfig(config);
  assert.equal((await files.config()).presets.small.width, 100);
  assert.equal((await files.videos()).waiting, 0);
  await assert.rejects(files.videos('b/1'), { status: 409, code: 'videos_off' });
  assert.equal(await files.delete('b/1'), true);
  assert.equal(await files.delete('b/1'), false);

  const large = randomBytes(40_000_000);
  let progress = 0;
  await files.putLarge('large', new Blob([large]), { onProgress: sent => progress = sent });
  assert.equal(progress, large.length);
  assert.ok(large.equals(Buffer.from(await (await files.get('large')).arrayBuffer())));

  const sha256 = (await files.info('large')).sha256;
  assert.equal((await files.putKnown('known', sha256)).sha256, sha256);
  assert.equal(await files.putKnown('known', '0'.repeat(64)), null);
  progress = 0;
  await files.putLarge('known2', new Blob([large]), { sha256, onProgress: sent => progress = sent });
  await files.put('known3', large);
  assert.equal(progress, 0);
  await files.copyFolder('b/', 'c/d/');
  assert.deepEqual(await files.deleteFolder('c/', { dryRun: true }), { files: 1, bytes: 5, failed: 0, problems: [] });
  assert.equal((await files.moveFolder('c/', 'b/', { ifNew: true })).files, 1);
  assert.equal((await files.deleteFolder('b/d/')).files, 1);

  await admin('POST', '/v1/projects/js-test/signing-keys');
  const signed = await files.sign({ path: 'b/2', expiresIn: 60 });
  assert.equal(await (await fetch(signed.url)).text(), 'hello');

  const upload = await files.sign({ method: 'PUT', path: 'once', expiresIn: 60, ifNew: true });
  assert.deepEqual([(await fetch(upload.url, { method: 'PUT', body: '1' })).status, (await fetch(upload.url, { method: 'PUT', body: '2' })).status], [201, 412]);

  const time = Math.floor(Date.now() / 1000);
  const signature = `t=${time},v1=${createHmac('sha256', 's').update(`${time}.{}`).digest('hex')}`;
  assert.equal(await isWebhookValid('s', signature, '{}'), true);
  assert.equal(await isWebhookValid('s', signature, '{ }'), false);
  assert.equal(await isWebhookValid('s', null, '{}'), false);
  console.log('All passed.');
} finally {
  await admin('DELETE', '/v1/projects/js-test');
}
