// The notebook mirror's push, given the listing a cell's call took: it
// serves when nothing touched the engine's files since, and otherwise the
// mirror asks for a listing of its own, so that an older listing never
// deletes from the store a file a later copy put there. And what a copy does
// with a file it cannot read or write.
//
//   node mirror.mjs
import assert from 'node:assert/strict';
import { createMirror, memoryFiles, writeStored } from '../../src/Shumway.Web/wwwroot/mirror.js';

// The engine's side through a stand-in for the app's exports.
function engine() {
  const files = new Map();
  const calls = [];
  const version = (content) => `${content.length}:${content}`;
  const api = {
    async FilesList() {
      calls.push('FilesList');
      return JSON.stringify([...files].map(([path, content]) => ({ path, modified: version(content) })));
    },
    async FileRead(path) { return files.get(path.slice('/notebooks/'.length)) ?? null; },
    async FileWrite(path, content) { files.set(path.slice('/notebooks/'.length), content); return version(content); },
    async FileRemove(path) { return files.delete(path.slice('/notebooks/'.length)); }
  };
  const listing = () => [...files].map(([path, content]) => ({ path, modified: version(content) }));
  return { files, calls, api, listing };
}

function store() {
  const files = new Map();
  let n = 0;
  return {
    files,
    async list() { return [...files].map(([path, { modified }]) => ({ path, modified })); },
    async read(path) { return files.get(path)?.content ?? null; },
    async write(path, content) { const modified = `s${++n}`; files.set(path, { content, modified }); return modified; },
    async remove(path) { files.delete(path); }
  };
}

let failures = 0;
async function check(name, body) {
  try { await body(); console.log(`ok   ${name}`); }
  catch (e) { failures++; console.log(`FAIL ${name}\n     ${e.message}`); }
}

await check('a listing taken with the cell serves its push, and FilesList is not called', async () => {
  const e = engine();
  const s = store();
  const memory = memoryFiles(e.api, '/notebooks');
  const mirror = createMirror(memory, s, { oneAtATime: true });
  await mirror.pull();
  const since = memory.since();
  e.files.set('out.txt', 'hi');                       // what the cell wrote
  const result = await mirror.push({ since, files: e.listing() });
  assert.deepEqual(result, { copied: 1, removed: 0 });
  assert.equal(s.files.get('out.txt')?.content, 'hi');
  assert.deepEqual(e.calls, []);
});

await check('a pull between the call and its push makes the push list for itself', async () => {
  const e = engine();
  const s = store();
  const memory = memoryFiles(e.api, '/notebooks');
  const mirror = createMirror(memory, s, { oneAtATime: true });
  const since = memory.since();
  const taken = e.listing();                          // the cell's listing: empty
  await s.write('upload.txt', 'from the file browser');
  await mirror.pull();                                // another kernel's cell pulls it in
  assert.equal(e.files.get('upload.txt'), 'from the file browser');
  const result = await mirror.push({ since, files: taken });
  assert.equal(s.files.get('upload.txt')?.content, 'from the file browser', 'the older listing deleted it');
  assert.deepEqual(result, { copied: 0, removed: 0 });
  assert.deepEqual(e.calls, ['FilesList']);
});

await check('another push between the call and its push makes it list for itself', async () => {
  const e = engine();
  const s = store();
  const memory = memoryFiles(e.api, '/notebooks');
  const mirror = createMirror(memory, s, { oneAtATime: true });
  const since = memory.since();
  const taken = e.listing();                          // this cell's listing: empty
  e.files.set('other.txt', 'another kernel wrote it');
  await mirror.push();                                // that kernel's push copies it
  const result = await mirror.push({ since, files: taken });
  assert.equal(s.files.get('other.txt')?.content, 'another kernel wrote it', 'the older listing deleted it');
  assert.deepEqual(result, { copied: 0, removed: 0 });
  assert.deepEqual(e.calls, ['FilesList', 'FilesList']);
});

await check('a file the cell deleted goes from the store, with the listing it took', async () => {
  const e = engine();
  const s = store();
  const memory = memoryFiles(e.api, '/notebooks');
  const mirror = createMirror(memory, s, { oneAtATime: true });
  e.files.set('old.txt', 'x');
  await mirror.push();
  assert.ok(s.files.has('old.txt'));
  const since = memory.since();
  e.files.delete('old.txt');                          // the cell deletes it
  const result = await mirror.push({ since, files: e.listing() });
  assert.deepEqual(result, { copied: 0, removed: 1 });
  assert.ok(!s.files.has('old.txt'));
});

/** `s`, failing on the paths `bad` holds, with `error`. */
function failing(s, method, bad, error = () => new Error('no room')) {
  const work = s[method];
  s[method] = async (path, ...rest) => { if (bad.has(path)) throw error(); return work(path, ...rest); };
  return s;
}

await check('a file that cannot be written does not keep the others from the store', async () => {
  const e = engine();
  const bad = new Set(['b.txt']);
  const s = failing(store(), 'write', bad);
  const mirror = createMirror(memoryFiles(e.api, '/notebooks'), s, { oneAtATime: true });
  for (const name of ['a.txt', 'b.txt', 'c.txt']) e.files.set(name, name);
  await assert.rejects(mirror.push(), (error) =>
    /no room/.test(error.message) && error.copied === 2 && error.failures.length === 1
      && error.failures[0].path === 'b.txt');
  assert.deepEqual([...s.files.keys()], ['a.txt', 'c.txt']);
  bad.clear();
  assert.deepEqual(await mirror.push(), { copied: 1, removed: 0 });
  assert.equal(s.files.get('b.txt')?.content, 'b.txt');
});

await check('a stored file that could not be read is not written over, nor deleted', async () => {
  const e = engine();
  const bad = new Set(['mine.txt']);
  const s = failing(store(), 'read', bad);
  await s.write('mine.txt', 'a week of work');
  await s.write('other.txt', 'other');
  const mirror = createMirror(memoryFiles(e.api, '/notebooks'), s, { oneAtATime: true });
  await assert.rejects(mirror.pull(), (error) => error.copied === 1);
  assert.equal(e.files.get('other.txt'), 'other');
  await assert.doesNotReject(mirror.push());
  assert.equal(s.files.get('mine.txt')?.content, 'a week of work');
  e.files.set('mine.txt', '');                        // a new file of that name
  await assert.rejects(mirror.push(), /could not be read, and is kept/);
  assert.equal(s.files.get('mine.txt')?.content, 'a week of work');
  bad.clear();
  await mirror.pull();
  assert.equal(e.files.get('mine.txt'), 'a week of work');
});

await check('a store that stops answering ends the copy, and nothing is deleted', async () => {
  const e = engine();
  const bad = new Set();
  const s = failing(store(), 'write', bad, () => Object.assign(new Error('no answer'), { stalled: true }));
  const mirror = createMirror(memoryFiles(e.api, '/notebooks'), s, { oneAtATime: true });
  for (const name of ['a.txt', 'b.txt', 'c.txt']) e.files.set(name, name);
  await mirror.push();
  e.files.delete('c.txt');
  e.files.set('a.txt', 'a new text');
  bad.add('a.txt');
  await assert.rejects(mirror.push(), (error) => error.stalled && error.failures.length === 1);
  assert.deepEqual([...s.files.keys()], ['a.txt', 'b.txt', 'c.txt']);
});

await check('a new file that cannot be written is not left in storage empty', async () => {
  const files = new Map([['old.pl', 'old']]);
  let room = false;
  const directory = {
    async getFileHandle(name, { create = false } = {}) {
      if (!files.has(name)) { if (!create) throw new Error('NotFoundError'); files.set(name, ''); }
      return {
        async createWritable() {
          let text = '';
          return {
            async write(content) { if (!room) throw new Error('no room'); text = content; },
            async close() { files.set(name, text); },
            async abort() { }
          };
        }
      };
    },
    async removeEntry(name) { files.delete(name); }
  };
  await assert.rejects(writeStored(directory, 'new.pl', 'new'), /no room/);
  await assert.rejects(writeStored(directory, 'old.pl', 'newer'), /no room/);
  assert.deepEqual([...files], [['old.pl', 'old']]);
  room = true;
  await writeStored(directory, 'new.pl', 'new');
  assert.deepEqual([...files], [['old.pl', 'old'], ['new.pl', 'new']]);
});

console.log(failures === 0 ? 'mirror: every check passed' : `mirror: ${failures} failed`);
process.exit(failures === 0 ? 0 : 1);
