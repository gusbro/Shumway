// Making the page's files outlive the page, grouped by project.
//
// A workspace is a directory the engine can see: Prolog's files live in the
// browser's in-memory filesystem, which is what makes consult/1 and open/4 work
// in a browser at all, and the active workspace is the current directory. In-
// memory means gone on reload, so each workspace is mirrored to OPFS: origin-
// private storage, no permission prompt, survives reloads, available in every
// current browser.
//
// The mirror is deliberately one-directional at each moment: OPFS -> memory when
// the page loads, memory -> OPFS after anything changes. Nothing merges, so
// there is no case where two versions of a file have to be reconciled.
//
// Real files on the user's disk are a separate, explicit act (open/save/export
// below), because reading and writing someone's filesystem should be something
// they asked for rather than something a page does while they are not looking.

// Only for the examples' bookkeeping: which version of each one this profile
// was given, so a shipped change can reach it without writing over an edit.
import * as settings from './settings.js';
import { createMirror, writeStored } from './mirror.js';

let engine = null;

export function init(exports) { engine = exports; }

// --- the in-memory side (the engine's) -----------------------------------
// All of these are async because the engine's exports are: the runtime lives on
// its own thread, so every call to it is a message and a reply.

const lines = (s) => (s.length === 0 ? [] : s.split('\n'));

export const names = async () => lines(await engine.WorkspaceNames());
export const create = (name) => engine.WorkspaceCreate(name);
// The workspace is the active one at the call when it is left out.
export const list = async (workspace = active()) => lines(await engine.WorkspaceList(workspace));
export const read = (name, workspace = active()) => engine.WorkspaceRead(workspace, name);
export const write = (name, content, workspace = active()) => engine.WorkspaceWrite(workspace, name, content);
export const remove = (name, workspace = active()) => engine.WorkspaceDelete(workspace, name);
export const consultFile = (name) => engine.ConsultWorkspaceFile(name);

/** Removes a workspace and its files, from memory and from storage. */
export async function removeWorkspace(name) {
  const err = await engine.WorkspaceRemove(name);
  if (err) return err;
  // A workspace made later under this name starts with nothing copied. A copy
  // still under way would bring the directory back after it is removed.
  const mirror = mirrors.get(name);
  mirrors.delete(name);
  problems.delete(name);
  notRestored.delete(name);
  if (persistent()) {
    if (mirror) await withTimeout(mirror.settled(), 3000);
    try { await (await root()).removeEntry(name, { recursive: true }); } catch { /* never stored */ }
  }
  return null;
}

// --- the persistent side (OPFS) ------------------------------------------

// Whether storage answered when it was asked, not whether the interface is
// there: a private window has getDirectory and throws from it, and a page
// that believed the interface told the user their files were kept.
let usable = typeof navigator !== 'undefined' && !!navigator.storage?.getDirectory;

/** True when this browser gives us origin-private storage. */
export const persistent = () => usable;

/** Asks storage for its root, once, before anything relies on it, and has it
 *  keep a small file. A browser can give the root and fail every write: what is
 *  stored is still brought back then, and the reader is told. */
export async function probe() {
  if (!usable) return false;
  const opfs = await withTimeout(navigator.storage.getDirectory().catch(() => null), 3000, null);
  usable = opfs !== null;
  if (!usable) return false;
  try {
    await limited(async () => {
      await writeStored(opfs, 'write-test', 'kept');
      if (await (await (await opfs.getFileHandle('write-test')).getFile()).text() !== 'kept')
        throw new Error('a file did not come back as it was written');
      await opfs.removeEntry('write-test');
    });
  } catch (error) {
    toldAlready = true;
    tell(`This browser does not save files (${reasonOf(error)}). Yours last until you close the page.`);
  }
  return true;
}

// Who is told that files are not being saved, and that they are again.
let tell = () => { };

// The reader knows that nothing is saved: each file is not told again.
let toldAlready = false;

/** Calls `listener` with a sentence when files stop being saved or a stored
 *  one cannot be read, and with null when files are saved again. */
export const onStorageProblem = (listener) => { tell = listener; };

const reasonOf = (error) => (error?.message || String(error)).replace(/\.$/, '');

const root = async () => (await navigator.storage.getDirectory())
  .getDirectoryHandle('workspaces', { create: true });

/** The promise's value, or `fallback` when it has none within `ms`. The work
 *  behind it goes on. */
function withTimeout(promise, ms, fallback) {
  let timer;
  return Promise.race([
    promise,
    new Promise((resolve) => { timer = setTimeout(resolve, ms, fallback); }),
  ]).finally(() => clearTimeout(timer));
}

/** Storage must not be able to hang the page: one operation on one file that
 *  has no answer in this long is taken for one that never will, and ends the
 *  copy it is part of. A copy has no limit of its own, however many files it
 *  has, and neither has the engine's side, which waits for a running goal. */
const STORAGE_LIMIT_MS = 10000;

function limited(work) {
  let timer;
  return Promise.race([
    work(),
    new Promise((_, reject) => {
      timer = setTimeout(() => reject(Object.assign(
        new Error('the browser\'s storage does not answer'), { stalled: true })), STORAGE_LIMIT_MS);
    }),
  ]).finally(() => clearTimeout(timer));
}

// One mirror for each workspace, kept: it remembers what it copied, which is
// what tells a file deleted here from one that was never brought here.
const mirrors = new Map();

function mirrorOf(workspace) {
  let mirror = mirrors.get(workspace);
  if (mirror) return mirror;
  const stored = async () => (await root()).getDirectoryHandle(workspace, { create: true });
  mirror = createMirror(
    // Neither side tells versions apart, so a copy takes every file.
    {
      list: async () => (await list(workspace)).map((path) => ({ path })),
      read: (name) => read(name, workspace),
      async write(name, text) {
        const problem = await write(name, text, workspace);
        if (problem) throw new Error(problem);
      },
      remove: async (name) => { await remove(name, workspace); },
    },
    {
      list: () => limited(async () => {
        const files = [];
        for await (const [name, handle] of (await stored()).entries())
          if (handle.kind === 'file') files.push({ path: name });
        if (restoring) restoring.total += files.length;
        return files;
      }),
      read: (name) => limited(async () => {
        if (restoring) restoring.step(++restoring.done, restoring.total);
        return (await (await (await stored()).getFileHandle(name)).getFile()).text();
      }),
      write: (name, text) => limited(async () => writeStored(await stored(), name, text)),
      remove: (name) => limited(async () => {
        const directory = await stored();
        try { await directory.removeEntry(name); } catch { /* not stored */ }
      }),
    }, { oneAtATime: true });
  mirrors.set(workspace, mirror);
  return mirror;
}

// Workspaces that are stored and could not be listed, with the reason: saving
// one could put an empty file in place of a stored one nobody has seen. null
// stands for all of them, when storage did not say which it holds.
const notRestored = new Map();

// How far the restore is, while there is one.
let restoring = null;

/** Copies every stored workspace into the engine's filesystem. Returns how many
 *  files arrived, across all of them.
 *  @param {(done: number, total: number) => void} step told as it goes; the
 *         total is of the workspaces listed so far, and grows. */
export async function restoreAll(step = () => { }) {
  if (!persistent()) return 0;
  restoring = { done: 0, total: 0, step };
  try { return await restoreCore(); }
  finally { restoring = null; }
}

async function restoreCore() {
  let count = 0;
  const unread = [];
  let stored;
  try {
    stored = await limited(async () => {
      const names = [];
      for await (const [name, handle] of (await root()).entries())
        if (handle.kind === 'directory') names.push(name);
      return names;
    });
  } catch (error) {
    notRestored.set(null, reasonOf(error));
    tell(`The files stored in this browser could not be read (${reasonOf(error)}). `
      + 'Nothing is saved until you reload the page, so that they are not replaced.');
    return 0;
  }
  let stalled = null;
  for (const workspace of stored) {
    await create(workspace);   // one with no files is a workspace too
    try {
      if (stalled) throw stalled;
      count += (await mirrorOf(workspace).pull()).copied;
    } catch (error) {
      count += error.copied ?? 0;
      if (error.stalled) stalled = error;
      if (error.stalled || !error.failures) {
        notRestored.set(workspace, reasonOf(error));
        unread.push([workspace, error]);
      } else {
        for (const failure of error.failures) unread.push([`${workspace}/${failure.path}`, failure.error]);
      }
    }
  }
  if (unread.length > 0)
    tell(`Not read from this browser's storage: ${some(unread.map(([name]) => name))} `
      + `(${reasonOf(unread[0][1])}). They are still stored. Nothing is saved over them until you reload the page.`);
  return count;
}

const some = (names) => (names.length <= 3 ? names.join(', ')
  : `${names.slice(0, 3).join(', ')} and ${names.length - 3} more`);

// The push of each workspace that has not begun. It takes the files as they
// are when it begins, so whoever asks meanwhile needs no other.
const waiting = new Map();

/** Copies a workspace into OPFS, deleting what is no longer in it. False when
 *  it failed, or is still under way after three seconds: it goes on, behind a
 *  goal that runs. */
export async function persist(workspace = active()) {
  if (!persistent()) return false;
  let push = waiting.get(workspace);
  if (!push) {
    const mirror = mirrorOf(workspace);
    push = mirror.settled().then(() => {
      waiting.delete(workspace);
      return pushOf(workspace, mirror);
    });
    waiting.set(workspace, push);
  }
  return withTimeout(push, 3000, false);
}

// What each workspace's last push said, for the ones that failed.
const problems = new Map();

async function pushOf(workspace, mirror) {
  if (mirrors.get(workspace) !== mirror) return true;   // removed meanwhile
  let problem = null;
  try {
    const reason = notRestored.get(null) ?? notRestored.get(workspace);
    if (reason) throw new Error(`what is stored of it could not be read: ${reason}`);
    await mirror.push();
  } catch (error) {
    const what = error.failures ? some(error.failures.map(({ path }) => path)) : `workspace ${workspace}`;
    problem = `Not saved in this browser: ${what} (${reasonOf(error)}). `
      + 'It lasts until you close the page. Use Export to keep it.';
  }
  const before = problems.get(workspace) ?? null;
  if (problem === null) problems.delete(workspace);
  else problems.set(workspace, problem);
  if (problem === null) {
    if (before !== null || toldAlready) tell(null);
    toldAlready = false;
  } else if (problem !== before && !toldAlready) tell(problem);
  return problem === null;
}

let activeName = 'scratch';
export async function setActive(name) {
  const err = await engine.WorkspaceSelect(name);
  if (!err) activeName = name;
  return err;
}
export const active = () => activeName;

async function forget(names) {
  if (!persistent()) return;
  try {
    const opfs = await navigator.storage.getDirectory();
    for (const name of names) {
      try { await opfs.removeEntry(name, { recursive: true }); } catch { /* not there */ }
    }
  } catch { /* no storage; nothing to forget */ }
}

/** Erases every stored workspace. Used when settings of an older shape are
 *  discarded and the layout they were written against no longer applies. */
export const forgetStorage = () => forget(['workspaces', 'workspace']);

/** Erases the flat directory files lived in before workspaces existed. It is
 *  unreadable under this layout no matter what the settings say, so it goes on
 *  every load — the check costs nothing and it only ever finds something once. */
export const forgetLegacyStorage = () => forget(['workspace']);

/** Why a workspace's last persist failed, or null. */
export const storageError = (workspace = active()) => problems.get(workspace) ?? null;

// --- exporting -----------------------------------------------------------

/** Downloads `content` as `name`, through the file picker where there is one. */
export async function saveFile(suggestedName, content) {
  if (window.showSaveFilePicker) {
    const handle = await window.showSaveFilePicker({
      suggestedName,
      types: [{ description: 'Prolog', accept: { 'text/plain': ['.pl'] } }],
    });
    const writable = await handle.createWritable();
    await writable.write(content);
    await writable.close();
    return handle.name;
  }
  download(new Blob([content], { type: 'text/plain' }), suggestedName);
  return suggestedName;
}

/** Downloads the active workspace as a zip. The engine builds it (it owns the
 *  filesystem) and hands it over base64-encoded, since an array cannot cross
 *  inside a Task. */
export async function exportZip() {
  const name = active();
  const bytes = Uint8Array.from(atob(await engine.WorkspaceZip()), (c) => c.charCodeAt(0));
  download(new Blob([bytes], { type: 'application/zip' }), `${name}.zip`);
  return `${name}.zip`;
}

function download(blob, name) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  a.click();
  URL.revokeObjectURL(url);
}

// --- the user's own files ------------------------------------------------

/** True when the browser can open real files (Chromium today). */
export const canPickFiles = () => typeof window !== 'undefined' && !!window.showOpenFilePicker;

/**
 * Opens files the user chooses and puts them in the active workspace.
 * @param {(name: string) => Promise<boolean>} confirmReplace asked about a
 *        file this workspace already holds with different text; the default
 *        replaces without asking, for callers that have nobody to ask.
 * @returns {Promise<Array<{name: string, kept: boolean}>>} see acceptFiles
 */
export async function openFiles(confirmReplace = async () => true) {
  return acceptFiles(await pickFiles(), confirmReplace);
}

/**
 * Reads the files the user picks. Falls back to an <input type=file> where the
 * picker does not exist, which every browser has — the difference is only that
 * saving cannot write back to the same file. The picker opens before this
 * returns its promise, so a caller in a click handler calls it before any
 * await of its own: a browser that wants a user's gesture to open a picker
 * does not see one after an await.
 * @returns {Promise<Array<{name: string, text: string}>>} empty if dismissed
 */
export async function pickFiles() {
  const picked = [];
  if (canPickFiles()) {
    let handles;
    try {
      handles = await window.showOpenFilePicker({
        multiple: true,
        types: [{ description: 'Prolog', accept: { 'text/plain': ['.pl', '.pro', '.prolog'] } }],
      });
    } catch (ex) {
      if (ex && ex.name === 'AbortError') return picked;   // dismissed
      throw ex;
    }
    for (const handle of handles) {
      const file = await handle.getFile();
      picked.push({ name: file.name, text: await file.text() });
    }
    return picked;
  }

  return new Promise((resolve) => {
    const input = document.createElement('input');
    input.type = 'file';
    input.multiple = true;
    input.accept = '.pl,.pro,.prolog,text/plain';
    input.addEventListener('change', async () => {
      for (const file of input.files ?? [])
        picked.push({ name: file.name, text: await file.text() });
      resolve(picked);
    }, { once: true });
    input.click();
  });
}

/**
 * Whether two versions of a file hold the same text. Line endings do not
 * count: the editor hands back \n whatever came in, so a file that arrived
 * with CRLF and was saved once here would otherwise look changed every time it
 * was reopened — and asking about a difference nobody made is worse than not
 * asking at all.
 */
const sameText = (a, b) => a.replace(/\r\n/g, '\n') === b.replace(/\r\n/g, '\n');

/**
 * Puts files that have been read into the active workspace. Reopening a file
 * edited elsewhere is what the picker is FOR, so a new file, and one whose
 * text is unchanged, go straight in. One that is here already and now holds
 * different text is the case with something to lose, and only that one is
 * asked about.
 *
 * @param {Array<{name: string, text: string}>} picked
 * @param {(name: string) => Promise<boolean>} confirmReplace
 * @returns {Promise<Array<{name: string, kept: boolean}>>} what arrived, in
 *          the order picked; `kept` means this workspace's own copy stayed.
 */
export async function acceptFiles(picked, confirmReplace) {
  const settled = [];
  for (const file of picked) {
    const here = await read(file.name);
    const present = here !== null && here !== undefined;
    const same = present && sameText(here, file.text);
    const take = same || !present || await confirmReplace(file.name);
    if (take && !same) await write(file.name, file.text);
    settled.push({ name: file.name, kept: !take });
  }
  return settled;
}

// --- the examples --------------------------------------------------------

/** The examples workspace's files, fetched from the site. */
export const EXAMPLE_FILES = [
  'family.pl', 'boards.pl', 'zebra.pl', 'clpfd.pl', 'clpr.pl',
  'coroutining.pl', 'dcg.pl', 'tabling.pl',
];

export const EXAMPLES_WORKSPACE = 'examples';

/**
 * Fills the examples workspace, leaving the active one where it was. Runs
 * whenever the workspace is ABSENT at boot: deleting it and reloading is how a
 * fresh, current copy is asked for. (It was once-ever, "respecting" deletion —
 * which also meant an updated example could never reach an existing profile,
 * and deleting it left you with no way back.)
 *
 * With onlyMissing, it adds the examples this profile has never seen AND
 * brings the untouched ones up to date (see refreshExample below), so a
 * corrected example reaches an existing profile without ever writing over a
 * file someone edited. Offline it changes nothing: an example that cannot be
 * fetched is one we have no newer version of, which is not an error.
 */
export async function seedExamples(onlyMissing = false) {
  await create(EXAMPLES_WORKSPACE);
  const present = onlyMissing ? new Set(await list(EXAMPLES_WORKSPACE)) : new Set();
  const known = { ...(settings.get().exampleHashes ?? {}) };
  for (const name of EXAMPLE_FILES) {
    let source;
    try { source = await (await fetch('examples/' + name)).text(); }
    catch { continue; }   // offline: whatever is already here is what we use
    // An empty one is what a save that failed left in an older version.
    if (!present.has(name) || (await read(name, EXAMPLES_WORKSPACE)) === '') {
      await write(name, source, EXAMPLES_WORKSPACE);
      known[name] = await fingerprint(source);
      continue;
    }
    const refreshed = await refreshExample(name, source, known[name]);
    if (refreshed !== null) known[name] = refreshed;
  }
  settings.update({ exampleHashes: known });
  await persist(EXAMPLES_WORKSPACE);
}

/**
 * Brings one already-present example up to date, when it is safe to.
 *
 * The rule is that a file you edited is YOURS. `baseline` is what this profile
 * was given last time; a local copy that still matches it has not been touched,
 * so a newer shipped version can replace it. A local copy that differs was
 * edited here and is left alone for good, whatever ships later.
 *
 * A profile that predates the bookkeeping has no baseline. It adopts what is
 * here rather than assuming it is pristine — an edited file must not be
 * clobbered by the first update that comes along.
 *
 * @returns the new baseline, or null to leave the recorded one as it is.
 */
async function refreshExample(name, shipped, baseline) {
  const local = await fingerprint((await read(name, EXAMPLES_WORKSPACE)) ?? '');
  if (local === null) return null;                 // no digest here: never touch
  if (baseline === undefined) return local;        // first sight: adopt, do not judge
  if (local !== baseline) return null;             // edited here
  const current = await fingerprint(shipped);
  if (current === baseline) return null;           // already up to date
  await write(name, shipped, EXAMPLES_WORKSPACE);
  return current;
}

/** The files here that are the reader's: neither empty nor an example as it
 *  came. */
export async function ownFiles() {
  const hashes = settings.get().exampleHashes ?? {};
  const own = [];
  for (const workspace of await names())
    for (const file of await list(workspace)) {
      const text = (await read(file, workspace)) ?? '';
      if (text.trim() === '') continue;
      if (workspace === EXAMPLES_WORKSPACE && hashes[file] === await fingerprint(text)) continue;
      own.push(`${workspace}/${file}`);
    }
  return own;
}

/** Enough of a SHA-256 to tell two texts apart. Null where the browser has no
 *  subtle crypto, which turns the refresh off rather than guessing. Exported
 *  because the selftest has to plant a baseline to exercise the refresh. */
export async function fingerprint(text) {
  if (!globalThis.crypto?.subtle) return null;
  const hash = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
  return [...new Uint8Array(hash).slice(0, 8)]
    .map((byte) => byte.toString(16).padStart(2, '0')).join('');
}
