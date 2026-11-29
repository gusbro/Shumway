# jupyterlite-shumway-prolog-kernel

A [JupyterLite](https://jupyterlite.readthedocs.io/) kernel for Prolog. The
engine is [Shumway](https://github.com/gusbro/Shumway), compiled to
WebAssembly. It runs in the page, so a notebook's queries are sent to no
server and nothing is installed.

- Try it: [gusbro.github.io/Shumway/jupyter](https://gusbro.github.io/Shumway/jupyter/)
- What a notebook can do: the
  [guide](https://github.com/gusbro/Shumway/blob/main/docs/guide/jupyter.md)

## Building a site

```bash
python -m pip install jupyterlite-core jupyter-server jupyterlite-shumway-prolog-kernel
jupyter lite build
```

`jupyter-server` lets `jupyter lite build` include the notebooks and files
of the site's `files/` directory.

The site has a kernel named **Prolog (Shumway)**. Two settings make it the
kernel a notebook starts with. In the site's `jupyter-lite.json`:

```json
{
  "jupyter-lite-schema-version": 0,
  "jupyter-config-data": {
    "defaultKernelName": "shumway_prolog"
  }
}
```

And in its `overrides.json`, so that a notebook saved by another Prolog
kernel opens with this one and nothing asks which:

```json
{
  "@jupyterlab/notebook-extension:tracker": {
    "autoStartDefaultKernel": true
  }
}
```

## What the build adds to the site

The engine runs on threads, and a browser gives a page threads only when
the page is cross-origin isolated. A host does that by sending two headers,
and some hosts cannot send them. So the build adds:

| What | Where | Why |
|---|---|---|
| The runtime, about 47 MB | `shumway/` | the page loads it from the site's own origin |
| A service worker | `sw.js`, at the site's root | it adds the headers to what the page receives, on a host that sends none |
| A script at the top of each page | `lab/index.html` and the others | it registers that service worker. The first visit reloads once |

The build also disables JupyterLite's own service worker, because a page
has one service worker in charge of it. Other kernels of the site keep
working. The package is checked with `jupyterlite-pyodide-kernel` in the
same site: the Python kernel runs cells, reads and writes the site's files
and asks for input.

## A host that sends the headers

When the host sends `Cross-Origin-Opener-Policy: same-origin` and
`Cross-Origin-Embedder-Policy: require-corp` with every file, build with:

```bash
jupyter lite build --shumway-isolation headers
```

The site then has no service worker of this package and no script in its
pages, and JupyterLite's own service worker stays on. The first visit does
not reload.

## Settings

The kernel's settings go in `jupyter-lite.json`, under `litePluginSettings`:

```json
{
  "jupyter-config-data": {
    "litePluginSettings": {
      "jupyterlite-shumway-prolog-kernel:kernel": {
        "sessionLimit": 4
      }
    }
  }
}
```

| Setting | Meaning | Default |
|---|---|---|
| `sessionLimit` | how many kernels a page may hold | 10 |
| `runtimePatience` | seconds a step waits for the runtime before asking it whether it still answers | 10 |
| `runtimeTimeout` | seconds the runtime has to answer that question. After that the cells say to reload the page | 30 |
| `runtimeStartTimeout` | seconds the runtime has to download and start | 180 |
| `runtimeUrl` | where a runtime already published on the same origin is, from the site's root. The site then carries none | the site's own, `shumway/` |

`jupyter lite check` checks them.

## Versions

- The package has the version of the Shumway whose runtime it carries.
- It is built for JupyterLite 0.8.
- Each change is checked in Chromium, Firefox and WebKit.

## License

MIT. The wheel also carries components with their own terms, the .NET
runtime among them. `THIRD-PARTY-NOTICES.md`, in the wheel, lists them.
