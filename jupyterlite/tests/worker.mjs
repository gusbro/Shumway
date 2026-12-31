// The service worker (src/Shumway.Web/wwwroot/sw.js), run with stand-ins for
// what a browser gives a worker: which Cross-Origin-Embedder-Policy a
// response gets, by its path and by the browser, for the demo with the
// notebook site under it and for a notebook site with the worker at its own
// root (`sw.js?notebooks=`); and which files it asks of the server each time
// and which it keeps, by their names.
//
//   node worker.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const source = fs.readFileSync(
  fileURLToPath(new URL('../../src/Shumway.Web/wwwroot/sw.js', import.meta.url)), 'utf8');

const CHROMIUM = 'Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36';
const FIREFOX = 'Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0';
const SAFARI = 'Mozilla/5.0 (Macintosh) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15';

/** The worker at `address`, in a browser that says it is `userAgent`. Answers
 *  the headers it gives the response to a request for `path`; `asked` has how
 *  it asked the server for each. `status` gives the status of an answer, by
 *  how it was asked for. */
function worker(address, userAgent, status = () => 200) {
  const handlers = {};
  const asked = [];
  const nothing = { match: async () => undefined, put: async () => {}, addAll: async () => {} };
  const self = {
    location: { href: address, origin: new URL(address).origin },
    addEventListener: (name, handler) => { handlers[name] = handler; },
    skipWaiting() {},
    clients: { claim: async () => {} }
  };
  vm.runInNewContext(source, {
    self, navigator: { userAgent }, URL, Headers, Response, Promise, setTimeout,
    caches: { open: async () => nothing, match: async () => undefined, keys: async () => [], delete: async () => true },
    fetch: async (request, options) => {
      asked.push(options?.cache ?? 'as the browser would');
      return new Response('body', { status: status(asked.at(-1)), headers: { 'Content-Type': 'text/plain' } });
    }
  });
  const get = async (path, mode = 'no-cors') => {
    let answer = null;
    handlers.fetch({
      request: { method: 'GET', url: new URL(path, address).href, mode },
      respondWith: (response) => { answer = response; }
    });
    assert.ok(answer, `the worker left ${path} to the browser`);
    get.status = (await answer).status;
    return (await answer).headers;
  };
  get.asked = asked;
  return get;
}

let failures = 0;
async function check(name, body) {
  try { await body(); console.log(`ok   ${name}`); }
  catch (e) { failures++; console.log(`FAIL ${name}\n     ${e.message}`); }
}
const coep = async (headers) => (await headers).get('Cross-Origin-Embedder-Policy');

await check('every response is isolated', async () => {
  const headers = await worker('https://host/site/sw.js', CHROMIUM)('/site/index.html', 'navigate');
  assert.equal(headers.get('Cross-Origin-Opener-Policy'), 'same-origin');
  assert.equal(headers.get('Cross-Origin-Resource-Policy'), 'same-origin');
  assert.equal(headers.get('Cross-Origin-Embedder-Policy'), 'require-corp');
});

for (const [browser, userAgent] of [['Chromium', CHROMIUM], ['Firefox', FIREFOX]]) {
  await check(`the demo's worker, ${browser}: credentialless under jupyter/, require-corp elsewhere`, async () => {
    const get = worker('https://host/site/sw.js', userAgent);
    assert.equal(await coep(get('/site/jupyter/lab/index.html', 'navigate')), 'credentialless');
    assert.equal(await coep(get('/site/jupyter/shumway/session.js')), 'credentialless');
    assert.equal(await coep(get('/site/index.html', 'navigate')), 'require-corp');
    assert.equal(await coep(get('/site/_framework/dotnet.native.worker.mjs')), 'require-corp');
  });

  await check(`a notebook site's own worker, ${browser}: credentialless everywhere`, async () => {
    const get = worker('https://host/notes/sw.js?notebooks=', userAgent);
    assert.equal(await coep(get('/notes/lab/index.html', 'navigate')), 'credentialless');
    assert.equal(await coep(get('/notes/index.html', 'navigate')), 'credentialless');
    assert.equal(await coep(get('/notes/shumway/_framework/dotnet.native.worker.mjs')), 'credentialless');
  });
}

await check('a directory the address names is the notebooks\'', async () => {
  const get = worker('https://host/site/sw.js?notebooks=books/', CHROMIUM);
  assert.equal(await coep(get('/site/books/lab/index.html', 'navigate')), 'credentialless');
  assert.equal(await coep(get('/site/jupyter/lab/index.html', 'navigate')), 'require-corp');
});

await check('WebKit: require-corp everywhere, in both', async () => {
  const demo = worker('https://host/site/sw.js', SAFARI);
  assert.equal(await coep(demo('/site/jupyter/lab/index.html', 'navigate')), 'require-corp');
  assert.equal(await coep(demo('/site/index.html', 'navigate')), 'require-corp');
  const own = worker('https://host/notes/sw.js?notebooks=', SAFARI);
  assert.equal(await coep(own('/notes/lab/index.html', 'navigate')), 'require-corp');
});

// A file the worker keeps is asked for as the browser would, once: it is in
// the worker's cache after. One it does not keep is asked of the server each
// time, past the copy the browser has.
const how = async (path) => {
  const get = worker('https://host/site/sw.js', CHROMIUM);
  await get(path);
  return get.asked.at(-1);
};

await check('a file named by its contents is kept', async () => {
  for (const path of [
    '/site/_framework/dotnet.native.wasm',
    '/site/main.5xk2j9a0bq.js',                                              // the demo's own
    '/site/jupyter/build/1031.c394b07.js',                                   // JupyterLite's
    '/site/jupyter/build/jlab_core.41dc500.js',
    '/site/jupyter/extensions/some/static/remoteEntry.d056d8b46e21d1d3b43b.js'])
    assert.equal(await how(path), 'as the browser would', path);
});

await check('a file whose name stays is asked of the server each time', async () => {
  for (const path of [
    '/site/jupyter/jupyter-lite.json',
    '/site/jupyter/build/lab/bundle.js',
    '/site/jupyter/build/schemas/all.json',
    '/site/jupyter/build/fa-solid-900.woff2',
    '/site/jupyter/shumway/session.js',
    '/site/jupyter/files/some.default.json',     // seven letters that are a word
    '/site/jupyter/files/some.defaced.js'])      // and seven that could be hex digits
    assert.equal(await how(path), 'no-cache', path);
});

await check('a bad answer the browser kept is asked of the server again', async () => {
  const kept = (cache) => (cache === 'reload' ? 200 : 404);
  const get = worker('https://host/site/sw.js', CHROMIUM, kept);
  await get('/site/_framework/Some.Assembly.5xk2j9a0bq.wasm');
  assert.deepEqual(get.asked, ['as the browser would', 'reload']);
  assert.equal(get.status, 200);
  const gone = worker('https://host/site/sw.js', CHROMIUM, () => 404);
  await gone('/site/_framework/Some.Assembly.5xk2j9a0bq.wasm');
  assert.equal(gone.status, 404);
});

console.log(`${failures} failed`);
process.exit(failures ? 1 : 0);
