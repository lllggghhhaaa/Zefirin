// Client for the files of a Zefirin project. No dependencies; for Node.js 20 or later, Deno and Bun.
// Keep keys out of browsers: let your server call sign(), and upload to the address it returns.

export class ZefirinError extends Error {
  constructor(status, code, message) {
    super(message);
    this.name = 'ZefirinError';
    this.status = status;
    this.code = code;
  }
}

const attempts = 4;
const askFirst = 1024 * 1024; // For smaller content, asking takes about as long as sending it.
const encodePath = path => path.split('/').map(encodeURIComponent).join('/');
const hex = buffer => Array.from(new Uint8Array(buffer), b => b.toString(16).padStart(2, '0')).join('');
const toBytes = content => typeof content === 'string' ? new TextEncoder().encode(content) : content instanceof ArrayBuffer ? new Uint8Array(content) : content;

export class ZefirinProject {
  #root; #key; #retryDelay;

  constructor({ url, project, key, retryDelay = 500 }) {
    this.#root = `${url.replace(/\/+$/, '')}/v1/projects/${encodeURIComponent(project)}`;
    this.#key = key;
    this.#retryDelay = retryDelay;
  }

  async put(path, content, { contentType = 'application/octet-stream', ifNew = false, ifSha256 } = {}) {
    const body = toBytes(content);
    const sha256 = hex(await crypto.subtle.digest('SHA-256', body));
    const known = body.byteLength >= askFirst ? await this.putKnown(path, sha256, { contentType, ifNew, ifSha256 }) : null;
    if (known) return known;
    const headers = { 'Content-Type': contentType, 'X-Content-Sha256': sha256, ...conditions(ifNew, ifSha256) };
    return (await this.#send('PUT', `/files/${encodePath(path)}`, { body, headers })).json();
  }

  // Stores a file without sending it, if the project has its content already. Null if it must be uploaded.
  async putKnown(path, sha256, { contentType = 'application/octet-stream', ifNew = false, ifSha256 } = {}) {
    const [result] = await this.batch([{ action: 'Put', path, sha256, contentType, ifNew, ifSha256 }]);
    return result.status === 404 || result.status === 400 ? null : checked(result); // Servers that don't know this yet answer 400.
  }

  // Blob or File: sent in parts over several connections, each read only when it is its turn.
  async putLarge(path, blob, { contentType = blob.type || 'application/octet-stream', ifNew = false, ifSha256, sha256, connections = 4, onProgress } = {}) {
    if (blob.size === 0) return this.put(path, new Uint8Array(), { contentType, ifNew, ifSha256 });
    const known = sha256 ? await this.putKnown(path, sha256, { contentType, ifNew, ifSha256 }) : null;
    if (known) return known;
    const upload = await (await this.#send('POST', '/uploads', { json: { path, contentType, length: blob.size } })).json();
    const count = Math.ceil(blob.size / upload.partSize);
    let next = 1, sent = 0, failed = false;
    const work = async () => {
      while (next <= count && !failed) {
        const number = next++;
        const part = blob.slice((number - 1) * upload.partSize, number * upload.partSize);
        try {
          await this.#send('PUT', `/uploads/${upload.id}/parts/${number}`, { body: await part.arrayBuffer() });
        } catch (error) {
          failed = true;
          throw error;
        }
        onProgress?.(sent += part.size, blob.size);
      }
    };
    try {
      const results = await Promise.allSettled(Array.from({ length: Math.min(connections, count) }, work));
      const problem = results.find(r => r.status === 'rejected');
      if (problem) throw problem.reason;
      return await (await this.#send('POST', `/uploads/${upload.id}/complete`, { json: { sha256 }, headers: conditions(ifNew, ifSha256) })).json();
    } catch (error) {
      await this.#send('DELETE', `/uploads/${upload.id}`).catch(() => {}); // The server removes it by itself after some days.
      throw error;
    }
  }

  // The Response of fetch, or null if there is no such file.
  async get(path, { from, to, preset, version } = {}) {
    const headers = from === undefined && to === undefined ? {} : { Range: `bytes=${from ?? 0}-${to ?? ''}` };
    const query = preset ? `?preset=${encodeURIComponent(preset)}` : version ? `?as=${encodeURIComponent(version)}` : '';
    return this.#orNull(() => this.#send('GET', `/files/${encodePath(path)}${query}`, { headers }));
  }

  async info(path) {
    const [result] = await this.batch([{ action: 'Info', path }]);
    return result.status === 404 ? null : checked(result);
  }

  async delete(path, { ifSha256 } = {}) {
    return await this.#orNull(() => this.#send('DELETE', `/files/${encodePath(path)}`, { headers: conditions(false, ifSha256) })) !== null;
  }

  async copy(path, to, { ifNew = false } = {}) {
    return checked((await this.batch([{ action: 'Copy', path, to, ifNew }]))[0]);
  }

  async move(path, to, { ifNew = false } = {}) {
    return checked((await this.batch([{ action: 'Move', path, to, ifNew }]))[0]);
  }

  // Folders end in "/". One file that fails doesn't stop the others: look at failed and problems.
  async deleteFolder(path, { dryRun = false } = {}) {
    return this.#folder({ action: 'Delete', path, dryRun });
  }

  async copyFolder(path, to, { ifNew = false, dryRun = false } = {}) {
    return this.#folder({ action: 'Copy', path, to, ifNew, dryRun });
  }

  async moveFolder(path, to, { ifNew = false, dryRun = false } = {}) {
    return this.#folder({ action: 'Move', path, to, ifNew, dryRun });
  }

  // The server does what it can in some seconds, and says where to go on.
  async #folder(request) {
    const all = { files: 0, bytes: 0, failed: 0, problems: [] };
    for (let cursor; ;) {
      const result = await (await this.#send('POST', '/folders', { json: { ...request, cursor } })).json();
      for (const name of ['files', 'bytes', 'failed']) all[name] += result[name];
      all.problems = [...all.problems, ...result.problems].slice(0, 100);
      if (!(cursor = result.next)) return all;
    }
  }

  async *list(prefix = '') {
    for (let cursor; ;) {
      const page = await this.listPage(prefix, { cursor });
      yield* page.files;
      if (!(cursor = page.next)) return;
    }
  }

  async listPage(prefix = '', { cursor, folders = false } = {}) {
    const query = new URLSearchParams({ prefix, ...(cursor && { cursor }), ...(folders && { delimiter: '/' }) });
    return (await this.#send('GET', `/files?${query}`)).json();
  }

  // Files with this text anywhere in their path.
  async *search(text, prefix = '') {
    for (let cursor; ;) {
      const query = new URLSearchParams({ contains: text, prefix, ...(cursor && { cursor }) });
      const page = await (await this.#send('GET', `/files?${query}`)).json();
      yield* page.files;
      if (!(cursor = page.next)) return;
    }
  }

  async project() {
    return (await this.#send('GET', '')).json();
  }

  async usage() {
    return (await this.#send('GET', '/usage')).json();
  }

  async usageDays(days = 30) {
    return (await this.#send('GET', `/usage/days?days=${days}`)).json();
  }

  // Length, size and versions of a video or audio file. Without a path: what is made now, and what waits.
  async videos(path) {
    return (await this.#send('GET', path === undefined ? '/videos' : `/videos/${encodePath(path)}`)).json();
  }

  async config() {
    return (await this.#send('GET', '/config')).json();
  }

  async setConfig(config, { dryRun = false } = {}) {
    return (await this.#send('PUT', `/config${dryRun ? '?dryRun=true' : ''}`, { json: config })).json();
  }

  async batch(operations) {
    return (await (await this.#send('POST', '/batch', { json: { operations } })).json()).results;
  }

  async sign(request) {
    return (await this.#send('POST', '/sign', { json: { method: 'GET', ...request } })).json();
  }

  async #orNull(action) {
    try {
      return await action();
    } catch (error) {
      if (error instanceof ZefirinError && error.status === 404) return null;
      throw error;
    }
  }

  async #send(method, path, { body, json, headers } = {}) {
    for (let attempt = 1; ; attempt++) {
      let response, problem;
      try {
        response = await fetch(this.#root + path, {
          method,
          body: json === undefined ? body : JSON.stringify(json),
          headers: { Authorization: `Bearer ${this.#key}`, ...(json !== undefined && { 'Content-Type': 'application/json' }), ...headers },
        });
      } catch (error) {
        problem = error; // The connection failed.
      }
      if (response?.ok) return response;
      const wait = Number(response?.headers.get('Retry-After') ?? NaN);
      if (response) problem = await toError(response);
      const again = !response || [429, 502, 503, 504].includes(response.status);
      if (!again || attempt === attempts || wait > 60) throw problem;
      await new Promise(resolve => setTimeout(resolve, Number.isNaN(wait) ? this.#retryDelay * 2 ** (attempt - 1) : wait * 1000));
    }
  }
}

// Whether a webhook's message comes from the server. body: exactly the text or bytes that arrived.
export async function isWebhookValid(secret, signature, body, { maxAgeSeconds = 300 } = {}) {
  const match = /^t=(\d+),v1=([0-9a-f]{64})$/.exec(signature ?? '');
  if (!match || Math.abs(Date.now() / 1000 - Number(match[1])) > maxAgeSeconds) return false;
  const text = new Uint8Array([...toBytes(`${match[1]}.`), ...toBytes(body)]);
  const key = await crypto.subtle.importKey('raw', toBytes(secret), { name: 'HMAC', hash: 'SHA-256' }, false, ['verify']);
  return crypto.subtle.verify('HMAC', key, Uint8Array.from(match[2].match(/../g), h => parseInt(h, 16)), text);
}

function conditions(ifNew, ifSha256) {
  return { ...(ifNew && { 'If-None-Match': '*' }), ...(ifSha256 && { 'If-Match': `"${ifSha256}"` }) };
}

function checked(result) {
  if (result.status >= 300) throw new ZefirinError(result.status, result.error, result.message);
  return result.file;
}

async function toError(response) {
  const error = await response.json().catch(() => null); // May come from a proxy in between.
  return new ZefirinError(response.status, error?.error, error?.message ?? `The server answered ${response.status}.`);
}
