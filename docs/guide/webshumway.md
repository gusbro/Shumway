# WebShumway: Prolog in the browser

WebShumway is the Shumway engine compiled to WebAssembly, with a Prolog top level
around it. The engine, the files and the search all live in the page; there is no
server behind it, and nothing to upload anything to. It is served as static
files, with one requirement that CAN break a deploy: the page must be
cross-origin isolated (the COOP/COEP headers, or the service-worker fallback
when the host cannot set them), described under [Hosting](#hosting).

The source is `src/Shumway.Web/`; the design decisions behind it are
[ADR-042](../architecture/adr/042-webshumway.md).

```bash
dotnet publish src/Shumway.Web -c Release
# the site is src/Shumway.Web/bin/Release/net10.0/publish/wwwroot
powershell -File src/Shumway.Web/WebShumwayServe.ps1    # http://localhost:8080/
```

The engine is compiled ahead of time to WebAssembly, which is what makes
queries fast once the page is up; that publish takes around twenty minutes
the first time (the wasm-tools workload is required). For a quick check of
the page itself, `-p:RunAOTCompilation=false` publishes in a couple of
minutes with the engine interpreted, several times slower.

The publish builds in the just-in-time compiler, which turns the program
into WebAssembly as it runs (see
[Choosing how much gets compiled](#choosing-how-much-gets-compiled)).
`-p:ShumwayWasmTier=false` leaves it out: the page then runs everything on
the interpreter, and its first line says `Tier-0 interpreter` where it would
say `Tier-1 WebAssembly`.
`WebShumwayServe.ps1` serves the site with the two headers the page needs
(see [Hosting](#hosting)).

---

## What it is

Two panes. On the left a program and the files it belongs to; on the right the
top level. The interaction is the one every Prolog top level has: type a goal,
get an answer, press `;` for the next one and `.` to stop.

While the page starts, the top level says what it is doing: downloading the
runtime, with how many of its files have arrived, starting it, starting the
engine, and bringing back your files and your compiled libraries. The first
visit downloads the runtime, and so does the first after the site is updated.
Later ones start from the browser's copy. A goal entered before the engine is
there stays in its box and is asked once the page has started.

Your program runs on two tiers, as it does on the desktop: the bytecode
interpreter (Tier-0), and a just-in-time compiler (Tier-1) that turns it into
WebAssembly. By default the whole program is compiled after each consult; the
other settings are under
[Choosing how much gets compiled](#choosing-how-much-gets-compiled). The
standard library and compiled libraries arrive already compiled. The first
line of the top level names the tier in use. Programs behave identically on
either tier; only speed differs.

The browser does not measure CPU time, so WebShumway measures it itself. The
CPU time that `statistics/0` and `statistics/2` report (`runtime`, `cputime`,
`user_time`) is the time the engine has spent running your goals. Time spent
waiting does not count: waiting for the next goal, for input, or for the page
to show output, and the time in `sleep/1`. `system_time` is always 0. In
notebooks, each session has its own count.

### Keys

| | |
|---|---|
| `;` or space | the next solution |
| `.`, Enter or Escape | stop asking |
| **Ctrl-Enter** | consult the program |
| **Ctrl-S** | save the file |
| Tab | complete a predicate name, or indent |
| Shift-Tab | indent one stop less |
| Escape, then Tab | leave the editor |
| Escape (while a program reads) | end of file |

In the editor, Tab completes the name before the cursor; with nothing to
complete, it indents to the next multiple of four columns. With a selection,
Tab and Shift-Tab move every line it touches. Enter starts the new line at the
indentation of the one before, one stop further in after `:-` or `-->`, and at
the margin after the full stop that ends a clause.

Ctrl-Enter rather than a Ctrl-letter because no letter is free across browsers:
`B`, `I` and `M` open a sidebar, page info or mute the tab in Firefox; `E`, `K`
and `L` go to the address bar; `J`, `D`, `P`, `R`, `U`, `W` are taken everywhere.

---

## Workspaces

A workspace is a folder of files **and the engine's working directory**, so
`:- use_module('other.pl').`, `consult/1` and `open/4` resolve inside it with no
special casing; a program that spans several files works the way it does on a
desktop.

Switching workspace **starts a fresh engine**. A workspace is a separate
program, and carrying the last one's predicates into it would let a query answer
from a program you are no longer looking at. You are asked first if there is
anything to lose. The active workspace cannot be deleted: it is the current
directory.

To get a fresh engine **without** switching, enter `restart.` as a query:
whatever was consulted or asserted is discarded and nothing is loaded. The
files and the editor stay as they are, so a consult brings the program right
back.

Files live in the browser's private storage (OPFS) and survive a reload.
**Download** saves one file to your computer; **Export** saves the whole
workspace as a zip.

If the browser cannot save a file, for example because there is no room left,
the page says which file and why. The file stays open and works, but it is gone
when you close the page: use **Export** to keep it. If a saved file cannot be
read when the page opens, the page says so and does not write over it.

Should the engine stop answering, which has been seen in Safari, the page
says so and that only reloading it starts the engine again. Copy what you
changed in the editor before you reload: it may not have been saved. A
query may take as long as it needs: the page tells an engine that stopped
from one that is busy.

**Open** brings files from your computer into the workspace. It is also how you
pick up an edit you made to one of them elsewhere: open it again and the newer
text comes in. If the copy here differs, you are asked which of the two to
keep. The file you were editing is saved before the opened files are added,
so you lose nothing whichever copy you keep.

**Consult** loads the file on screen. It only works for Prolog files: `.pl`,
`.pro`, `.prolog`, or a name without an extension. A workspace can also hold
other files, such as data that a program reads or code in another language.
For those files the button is disabled, and you load them from a query.

The `examples` workspace comes back whenever it is missing, so deleting it and
reloading the page is how you ask for a fresh copy. On later visits the
examples you already have are left where they are, except that one you never
edited is brought up to date if it has changed, and any example added since
your first visit arrives. An example you edited is yours and is never written
over.

---

## Libraries

**Libraries…** brings in libraries written elsewhere, so that
`:- use_module(library(clpz)).` works here.

### Importing

There are three ways to import:

- **Import folder…**: a folder from your computer.
- **Import files…**: files from your computer. Either an archive of a
  collection (`.zip`, `.tar.gz`, `.tgz` or `.tar`), or the files of a
  collection (`.pl`, `.pro`, `.prolog`, `.shum`), selected together.
- **Import from URL…**: one of these.
  - A GitHub directory address, the one you get by navigating there and
    copying the bar. Scryer's, SWI's and Trealla's are offered, so borrowing
    a library does not mean installing a Prolog system.
  - The address of one Prolog file, or of a `.zip` or `.tar.gz` archive of a
    collection, on any site. Only GitHub lets a page list a directory, so
    from anywhere else it is a file. The site must let pages of other sites
    read its files (CORS); a site that does not is named in the error. A
    directory that holds the whole archive, as a release's does, is not part
    of the libraries' names.

Any of them can include libraries that are already compiled (see
[Collections with compiled libraries](#collections-with-compiled-libraries)).

What you import is a **collection**, not a library. Scryer's `lib/` is one
folder and about sixty libraries: every `x.pl` in it is `library(x)`. A
collection imported from a URL keeps the URL, which the Jupyter notebooks use
to tell the same collection from another of the same name.

A collection carries a **dialect** (`scryer`, `swi`, `trealla`, or none). A library
resolved from a collection tagged `scryer` loads under Scryer's name resolution
and `double_quotes`, which is what lets both systems' versions of the same
library sit in one engine: see [ADR-040](../architecture/adr/040-multi-dialect-shims.md).

Libraries are **global**: shared by every workspace, unaffected by switching,
and not part of a workspace's zip or share link. The
[Jupyter notebooks](jupyter.md#libraries) published beside
the demo share them too: a collection imported here is there for the next
cell of a notebook, and one a notebook imports is here after a reload.

### Compiling

A library loads several times faster once compiled, because the compiling (the
expensive part) stops happening on every consult. Scryer's clpz was measured at
about six times faster from a bundle than from source.

It runs by itself in the background after an import, one library after another:

- **what your programs import goes first**, read out of the workspace's sources
  (the point is to build them *before* anything asks), and re-aimed after every
  consult and workspace switch, which is when that answer changes;
- each library becomes fast the moment its own build lands; the batch does not
  have to finish to be worth having;
- it **pauses while you consult**, so what a consult resolves against is a
  settled set, and pressing Consult does not mean waiting behind a library
  nobody asked for;
- it can be stopped, and what is built stays built: across reloads too;
- a big collection (SWI's library is about two hundred files) is not compiled
  through unasked: above eighty libraries the batch does what the workspace
  imports and stops. The rest are a button away, or built when first imported.

A library a program imports before the batch has reached it is **compiled
then**, by the consult (or the query) that imports it: the output says which
library, and that the wait is a one-time one, since the bundle is kept like the
batch's. If the batch is compiling another library at that moment, that one
finishes first; the batch starts no other until the import has its bundle. So a
program never loads a library from source over others already compiled, which
breaks a library that relies on another's expansion hooks while it loads.

After a reload the page is usable at once: the compiled libraries come back
while you work, and a consult or a query that arrives before they are back
waits for them.

Compiling uses the **consult** path (`ShmoViaConsult`), the only one that works
for a library which generates clauses as it loads (which is what clpz and its
attributed-variable machinery do) and packs the result with the **librarian**
rather than the linker, because a library has no entry point to compute
reachability from.

A compiled library holds its own code only. The libraries of the collection it
imports load from their own bundles, while it compiles and whenever it loads,
and one with no bundle yet is compiled first. Scryer's uuid imports crypto,
which imports clpz: compiling uuid compiles clpz, then crypto, then uuid, and
clpz's code is stored once rather than inside each of the three.

Unless the page was built without the WebAssembly tier, a compiled library
also carries its predicates as a WebAssembly module, baked once at compile
time. Loading the
library installs that module instead of compiling the predicates again, the
same way the engine's own libraries (clpfd, clpr, coroutining) arrive.

### When one will not compile

Importing a collection compiles libraries you did not ask about, so what they
have to say is not your output. A collection written for another system may
declare a foreign interface this engine has no way to bind, or import a library
that is not there, and reporting each of those where you are working buries what
you were doing.

So the diagnostics are **filed against the library** rather than printed. The
batch's summary names the ones that would not compile, and **Libraries** marks
each of them:

| in the list | what it means |
|---|---|
| compiled | ready, and fast |
| source only | not built yet; the first program that imports it builds it |
| compiled, with warnings | it built, but part of it did not load: often a foreign interface |
| will not compile | it cannot be built here; **details** says why |
| provided by Shumway | the engine has its own version (Scryer's `builtins`, `format`, `dif`, `reif`, ...); importing it gives that one, and there is nothing to build |

The mark and its reason survive a reload, which is when it matters: the batch
that found out runs once, at import. A library recompiled cleanly loses the
mark, since the record describes the *last* compile.

### Collections with compiled libraries

If you publish a collection, you can compile a library in advance and include
the compiled file, `x.shum`, in the collection. It can sit next to the
library's source `x.pl`, or be there without it. The page uses that file the
first time the library is loaded, so nothing is compiled in the browser. This
matters for large libraries: one that takes half a minute to compile in the
browser loads in a few seconds.

Build the bundle with the linker. It needs the WebAssembly modules (`--wasm`):

```
shumway-link --library --wasm -o x.shum x.pl
```

The library's `initialization/1` goals run where it loads, in the page. A
library that generates clauses while it loads, through its expansion hooks
or the operators of a library it uses, is compiled with `--consult` as well,
the way the page compiles it. Its initialization goals then run once, when it
is linked, and the bundle holds what they leave: a value they take from the
machine, such as a temporary directory, is that machine's.

**A bundle without its `.pl` file.** If you import `x.shum` without `x.pl`,
the library is listed as compiled, with no source file. If the bundle itself
contains the library's source, the page saves that source as `x.pl` next to
the bundle, and you can open it like any other library source. To put the
source in the bundle, compile the library with `--with-source` first and link
the result without `--strip`:

```
shumway-compile --with-source x.pl
shumway-link --library --wasm -o x.shum x.shmo
```

For a library compiled with `--consult`, add `--with-source` to that compile
and link the `.shmo` files it writes.

**A bundle in another format.** A bundle works with every version of
Shumway that uses the same format of compiled code. The format is written in
the first bytes of the bundle, and after it the bundle says how it was built:
the tool, its inputs in order and its options, such as `--goal`. When the
page imports a bundle in another format, it builds the bundle again from
that, with the collection's sources or the copy the bundle carries when it
was built with `--with-source`, and keeps what that builds. The page does the
same with the bundles it keeps when it changes to another format.

- A library the page compiled itself is compiled again from its `.pl` file
  the first time it is used.
- A bundle that cannot be built again is refused, and the list of libraries
  says why: it was built by Shumway 0.9.3 or earlier, before bundles said
  how they were built, or a source it names was not imported and it carries
  no copy. The library is not compiled from its `.pl` file in its place:
  that would lose what the link added, such as its `--goal`. Build the
  bundle again with the current tools, or import the library's sources
  without it.
- The libraries a page kept from Shumway 0.9.3 or earlier do not say how
  they were built: one with its `.pl` file is compiled again from it once,
  and one imported only as a bundle has to be imported again.

### Sources are sources

A collection is laid out so the rule needs no enforcing:

```
/libraries/scryer/clpz.shum     ← what library(clpz) resolves to
/libraries/scryer/src/*.pl      ← the sources, readable and editable
```

The search path reaches the collection's root before its `src/`, so a compiled
bundle wins over the source beside it. Editing a source therefore does nothing
until **rebuild**, and that is visible in the layout rather than imposed by a
read-only flag somebody has to police. A library that will not compile still
works; it just loads slowly.

Clicking a library in **Libraries** opens its source in the editor, under a chip
of its own beside your files, such as `library(scryer) clpz.pl`. Several can be
open at once, and they are still open after a reload. With one on screen, the
button that deletes a workspace file reads **Close file**: it takes the chip
away and leaves the file in its library.

---

## Choosing how much gets compiled

`jit_compile/1` sets how much of your program the just-in-time compiler takes
on, for the goals that follow:

```prolog
?- jit_compile(all).     % compile everything, now and after every consult
?- jit_compile(16).      % compile a predicate once it has been called 16 times
?- jit_compile(off).     % stop compiling, and run on the interpreter again
?- jit_compile(cps).     % compile to continuation functions from here on
?- jit_compile(nocps).   % and back to the default form
```

It is an ordinary predicate, so a directive in a consulted file works too:

```prolog
:- jit_compile(all).
```

The same three forms mean the same thing in the desktop system, where what
they control is the IL compiler rather than the WebAssembly one. A program
does not have to know which engine it landed in to ask for a setting, which is
what lets one test harness run under every configuration.

`off` is a real off: the predicates already compiled go back to the
interpreter, not just the ones that would have been compiled next. That takes
effect from the goal after the switch, never inside it, because a compiled
predicate may be in the middle of producing solutions when you ask.

The setting survives `restart.`: a fresh engine comes back in the mode you
were working in, so clearing the database does not quietly change what you
were measuring. Reload the page to get the default back.

`none` is accepted as another spelling of `off`, and `on` as a moderate
threshold. At the top level, `jit_compile.` on its own means `on`.

`cps` and `nocps` choose the form of the compiled code rather than how much
of it there is: continuation functions, where control moves between compiled
predicates by tail calls that carry the machine with them, or the default.
Under `all` the program is compiled again in the new form; with a threshold,
what was compiled goes back to the interpreter and is compiled again as it
is called. The first line of the page names the form in use. The desktop
system takes its form from `SHUMWAY_IL_CPS` when it starts, so there these
two succeed only for the form already in use.

A compiled library, and the standard library, carry their predicates as a
WebAssembly module baked when they were compiled, and loading them installs
it. At the top level, `jit_compile(bundles_off).` compiles those predicates
the way it compiles your program's instead, and `jit_compile(bundles_on).`
installs the modules again. It is a measuring switch: it tells whether a
baked module runs as well as what the compiler builds live.

`jit_compile(status).` is a top-level command rather than a setting, and
belongs to the page the way `restart.` does: it reports what is compiled,
what was refused and why, and the tier's counters. Ask for it from a program
and you get a domain error, because there is nothing for a program to do with
it.

---

## Debugging

The **Debug** toggle in the toolbar turns the page into the same source-level
debugger the [VS / VS Code frontends](debugger.md) drive, over the same engine
debug core: breakpoints in the editor gutter (conditional ones and logpoints
included), port-based stepping while a query is stopped, the real Prolog call
stack with per-frame variables and residual constraints, goal evaluation at a
stop, and Set Next Statement. The views live in dockable panes on either side
of the page, and `debugger_break/0` works here as it does everywhere else,
with no debugger attached it succeeds and does nothing.

In debug mode your program runs on the interpreter, where a breakpoint can stop
it: code compiled for debugging is never compiled to WebAssembly, and the first
line of the top level says `Tier-0 interpreter`. The standard library and
compiled libraries, which stepping does not enter, keep running compiled.

The in-page guide (the `?` icon, *About WebShumway*) documents the
debugger's controls and keyboard shortcuts in full.

---

## Sharing

**Share** puts the code itself in the link, in the fragment: the part of a URL
browsers never send to a server. Sharing a link does not hand anyone's program
to a third party.

It asks what to carry: this file, or the whole workspace (a program that spans
files is not shareable one file at a time). The fragment reads
`#name~payload`: a name a person recognises before the encoded part, and
decoration only: the payload says what it is, so a hand-edited label cannot
mislead the loader.

Opening a link never overwrites anything silently. A file identical to yours is
left alone; a different one of the same name asks (Yes / No / Always / Never,
the last two for the rest of that link). The fragment is cleared afterwards,
which is also what lets the same link work twice: a browser already sitting on a
URL does not navigate to it again.

Nothing in a link runs until you press **Consult** or enter its query,
also when debug mode was on. If a link brings a workspace and your engine has a
program loaded, you are asked before that workspace is opened.

Read a program before you run it. A program that runs in the page can read and
change the files of all your workspaces and the libraries you imported, and it
can send data to a web server. It cannot reach the files of your computer.

---

## What the page remembers

| | |
|---|---|
| Files, workspaces, libraries | OPFS (origin-private storage) |
| Theme, active workspace | `localStorage`, under one versioned envelope |

Preferences are the page's, not the user's, so they are not in OPFS: deleting a
workspace must not take the theme with it. The envelope carries a version, and a
stored one of another version is **discarded** rather than half-read: the right
policy while the shape is still moving, and stated in one place (`settings.js`)
rather than discovered later as a page misreading yesterday's data.

A browser that refuses storage is not an error: the session works, it just
forgets, and says so.

---

## Hosting

Static files, with one requirement: the app uses threads (so a long search
cannot freeze the tab), threads need `SharedArrayBuffer`, and that needs the
page to be **cross-origin isolated**:

```
Cross-Origin-Opener-Policy: same-origin
Cross-Origin-Embedder-Policy: require-corp
```

The library importer reads other hosts with CORS requests, which this policy
allows.

### A host that can send them

Serve the published `wwwroot` and set the two headers. The page is isolated from
the first request; nothing below applies.

### A host that cannot: GitHub Pages

A service worker controls the responses the page receives, so it can add the
headers itself: what matters to the browser is what arrives, not who wrote it
(`sw.js`). The cost is that a worker does not control the page that installed
it, so the **first load of a fresh visit** is not isolated and the page reloads
once: a blink, once per browser rather than once per visit.

Two things make that work, and both are load-bearing:

- `isolate.js` runs as a plain script in `<head>`, **ahead of the module that
  boots the engine**. A module's imports are evaluated before its own body, so
  isolation code living inside `main.js` ran only after the runtime had already
  asserted about `SharedArrayBuffer`.
- `session.js` imports the runtime **when it starts it**, not when the module
  loads, so the page's own startup happens first.

If the worker never takes control, the page says so and does not start the
engine. Reloading almost always fixes it.

`.github/workflows/webshumway.yml` builds and deploys on every push to `main`,
with the notebook site under `jupyter/`
([gusbro.github.io/Shumway/jupyter/](https://gusbro.github.io/Shumway/jupyter/);
see [`jupyterlite/README.md`](../../jupyterlite/README.md)). It needs
**Settings → Pages → Source: GitHub Actions** in the repository, and
publishes a `.nojekyll` because Pages otherwise skips `_framework`, where the
whole runtime lives. The page links to the notebooks only when `jupyter/`
answers, so a demo hosted on its own shows no link to them.

### Offline

The same worker makes the next visit start offline, and **one visit is enough**.
Files whose name pins their contents (the runtime, the fingerprinted modules)
are served from the cache; everything else (the stylesheet, the manifest, the
examples) goes to the network first with the cache as fallback, because those
keep their names across publishes and a cached copy can be stale.

The worker can only cache what passes through it, and the assets of the load
that installed it did not: they were fetched before it controlled anything. On
a host that needs the worker for isolation this is hidden, since that visit
reloads once anyway; where the server sends the headers itself, it left the
cache holding the four shell files and nothing else. So the page asks for its
own assets again as soon as the worker is in charge. It costs requests rather
than bytes, and on any later visit the worker answers them from its own cache.

Your files are not part of this: a workspace lives in origin-private storage,
so the examples and anything you wrote open with no network at all.

---

## Verifying a build

Loading the page with `#selftest` runs an end-to-end check against the deployed
app and prints the results into the transcript: consult, pulling solutions,
failure, a syntax error, engine output, cancellation, the editor's highlighting
over the real DOM, the workspace and Prolog's view of it, workspace separation,
the zip, sharing both shapes, reopening a file that is already here, and the
settings envelope. It is the only
automatic test that reaches this layer: a browser-wasm project cannot be
referenced by a normal test project.

The check writes and deletes files, so it does not run in a browser that holds
files of yours. Use a private window or a new profile.

`#persist=write` then `#persist=check` (two loads, same profile) checks that a
file survives a reload, which one page load cannot.
