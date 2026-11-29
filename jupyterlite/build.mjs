// Builds the notebook kernel's package (ADR-073), and with --out a site from
// it: the kernel extension, the wheel with the runtime of a publish of the
// demo in it, and then `jupyter lite build` with the wheel installed, whose
// addon puts the runtime and the isolation in the site.
//
//   node jupyterlite/build.mjs --runtime <publish wwwroot> [--wheel <dir>]
//        [--out <dir> [--with-demo | --standalone]] [--post <n>]
//
// Needs Node, and a Python with the packages of requirements.txt, found as
// `python` or named in the PYTHON environment variable. With --out the wheel
// is installed into that Python. Its tools are run as modules of it:
// `jupyter <tool>` runs the tool that is first on the path, which can be
// another Python's. Nothing of the .NET solution runs this, and
// nothing here runs .NET: the demo is published apart
// (dotnet publish src/Shumway.Web -c Release).
//
// --wheel       where the wheel goes; jupyterlite/dist when it is not given.
// --out         also builds this repository's site there: the notebook site
//               alone, to be put in a directory jupyter/ of the demo's
//               publish, whose runtime it uses.
// --with-demo   makes <dir> a whole deployment, the demo's publish at its
//               root and the notebook site under jupyter/, which is how the
//               two are served and how they can be tried locally.
// --standalone  makes <dir>/jupyter a site with the runtime inside it and no
//               demo, as the package builds one for anyone.
// --post        the wheel is a post release of this version of Shumway.

import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const NAME = 'jupyterlite-shumway-prolog-kernel';
const here = path.dirname(fileURLToPath(import.meta.url));
const repository = path.resolve(here, '..');
const extension = path.join(here, 'extension');
const site = path.join(here, 'site');
const pythonPackage = path.join(here, 'jupyterlite_shumway_prolog_kernel');
const runtimeScripts = path.join(repository, 'src', 'Shumway.Web', 'wwwroot');

const option = (name) => {
  const at = process.argv.indexOf(name);
  return at < 0 ? null : process.argv[at + 1];
};
const flag = (name) => process.argv.includes(name);
const publish = option('--runtime');
const out = option('--out');
const wheels = path.resolve(option('--wheel') ?? path.join(here, 'dist'));
const post = option('--post');
if (!publish || (flag('--with-demo') && flag('--standalone'))) {
  console.error(`usage: node jupyterlite/build.mjs --runtime <publish wwwroot> [--wheel <dir>] `
    + '[--out <dir> [--with-demo | --standalone]] [--post <n>]');
  process.exit(2);
}
const python = process.env.PYTHON ?? 'python';

function run(command, args, cwd, capture = false) {
  console.log(`> ${command} ${args.join(' ')}`);
  // npm and npx are command files on Windows, which only a shell runs.
  const viaShell = process.platform === 'win32' && /^np[mx]$/.test(command);
  const stdio = capture ? ['inherit', 'pipe', 'inherit'] : 'inherit';
  const done = viaShell
    ? spawnSync([command, ...args].join(' '), { cwd, stdio, shell: true })
    : spawnSync(command, args, { cwd, stdio });
  if (done.status !== 0) {
    console.error(`${command} failed (${done.status ?? done.error})`);
    process.exit(1);
  }
  return capture ? done.stdout.toString().trim() : '';
}

// --- the version: Shumway's ------------------------------------------------
const props = fs.readFileSync(path.join(repository, 'Directory.Build.props'), 'utf8');
const shumway = /<Version>([^<]+)<\/Version>/.exec(props)?.[1];
if (!shumway) throw new Error('Directory.Build.props has no <Version>');
const version = post ? `${shumway}.post${post}` : shumway;

// --- the runtime, from the publish -----------------------------------------
const runtime = path.resolve(publish);
const manifest = path.join(runtime, 'runtime.json');
if (!fs.existsSync(manifest)) throw new Error(`${publish} is not a publish of the demo: it has no runtime.json`);
const said = JSON.parse(fs.readFileSync(manifest, 'utf8'));
if (said.version !== shumway)
  throw new Error(`the publish is of Shumway ${said.version}, and this repository is at ${shumway}`);
// A kernel refuses a runtime of another session API when it starts. A wheel
// with the two apart would be refused by every page.
const kernel = fs.readFileSync(path.join(extension, 'src', 'core', 'runtime.ts'), 'utf8');
const called = Number(/export const SESSION_API = (\d+);/.exec(kernel)?.[1]);
if (said.api !== called)
  throw new Error(`the publish has session API ${said.api}, and the kernel calls session API ${called}`);

const staged = path.join(pythonPackage, 'runtime');
fs.rmSync(staged, { recursive: true, force: true });
// Without the compressed copies of each file: a host compresses on its own.
fs.cpSync(path.join(runtime, '_framework'), path.join(staged, '_framework'),
  { recursive: true, filter: (file) => !/\.(br|gz)$/.test(file) });
fs.copyFileSync(manifest, path.join(staged, 'runtime.json'));
// A publish names the scripts by their contents, all but the worker: they
// are taken from where the demo has them.
for (const file of ['sw.js', 'isolate.js', 'session.js', 'threads.js', 'mirror.js', 'libraries.js'])
  fs.copyFileSync(path.join(runtimeScripts, file), path.join(staged, file));
fs.writeFileSync(path.join(pythonPackage, '_version.py'), `__version__ = "${version}"\n`);
for (const file of ['LICENSE', 'THIRD-PARTY-NOTICES.md'])
  fs.copyFileSync(path.join(repository, file), path.join(here, file));

// --- the extension ---------------------------------------------------------
if (!fs.existsSync(path.join(extension, 'node_modules'))) run('npm', ['ci', '--no-audit', '--no-fund'], extension);
run('npx', ['tsc'], extension);
run(python, ['-m', 'jupyterlab.labextensions', 'build', '.'], extension);
// The built extension says the version too: package.json keeps none.
const built = path.join(extension, 'labextension', 'package.json');
fs.writeFileSync(built, JSON.stringify({ ...JSON.parse(fs.readFileSync(built, 'utf8')), version }, null, 2));

// --- the wheel -------------------------------------------------------------
fs.rmSync(wheels, { recursive: true, force: true });
run(python, ['-m', 'pip', 'wheel', '.', '--no-deps', '--no-build-isolation', '--wheel-dir', wheels,
  '--disable-pip-version-check', '--quiet'], here);
const wheel = fs.readdirSync(wheels).filter((name) => name.endsWith('.whl'));
if (wheel.length !== 1) throw new Error(`expected one wheel in ${wheels}, found ${wheel.join(', ') || 'none'}`);
const wheelFile = path.join(wheels, wheel[0]);
console.log(`wheel: ${wheelFile} (${(fs.statSync(wheelFile).size / 1e6).toFixed(1)} MB)`);
if (!out) process.exit(0);

// --- the site, from the wheel ------------------------------------------------
run(python, ['-m', 'pip', 'install', '--force-reinstall', '--no-deps', '--disable-pip-version-check', '--quiet',
  wheelFile], here);
const installed = path.join(
  run(python, ['-c', "import sysconfig; print(sysconfig.get_path('data'))"], here, true),
  'share', 'jupyter', 'labextensions', NAME);
const deployment = path.resolve(out);
const whole = flag('--with-demo') || flag('--standalone');
const notebooks = whole ? path.join(deployment, 'jupyter') : deployment;
fs.rmSync(deployment, { recursive: true, force: true });
if (flag('--with-demo')) fs.cpSync(runtime, deployment, { recursive: true });
// Without the task database a rebuild into a new directory copies nothing.
fs.rmSync(path.join(site, '.jupyterlite.doit.db'), { force: true });
const how = ['--lite-dir', '.', '--output-dir', notebooks,
  // Of the extensions the environment has installed, only the wheel's.
  '--ignore-sys-prefix', `--LiteBuildConfig.federated_extensions=${installed}`,
  // The site's settings name the demo's runtime, one directory up.
  ...(flag('--standalone') ? ['--shumway-runtime-url', 'shumway/'] : [])];
run(python, ['-m', 'jupyterlite_core', 'build', ...how], site);
console.log(`notebook site in ${notebooks}`);
