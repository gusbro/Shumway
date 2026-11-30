// Points the extension at the newest JupyterLite and JupyterLab on npm,
// pre-releases included, for the check that runs each week
// (.github/workflows/notebooks-next.yml): JupyterLite moves its API between
// minor versions, and this finds it before a release does.
//
//   node jupyterlite/next.mjs
//
// It rewrites extension/package.json and installs with no lock file. It is
// not for a tree that will be committed.

import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const extension = path.join(path.dirname(fileURLToPath(import.meta.url)), 'extension');
const file = path.join(extension, 'package.json');
const manifest = JSON.parse(fs.readFileSync(file, 'utf8'));

/** 1 when version `a` is newer than `b`, -1 when older: a release is newer
 *  than its own pre-releases, and pre-releases go by their last number. */
function compare(a, b) {
  const parts = (version) => {
    const [release, pre] = version.split('-');
    return { numbers: release.split('.').map(Number), pre: pre ?? null };
  };
  const x = parts(a), y = parts(b);
  for (let i = 0; i < 3; i++)
    if (x.numbers[i] !== y.numbers[i]) return x.numbers[i] > y.numbers[i] ? 1 : -1;
  if (x.pre === y.pre) return 0;
  if (x.pre === null) return 1;
  if (y.pre === null) return -1;
  return x.pre.localeCompare(y.pre, undefined, { numeric: true });
}

/** The newest version of a package among its `latest` and `next`. */
async function newest(name) {
  const answer = await fetch(`https://registry.npmjs.org/-/package/${name.replace('/', '%2f')}/dist-tags`);
  if (!answer.ok) throw new Error(`${name}: the registry answered ${answer.status}`);
  const tags = await answer.json();
  return tags.next && compare(tags.next, tags.latest) > 0 ? tags.next : tags.latest;
}

// The builder stays: it is the one of the JupyterLab that builds the
// extension (requirements.txt), not of the one the site runs.
const moved = (name) => /^@jupyterl(ab|ite)\//.test(name) && name !== '@jupyterlab/builder';
for (const section of ['dependencies', 'devDependencies']) {
  for (const name of Object.keys(manifest[section] ?? {})) {
    if (!moved(name)) continue;
    const version = await newest(name);
    console.log(`${name}: ${manifest[section][name]} -> ${version}`);
    manifest[section][name] = version;
  }
}
fs.writeFileSync(file, JSON.stringify(manifest, null, 2) + '\n');
fs.rmSync(path.join(extension, 'package-lock.json'), { force: true });
fs.rmSync(path.join(extension, 'node_modules'), { recursive: true, force: true });

const install = process.platform === 'win32'
  ? spawnSync('npm install --no-audit --no-fund', { cwd: extension, stdio: 'inherit', shell: true })
  : spawnSync('npm', ['install', '--no-audit', '--no-fund'], { cwd: extension, stdio: 'inherit' });
process.exit(install.status ?? 1);
