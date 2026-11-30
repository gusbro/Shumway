# The notebook kernel as a package: plan

A plan to publish the Prolog kernel of the notebooks as a package anyone can
install into a JupyterLite site. Section 10 says which of its steps are
done.

**State (2026-11-29).** The Prolog variant is complete and published as one
site, [gusbro.github.io/Shumway/jupyter](https://gusbro.github.io/Shumway/jupyter/),
built from this repository by `jupyterlite/build.mjs`. ADR-073 says nothing
is published to npm or PyPI in that phase. This plan is the next one.

The plan covers the Prolog kernel alone. It needs no decision and no change
from anyone outside this repository. Section 9 says what it leaves ready for
Hercutalk web (`jupyterlite-hercutalk-web.md`) and what it does not decide.

## 1. What published means

- `pip install jupyterlite-core <our package>` and `jupyter lite build` give
  a site with the kernel **Prolog (Shumway)**, with no file of this
  repository and no build script.
- The site works on a static host that sends no headers, such as GitHub
  Pages, and on one that sends them.
- The package is on PyPI, built and uploaded by a workflow from a tag.
- The site we publish is built from the same package.

JupyterLite's documentation has no list a third party's kernel is added to.
It lists the kernels its own team maintains, and points to a discussion of
its repository for the others (jupyterlite/jupyterlite, discussion 968). A
kernel is announced there once it is on PyPI.

## 2. What a site needs today that a package has to bring

A kernel of JupyterLite is usually a JupyterLab extension and nothing else:
the wheels of the JavaScript and p5 kernels are 20 to 35 KB and have no
build step. This kernel needs four more things, and `build.mjs` does them
by hand for our site:

| What | Today | In a package |
|---|---|---|
| The runtime: `_framework`, `runtime.json` | the demo's, one directory up from the site | inside the wheel, copied into the site |
| The runtime's JavaScript: `session.js`, `threads.js`, `mirror.js`, `libraries.js` | copied from `src/Shumway.Web/wwwroot` | the same files, taken from the demo's publish |
| Isolation: `sw.js` and `isolate.js` | the demo's worker, and a `<script>` written into every page | a worker at the site's root (section 5) |
| JupyterLite's own service worker | disabled in `jupyter-lite.json` | disabled by the package, unless the host sends the headers |

JupyterLite's way to do such steps is an addon: a Python class of the
package that runs inside `jupyter lite build`. It can write any file into
the site and change `jupyter-lite.json`. The Pyodide and Xeus kernels each
have one.

## 3. Measured

The demo as published on 2026-11-26, read from
`src/Shumway.Web/bin/Release/net10.0/publish/wwwroot`:

| | Size |
|---|---|
| The whole publish | 66.8 MB |
| `_framework`, with the `.br` and `.gz` copies of each file | 65.2 MB |
| What a notebook site needs: `_framework` without those copies, `runtime.json`, `sw.js` and the five scripts | 46.3 MB, 48 files |
| The same in a wheel (a zip, deflate) | 11.0 MB |

PyPI takes files up to 100 MB and projects up to 10 GB. For comparison, the
wheel of `jupyterlite-core` is 15.9 MB and that of the Xeus kernel 8.0 MB.

The Pyodide kernel does not carry its runtime: the page loads it from a CDN,
and an option of its addon puts a copy in the site. That is not open to us.
The runtime's threads are workers, and a worker's script has to come from
the site's own origin.

## 4. The package

One wheel, `jupyterlite-shumway-prolog-kernel`:

| Part | Where in the wheel | What it is |
|---|---|---|
| The extension | `share/jupyter/labextensions/jupyterlite-shumway-prolog-kernel/` | the kernel core and the Prolog variant, as today |
| The runtime | data of the Python package | the 48 files of section 3 |
| The addon | the Python package, registered under `jupyterlite.addon.v0` | what `build.mjs` does today |

**One wheel, not two.** A package for the runtime and another for the kernel
would let a fix of the kernel ship without uploading 11 MB again. It would
also make two versions that have to match, and the kernel calls the
runtime's session API directly. At 11 MB the second package is not worth it.

**What the addon does** in `post_build`:

1. Copies the runtime into `<site>/shumway/`.
2. Puts the worker at the site's root and the isolation script at the top
   of every page (section 5).
3. Adds JupyterLite's service worker to `disabledExtensions`.
4. Writes the kernel's settings (section 6) where the site did not set
   them.

And in `check`: the runtime is there, and it is the one the extension was
built with.

**Two layouts.** The addon takes an option that names a runtime already
published on the same origin. It then copies no runtime and no worker, and
writes that address in the settings.

| Layout | Used by | Runtime | Worker |
|---|---|---|---|
| Inside the site (default) | anyone's site | `<site>/shumway/_framework` | `<site>/` |
| Beside the site (`--shumway-runtime-url ../`) | our deployment | the demo's | the demo's |

Our deployment keeps one download of the runtime for the demo and the
notebooks, as ADR-073 decided, and is still built by the package.

**`build.mjs` goes away**, or stays as a few lines for development: build
the extension, install the package in place, run `jupyter lite build`.

**The rule of ADR-073 holds.** `dotnet build`, `dotnet test`, the gate and
the three .NET lanes still need the .NET SDK and nothing else. Building the
wheel needs the SDK with `wasm-tools`, Node and Python, in that order: the
demo's publish, the extension, the wheel.

## 5. Isolation in a site that is not ours

The page has to be cross-origin isolated. Three cases:

| The host | What happens |
|---|---|
| Sends COOP and COEP | the page is isolated from the start. No worker is registered and nothing reloads. JupyterLite's service worker can stay on |
| Sends no headers | our worker adds them, and the first visit reloads once, as in the demo |
| Has another service worker at the same scope | to be measured (section 8) |

In a site with the runtime inside it, the worker is at the site's root and
`_framework` is under it, so the worker answers for the threads' scripts.
ADR-069 found that a worker that does not hold `_framework` in its scope
does not work, and that is the case this layout avoids.

**Other kernels in the same site.** JupyterLite's service worker gives
kernels that run in a Web Worker their files and their input. Since
JupyterLite 0.4 a kernel uses shared memory for both when the page is
isolated, and the service worker only when it is not. So with our worker in
charge the page is isolated, and a Python kernel beside ours should need
nothing from JupyterLite's worker. This is read from the documentation and
has to be measured.

**What changes in `sw.js`.** It knows the notebook site as `jupyter/` under
its own directory. It takes the directory of the notebooks as a parameter,
so the same file serves the demo with the notebooks under it and a site
that is all notebooks.

It also takes JupyterLite's own files as named by their contents. It kept
a file whose name has a fingerprint of eight characters or more, and asked
the server for every other one in each load. JupyterLite's 287 scripts
carry seven hex digits, so each load asked the server whether each of them
had changed. A fingerprint of seven hex digits now counts when it has a
digit in it, which a word in a name that stays has not (section 8).

**The script in every page.** The addon writes
`<script src="../shumway/isolate.js">` at the top of each page, as
`build.mjs` does, so the reload of a first visit comes as early as it can.
The page has started JupyterLab by then all the same (section 8).
Registering the worker from the extension would change no page, and a
first visit is 1 to 3 s slower with it (section 8, M4).

## 6. Names that cannot change after the first release

A site's configuration, a notebook's file and a user's settings keep these.

| Name | Before this work | Since step 3, or proposed |
|---|---|---|
| PyPI package | none | `jupyterlite-shumway-prolog-kernel`: the language and whose kernel it is, as the kernelspec says them |
| Extension (npm name) | `@shumway/jupyterlite-kernel`, private | `jupyterlite-shumway-prolog-kernel`, the PyPI name, with no scope |
| Plugin ids | `@shumway/jupyterlite-kernel:prolog`, `:prolog-language`, `:answers` | `jupyterlite-shumway-prolog-kernel:kernel`, `:language`, `:answers`. The kernel plugin registers every variant |
| Kernelspec | `shumway_prolog`, **Prolog (Shumway)** | as it is (ADR-066 D11) |
| Site options | `shumwayRuntimeUrl`, `shumwaySessionLimit`, `shumwayRuntimePatience`, `shumwayRuntimeTimeout`, `shumwayRuntimeStartTimeout`, loose in `jupyter-config-data` | under `litePluginSettings`, keyed by the kernel plugin's id, as the Pyodide kernel has its own. A schema says what each is |
| Output types in a saved notebook | `application/vnd.shumway.answer+json`, `text/vnd.graphviz`, Vega-Lite | as they are |
| Expression of the answer buttons | `shumway.queries` | as it is |
| Cache and storage names | `webshumway-` caches, the libraries in OPFS | as they are, shared with the demo on the same origin |

Checked on 2026-11-29: `jupyterlite-shumway-prolog-kernel` is free on PyPI,
on TestPyPI and on npm. `jupyterlite-prolog-kernel` is free too, and was
not taken: PyPI has a `prolog-kernel`, a desktop kernel of another project,
and several `jupyterlite-X` packages are the web edition of a package `X`. Nothing is published under the `@shumway` scope of
npm, and whether the scope itself is taken can only be seen by asking npm
for it from an account. A name with no scope does not depend on that. A
name on PyPI is held by the first upload, not before.

## 7. Versions

| Between | Rule |
|---|---|
| The package and Shumway | the package has the version of the Shumway whose runtime it carries, read from `Directory.Build.props`. A fix of the kernel alone is a post release, `0.9.4.post1` |
| The extension and the runtime | `runtime.json` gains the version and the number of the session API. The kernel refuses a runtime of another number, and says which it found. In a wheel they always match; with the runtime beside the site they may not |
| The package and JupyterLite | `jupyterlite-core>=0.8.7,<0.9`, as the Pyodide kernel declares. Each minor version of JupyterLite is a release of ours |
| The kernel and a server | the `protocol` method, as today |

`package.json` says `0.1.0` and is private. Its version is written from
`Directory.Build.props` when the wheel is built, so the version stays in one
place.

A scheduled lane builds against the newest JupyterLite, pre-releases
included, and runs the checks. JupyterLite moves its API between minor
versions, and 0.9 is in beta.

## 8. To measure before the design is fixed

Each can change sections 4 and 5. None needs a package: a site put together
by hand is enough.

| Id | Question | Changes |
|---|---|---|
| M1 | A site built by `jupyter lite build` with the runtime inside it and the worker at its root, served with no headers: does a notebook run in Chromium, Firefox and WebKit, under a path prefix as Pages serves it | whether the default layout works at all. On 2026-11-16 such a site isolated the page and drew JupyterLab in the three; the runtime was not started in it |
| M2 | The same site with the Pyodide kernel installed: does a Python notebook run, read a file and take input, with JupyterLite's worker disabled. And a Prolog and a Python notebook open at once | whether the package can disable JupyterLite's worker by default |
| M3 | A host that sends the headers, with JupyterLite's worker on | whether our worker stays out of the way there |
| M4 | The first visit with the worker registered by the extension, against the script in every page | whether the addon changes the pages |
| M5 | The wheel: its size with the extension in it, the time to build it, and a build of a site from it in a clean environment on Windows, Linux and macOS | section 3 is an estimate from a zip |
| M6 | The extension built against JupyterLite 0.9 beta | how soon the second release comes |

**M1 to M3, measured on 2026-11-29.** Sites made by hand from a build of
`main` at 57c94e17, JupyterLite 0.8.7, the Python kernel at 0.8.7. Each site
is a directory `jupyter/` with nothing beside it, served by a local server.

| | Chromium | Firefox | WebKit |
|---|---|---|---|
| M1. The runtime inside the site, our worker at its root, no headers: `kernel.mjs` | 80 of 80 | 80 of 80 | 76 of 76 |
| M2. The same with the Python kernel installed, JupyterLite's worker disabled | 10 of 10 | 10 of 10 | 10 of 10 |
| M3. The two kernels on a host that sends the headers, no worker of ours, JupyterLite's worker on | 10 of 10 | 10 of 10 | 10 of 10 |

- **M1.** The counts are those of the deployment we publish, built from the
  same commit. The one change to a file was the line of `sw.js` that names
  the notebooks' directory.
- **M2 and M3 check** that each kernel answers a cell, that Python reads a
  file of the site and writes one, that each kernel reads a file the other
  wrote, and that each asks for input and gets it, with a notebook of each
  open at once. In M2 the page's only service worker is ours. In M3 it is
  JupyterLite's.
- **So the package disables JupyterLite's worker by default**, and leaves it
  on with the option for a host that sends the headers.
- `jupyter lite build` refuses a site with files of its own unless
  `jupyter-server` is installed. The package's README says so.

**M6, measured on 2026-11-29.** The extension built against JupyterLite
0.9.0-beta.2 and JupyterLab 4.7.0-beta.2, in a site built by
`jupyterlite-core` 0.9.0b2 with the runtime inside it. The versions in
`package.json` were the only change: the sources compile as they are.
`kernel.mjs` gives 80 of 80 in Chromium and in Firefox and 76 of 76 in
WebKit, as on 0.8.7.

**M4, measured on 2026-11-29.** A first visit to the site of M1, from a
local server, so with no time on the network. Seconds until the page is
isolated and JupyterLab is drawn, and until a cell of a notebook answers:
the medians of two rounds of five visits.

| The worker is registered | Chromium | Firefox | WebKit |
|---|---|---|---|
| By the script at the top of the page: drawn | 1.4 and 2.5 | 4.3 and 4.0 | 4.3 and 3.8 |
| When JupyterLab has started: drawn | 3.3 and 3.3 | 7.0 and 7.2 | 6.9 and 6.9 |
| By the script at the top of the page: a cell answered | 5.6 and 7.4 | 11.0 and 11.8 | 14.7 and 14.6 |
| When JupyterLab has started: a cell answered | 8.8 and 9.0 | 12.8 and 14.6 | 17.9 and 17.4 |

The addon writes the script in every page.

**M5, measured on 2026-11-29.** The wheel of Shumway 0.9.4, built on
Windows, is 11.5 MB: 47.3 MB of runtime in 44 files, 0.1 MB of extension,
and the addon. Sites built from it, each checked in Chromium, Firefox and
WebKit:

| Site | Built with | `kernel.mjs` | `both.mjs` |
|---|---|---|---|
| The deployment: the demo, and the notebook site beside it | `build.mjs --with-demo` | 80, 80 and 76 | |
| The runtime inside the site | `build.mjs --standalone` | 80, 80 and 76 | |
| This repository's site, in an environment with the wheel and the Python kernel and nothing else | `jupyter lite build --shumway-runtime-url shumway/` | 80, 80 and 76 | 11, 11 and 11 |
| A site with no settings but the one the checks need, the same environment | `jupyter lite build` | | 11, 11 and 11 |
| The same, for a host that sends the headers | `jupyter lite build --shumway-isolation headers` | | 11, 11 and 11 |

- **A site with no settings of its own** has the kernel, and its default
  kernel is still JupyterLite's `python`. `kernel.mjs` passes on it but for
  the two checks of what this repository's site sets: `defaultKernelName`,
  and `autoStartDefaultKernel` in `overrides.json`. The package's README
  says how to set them.
- **`jupyter lite check` on Windows** fails in a check of JupyterLite's own:
  it writes the address an extension is loaded from with a backslash, which
  its schema refuses. The addon's own check passes. On Linux the whole
  check passes.
- **`jupyter lite` runs the `jupyter-lite` that is first on the path**, also
  when it is started as `python -m jupyter` with the Python of another
  environment. The first run of `Notebooks` on this branch built the
  package's site with the environment that had built the wheel, which has
  no Python kernel, and `both.mjs` failed on that site in the three
  browsers. The workflows now activate the environment the site is built
  in and check that the site has the Python kernel, and `build.mjs` runs
  its tools as modules of the Python it is given.
- **A first visit loads the page twice**, and the first load starts
  JupyterLab: it asks the server for 0.7 to 6 MB, by the browser and the
  run, before the reload that isolates the page. The reload cuts what is
  still on its way, and WebKit on Linux reports that as an error of the
  page: `ChunkLoadError: Loading chunk 5531 failed.`, the chunk being
  JupyterLab's core. `kernel.mjs` lists an error of a load the page
  replaced apart from those of the page it runs on, and that is where the
  run of `Notebooks` on this branch has it.
- **What a page asks the server for**, measured on 2026-11-29 on a server
  that answers as GitHub Pages does (ten minutes of `max-age`, an `ETag`,
  "not modified"), with the worker before and after it took JupyterLite's
  files as named by their contents:

  | | Before | After |
  |---|---|---|
  | A later visit, Chromium | 82 requests, all "not modified" | 26 |
  | A later visit, Firefox | 83 requests, all "not modified" | 27 |
  | A later visit, WebKit | 84 requests, 6.4 MB sent again | 28 requests, 1.1 MB |
  | The reload of a first visit, Chromium | 120 requests | 71 |

  The WebKit that Playwright runs sends no request that can be answered
  "not modified". Whether Safari does was not measured.

## 9. Hercutalk web

The Prolog kernel is published without waiting for it. What this plan
leaves ready:

- **The package carries the runtime and the kernel core**, so the Logtalk
  package depends on it and adds a variant.
- **The kernel plugin registers a list of variants.** The list has one
  entry, the Prolog variant, written in the extension as today. Reading
  more entries from the site's settings comes with Hercutalk web, and
  changes no name of section 6.
- **The addon's two layouts** let a Logtalk site carry the runtime or use
  one beside it.
- **The checks take a built site and the notebooks to run**, so another
  repository can run them on its site.

What it does not decide, because it is to be agreed (section 11 of the
Hercutalk plan): variants as data or a Logtalk extension of its own, the
form the Logtalk server ships in, where the Logtalk variant lives, and the
names on that side. If the answer is an extension of its own, the core is
published to npm then, and `private` comes off `package.json`.

What Hercutalk web needs and this plan does not build: a session that loads
a server the site gives, the file of `print_and_save_table`, the widgets'
callback, and the toolchain as a download.

## 10. Steps

Each step is a pull request to the branch of this work, or to `main` when
it stands alone.

| # | Step | Done when |
|---|---|---|
| 1 | The measurements of section 8 | the results are in section 8 |
| 2 | `sw.js` takes the notebooks' directory as a parameter. `runtime.json` gains the version and the API number, and the kernel checks them | the demo and the notebook site pass as today |
| 3 | The extension: the plugin ids, the settings under `litePluginSettings` with their schema, the list of variants | the checks pass with the new names |
| 4 | The Python package and its addon, with the two layouts. `build.mjs` reduced or removed | a site built from the wheel in a clean environment passes `kernel.mjs` in the three browsers |
| 5 | Our deployment built from the package | `webshumway.yml` and `notebooks.yml` use it; the published site is the same |
| 6 | CI: the wheel as an artifact of every run, the site with a Python kernel beside ours, the scheduled lane against the newest JupyterLite | green |
| 7 | What a user of the package reads: the README PyPI shows, a section of `docs/guide/jupyter.md` on a site of one's own, the licence and the third-party notices in the wheel | reviewed |
| 8 | The release workflow, run by hand from the commit to release: build, check, upload, and check what the index serves. First to TestPyPI | a site built from TestPyPI passes |
| 9 | The first release on PyPI, and its announcement | published |

Steps 2 and 3 change nothing a visitor sees and can go to `main` early.

**State (2026-11-29).** Steps 1 to 7 are done, in this branch. The guide
installs the wheel from a file: with step 9 it names the package on PyPI.
`Notebooks` has run on this branch, by hand. Its first run failed in
`both.mjs` on the package's site, for the reason section 8 gives. With that
fixed every check passes in the three browsers. The workflow of step 8 and
the weekly one are written and have not run: a workflow is run by hand only
once it is on `main`. Step 8's also needs the two indexes told who may
publish the project (`jupyterlite/README.md`, Releasing).

**Uploading.** PyPI's trusted publishing lets a workflow of this repository
upload with no token kept as a secret. The workflow is run by hand and not
by a tag, so a tag is made when one is wanted and publishes nothing by
itself. JupyterLite's own repositories use
Jupyter Releaser, which is built for a repository whose root is the
package. Ours is a directory of a larger one, and a workflow of our own is
simpler.

**Left out of the first release**, each on its own later: a static picture
of a graph or a plot for a notebook read on GitHub, the server as a bundle
compiled ahead (it loads from source in about 0.3 s), and the extension on
npm.

**No new ADR.** Nothing here is one of the changes the decision policy asks
an ADR for, and ADR-073's rule holds. Two ADRs of #239 are amended when this
branch and that one meet:

- ADR-073: the kernel is published as a package, built apart from the
  solution.
- ADR-069: the worker can also be at the root of a site that is all
  notebooks, with the runtime inside it. Such a site works without the demo
  beside it.

## 11. Decided (2026-11-29)

| # | Decision |
|---|---|
| 1 | The package is `jupyterlite-shumway-prolog-kernel` on PyPI, and the extension has the same name |
| 2 | One wheel, with the runtime inside |
| 3 | Our deployment is built from the package |
| 4 | The package's version is Shumway's |
| 5 | A release is tagged when one is needed. The package does not wait for another release of Shumway |
| 6 | #239, which holds ADR-066 to ADR-074, is not merged for now. This plan and the code are in one branch, `notebook-kernel-package` |

## Related

ADR-066 (variants and identity), ADR-068 (sessions), ADR-069 (isolation),
ADR-073 (the layout; nothing published in its phase),
`jupyterlite-hercutalk-web.md`, `jupyterlite/README.md`.
