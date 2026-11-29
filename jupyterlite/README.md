# Notebooks

Jupyter notebooks for Prolog that run in the browser: a JupyterLite site
whose kernel runs on the WebShumway runtime. The design is in
[`docs/design/jupyterlite-architecture.md`](../docs/design/jupyterlite-architecture.md).

This directory is built apart from the solution. `dotnet build`, `dotnet
test` and the local gate do not touch it, and a clone that wants the engine
needs none of what is below (ADR-073). A test of the solution fails if a
project comes to depend on this directory.

## What is here

| Directory | Contents |
|---|---|
| `extension/` | The JupyterLab extension. `src/core` is the kernel and names no language; `src/prolog` is what makes it the Prolog one. |
| `jupyterlite_shumway_prolog_kernel/` | The Python package: the addon that puts the runtime and the isolation in a site `jupyter lite build` makes, and the schema of the kernel's settings. |
| `pyproject.toml` | The wheel, `jupyterlite-shumway-prolog-kernel`: the extension, the runtime and the addon. |
| `PACKAGE.md` | What the package says of itself where it is published: how to build a site with it. |
| `next.mjs` | Points the extension at the newest JupyterLite, for the check that runs each week. |
| `site/` | This repository's own site: its configuration and the example notebooks. |
| `tests/` | Checks of a built site in headless browsers. |
| `build.mjs` | Builds the extension, the wheel and, from the wheel, the site. |

The kernel does not hold the engine. It asks the demo's wasm app for a
session and sends it request lines; the server that answers them is
`src/Shumway.Jupyter`. The runtime's JavaScript (`sw.js`, `isolate.js`,
`session.js`, `threads.js`, `mirror.js`, `libraries.js`) stays in
`src/Shumway.Web/wwwroot`, and the build copies it into the wheel.

## Building

Needs Node 20 or later and Python 3.10 or later.

```bash
python -m pip install -r jupyterlite/requirements.txt

# The demo, whose runtime the notebooks run on.
dotnet publish src/Shumway.Web -c Release

# The wheel, and from it the demo at the root and the notebook site under
# jupyter/, as they are served.
node jupyterlite/build.mjs \
  --runtime src/Shumway.Web/bin/Release/net10.0/publish/wwwroot \
  --out <dir> --with-demo
```

`build.mjs` builds the extension, puts the runtime of that publish in the
Python package and builds the wheel, in `jupyterlite/dist` or where `--wheel`
says. The wheel's version is Shumway's. With `--out` it installs the wheel
into the Python it runs and builds this repository's site with
`jupyter lite build`, where the wheel's addon does the rest:

| | What `<dir>` is |
|---|---|
| `--out <dir> --with-demo` | a whole deployment: the demo's publish at the root, and the notebook site under `jupyter/` |
| `--out <dir>` | the notebook site alone, to be put in a directory `jupyter/` of a demo's publish. It uses the demo's runtime and service worker, and does not work without the demo beside it |
| `--out <dir> --standalone` | under `jupyter/`, a site with the runtime inside it and a service worker of its own, with no demo: what the wheel builds for anyone |

`PYTHON` names the Python to use when it is not `python`.

## The package

A site of one's own needs the wheel and nothing of this repository:

```bash
python -m pip install jupyterlite-core jupyter-server <the wheel>
jupyter lite build
```

`jupyter-server` is what lets `jupyter lite build` take the notebooks and
files a site has in `files/`. The addon copies the runtime into the site's
`shumway/`, puts the service worker at the site's root and the isolation
script at the top of each page, and disables JupyterLite's own service
worker: a page has one service worker in charge, and the one that isolates
it has to be that one. Its options:

| Option | Meaning |
|---|---|
| `--shumway-runtime-url <url>` | the site carries no runtime: it uses one already published on the same origin, at this address from the site's root, and that runtime's service worker. The site has to be the directory `jupyter/` of that runtime's site. Setting `runtimeUrl` in the site's `jupyter-lite.json` does the same, and is what this repository's site does |
| `--shumway-isolation headers` | for a host that sends `Cross-Origin-Opener-Policy` and `Cross-Origin-Embedder-Policy`: no service worker of the site's, no script in the pages, and JupyterLite's own service worker is left on |

`jupyter lite check` checks the settings against their schema, and that the
site has the runtime, the isolation script in each page and JupyterLite's
service worker disabled.

## Trying it

Any static server will do. The pages need no headers from it: the demo's
service worker isolates them, and the first visit reloads once for that.

```bash
npx http-server <dir> -p 8080
# then open http://localhost:8080/jupyter/lab/index.html
```

## Checking it

```bash
cd jupyterlite/tests
npm ci
npx playwright install chromium firefox webkit
node kernel.mjs <dir> chromium      # or firefox, or webkit
```

`kernel.mjs` opens a notebook in a JupyterLab page of the deployment and
runs cells through the kernel: answers, errors, tables, `jupyter:display/2`,
`read/1`, an interrupted query, files both ways, two notebooks at once, and
the cells of the feature table
([`jupyterlite-features.yaml`](../docs/design/jupyterlite-features.yaml)).
It opens a notebook saved by another Prolog kernel, uses a collection of
libraries stored while the notebook is open, imports others with
`jupyter:import_library/1` (from the notebook's files, and from a second
local server that does or does not allow CORS), and runs each example
notebook from top to bottom: `graphs.ipynb` draws graphs, and the drawer's
script is fetched only then; `plots.ipynb` draws each kind of plot, and an
option a plot does not draw is named below it.
`limit.mjs` serves the site set to hold one kernel and checks that a second
is refused with a message that says how to free a place. `stall.mjs` serves
it with short waits: a long query ends while the runtime answers, and with
a timeout of 0, which nothing ends in, the cells say to reload the page,
for a runtime that stops answering and for one that does not start. It
checks the same notice in the demo's page, whose `stops` hook shortens the
waits. It also serves a `runtime.json` with another session API number, and
checks that each cell says which number the runtime has and which the
kernel calls.
`fresh.mjs` serves the site as a host that lets a browser keep a file for
ten minutes, and checks that a file whose name stays the same across
publishes is asked of the server each time all the same, and that one named
by its contents is asked once: a browser that was there before takes a site
published again, all of it.
`answers.mjs` presses the buttons under an answer (Answers, below): Next,
5, All and Stop, an All over a query with solutions without end that Stop
ends, a cell run again, the key, and a restart.
`mirror.mjs`, `threads.mjs` and `worker.mjs` need neither. `mirror.mjs` checks that the
push after a cell uses the listing of the engine's files that the cell's
call took, and lists them again when a pull or another push touched them
since, so that an older listing deletes nothing from the contents.
`threads.mjs`, on shared memory and stand-ins for the runtime's thread
workers, checks that a call still out wakes the threads that lost their
wait, and no other.
`worker.mjs` runs the service worker with stand-ins for a browser and checks
the isolation headers it gives a response, by path and by browser: for the
demo with the notebook site under it, and for a notebook site with the
worker at its own root.
`both.mjs` is for a site built from the wheel with JupyterLite's Python
kernel beside this one. Each kernel answers a cell, reads and writes the
site's files, reads what the other wrote and asks for input, with a notebook
of each open at once, and the page has one service worker: the site's. With
`--headers` the server sends the isolation headers, for a site built with
`--shumway-isolation headers`, and the one service worker is JupyterLite's.
The Python kernel takes its runtime from a CDN, so this check needs the
network.

A step of `kernel.mjs` that does not end in time (a cell has 90 s) ends the
run, which says what the page did last and whether the page, its contents,
its storage and a new kernel still answer. With `NOTEBOOK_CHECK_OUTPUT` set
to a directory, a screenshot and the page's console go there too; CI keeps
them when the job fails.

CI runs `mirror.mjs`, `threads.mjs` and `worker.mjs` once, and `kernel.mjs`, `limit.mjs`,
`stall.mjs`, `answers.mjs` and `fresh.mjs` in Chromium, Firefox and WebKit
(`.github/workflows/notebooks.yml`). It runs them on a pull request or a
push to `main` that changes `jupyterlite/` or the engine: the answers a
notebook shows come from the engine.

Once a week CI builds the wheel and the site against the newest JupyterLite
and JupyterLab, pre-releases included, and runs `kernel.mjs` in Chromium
(`.github/workflows/notebooks-next.yml`). `next.mjs` moves the extension's
dependencies for it. JupyterLite moves its API between minor versions, and
the wheel says which ones it is built for.

CI also builds a site as anyone would: in an environment with the wheel,
what `tests/package-site.txt` lists and nothing else of this repository. It
is this repository's site with the runtime inside it. `kernel.mjs` and
`both.mjs` run on it in the three browsers. Each run keeps the wheel as an
artifact.

## Libraries

The collections of libraries the demo imports (its **Libraries…** dialog) are
the notebooks' too (ADR-070, O3): the browser keeps them in one place, the
page restores them when it starts, and before each cell it brings in those
another tab stored since. A library a cell compiles because it uses it is
kept there as well.

A notebook imports one itself with `jupyter:import_library(Spec)`:

| Spec | What comes in |
|---|---|
| `scryer`, `swi`, `trealla` | the library of that system, from the GitHub directory the demo suggests |
| `Dialect:Location` | what Location holds, loaded under Dialect |
| `Location` | what Location holds, with no dialect (or the suggested one's, for its address) |

A location is the URL of a GitHub directory, of a Prolog file or of a `.zip`
or `.tar.gz` archive, or such a file of the notebook's. The collection is
named after it, and keeps where it came from: importing it again from there
does nothing, so a notebook's first cell can do it, and the same name from
elsewhere is refused.

## Answers

An answer ends as a top level's does: with ` ;` when its query left choice
points and can give another solution, and with a full stop when it cannot.
A query that fails answers `false.`

The server says which is which (ADR-074): a solution that left choice
points carries the number of its query, `alive`, and every result lists the
queries alive, oldest first. Its methods `more` and `stop` ask the latest
query for several solutions and end a query by cutting its choice points.
A cell that is `retry.` gives the next solution of the latest query, as in
the reference.

Under the answer of a query alive the page draws a top level's choices
(`extension/src/answers.ts`): **Next**, **5** (on to the next multiple of
five solutions), **All** and **Stop**. The solutions asked for are added to
the outputs of the cell the answer is in, so they are saved with the
notebook. What the buttons do:

- The page asks through an execute request with no code and no history,
  which names the query under `shumway.queries` in its `user_expressions`;
  the kernel sends the server `more` or `stop`, and shows the solutions as
  it shows a cell's.
- **All** asks five solutions a request until the query has no more. Stop
  is looked at between two requests, so it never cuts a solution half way:
  the session goes on with all it had. A solution that does not come is
  ended by an interrupt, which restarts the session.
- Only the latest query alive can be asked, since a solution of an older
  one is found by undoing the later ones: the buttons of an older query are
  disabled until the later ones end.
- A cell run again ends the query its run before left alive.
- The buttons are under the latest solution of the query that the page
  draws. An output area stops drawing after some tens of outputs, and Stop
  has to stay where it can be pressed.
- An answer of a session that ended has no buttons: the kernel and the
  page share which queries are alive (`extension/src/core/queries.ts`), and
  an answer names the session that gave it.

A button leaves the cell below the answer's as the active one, a new cell
when there was none, and gives the keys back to the notebook: what running
a cell does. `;` in command mode asks the next solution of the latest query
alive, whichever cell is the active one, since after a run or a button it
is the one below.

## Graphs

`show_term/1`, `%%tree`, `jupyter:print_transition_graph/3,4` and
`show_graph/2` answer with a graph in DOT, the text the reference's server
writes. The kernel draws it (`extension/src/core/graph.ts`): it reads the
part of DOT the servers write, lays it out with dagre and writes SVG, black
on white as Graphviz draws. A tree keeps the order of each node's edges,
with no edge across another, and an edge from a node to itself is a loop
beside the node. The output keeps the DOT beside the SVG
(`text/vnd.graphviz`), so another drawer can take over from it (ADR-072).
The drawer is a script of its own, fetched the first time a notebook draws.

## Plots

`show_data/1` and `%%data` answer with the `Key-Value` pairs of `Data`
(or `_Data`) as a JSON object, as the reference's server does: `type` names
a matplotlib function and the other keys are its options. The kernel turns
them into a Vega-Lite specification (`extension/src/core/data.ts`), and
JupyterLab's own renderer draws it (ADR-072, second amendment). It draws
plot, scatter, step, stem, ecdf, bar, barh, hist, pie, stackplot,
errorbar, boxplot, eventplot, loglog, semilogx and semilogy; an option it
does not draw is named below the plot. `plots.ipynb` has one of each.

## Where it is published

The demo's workflow (`.github/workflows/webshumway.yml`) builds this site
without `--with-demo` and publishes it in the demo's `jupyter/`:
[gusbro.github.io/Shumway/jupyter/](https://gusbro.github.io/Shumway/jupyter/).
The build is cached by the contents of this directory and of the runtime
scripts it copies, so a push that changes only the engine
republishes the demo with the cached site.

## Releasing

`.github/workflows/notebook-kernel-release.yml` publishes the wheel. It is
run by hand, from the commit to release, and asks two things:

| Input | Meaning |
|---|---|
| `index` | `testpypi` or `pypi` |
| `post` | empty for the version of Shumway itself, `0.9.4`. A number makes a post release, `0.9.4.post1`: a fix of the kernel with the same engine |

It builds the wheel, builds a site from it in a clean environment and runs
`kernel.mjs` and `both.mjs` on that site in Chromium. Then it uploads the
wheel, installs the package from the index and checks a site built from
that. An index takes a version once: a second run needs another `post`.

Run it from a commit whose `Notebooks` run passed, which is the one that
checks the three browsers. To TestPyPI first, and to PyPI when that run is
green.

The upload uses the index's trusted publishing, with no token kept in the
repository. Each index is told once who may publish the project, in the
project's publishing settings, or as a pending publisher before its first
upload:

| | |
|---|---|
| Project | `jupyterlite-shumway-prolog-kernel` |
| Owner and repository | this repository's |
| Workflow | `notebook-kernel-release.yml` |
| Environment | `testpypi` on TestPyPI, `pypi` on PyPI |

The two environments are made in the repository's settings. A rule on
`pypi` that asks for an approval makes each upload to PyPI wait for one.

## Configuration

The kernel's settings are in `site/jupyter-lite.json`, under
`litePluginSettings` and the kernel plugin's id:

```json
"litePluginSettings": {
  "jupyterlite-shumway-prolog-kernel:kernel": {
    "runtimeUrl": "../"
  }
}
```

| Setting | Meaning | Default |
|---|---|---|
| `runtimeUrl` | the directory with `runtime.json` and `_framework`, from the site's root. This site sets `../`: the demo's | `shumway/` |
| `sessionLimit` | how many kernels a page may hold | the runtime's, 10 |
| `runtimePatience` | seconds a step waits for the runtime before asking it a trivial call | 10 |
| `runtimeTimeout` | seconds that call has to answer, or the runtime is taken for stopped | 30 |
| `runtimeStartTimeout` | seconds the runtime has to download and boot | 180 |

`jupyterlite_shumway_prolog_kernel/schema/kernel.v0.schema.json` is their
schema.

A runtime that stops answering, or does not start in time, is one only a
reload starts again: the cell that was waiting, and every cell after it in
the page, says so. A cell's query may take as long as it needs, since the
trivial call answers while it runs.

The runtime stops answering in WebKit and in Safari, on macOS and iOS,
because of .NET's threads: one of them now and then loses the wait on
which it is told of a message, and the call it was to answer does not come
back. A threaded .NET app with an empty export, and nothing of Shumway in
it, does it too. So a call into the runtime still out after 2 s wakes its
threads (`src/Shumway.Web/wwwroot/threads.js`), and again after 4 s, 8 s
and so on: a thread that lost its wait is told to look at its messages,
and the call comes back. The runtime's boot is watched the same way. In Safari on macOS, with it, every run of 5,000
cells in a row came back (5 of 5). Without it, 4 runs of 10 did, and the
others stopped after 52 to 1,474 cells. A cell makes one call into the
runtime, and every call answers a turn later, which makes a thread lose
its wait less often: about 3 times in such a run, against about 11 with
the four calls a cell made before.

`site/overrides.json` holds the JupyterLab settings the site starts with.
It turns on `autoStartDefaultKernel`, so that a notebook saved by another
Prolog kernel opens with this one and nothing asks which. JupyterLab
matches a kernel by name, then by language, and it compares the
notebook's `language_info.name`, `Prolog`, with the kernel's language,
`prolog`.
