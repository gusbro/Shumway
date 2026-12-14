# jupyterlite-shumway-prolog-kernel

A Prolog kernel for [JupyterLite](https://jupyterlite.readthedocs.io/). The
engine is [Shumway](https://github.com/gusbro/Shumway), compiled to
WebAssembly. It runs inside the page, so there is nothing to install and
your queries are not sent to any server.

- Try it: [gusbro.github.io/Shumway/jupyter](https://gusbro.github.io/Shumway/jupyter/)
- What you can do in a notebook: the
  [guide](https://github.com/gusbro/Shumway/blob/main/docs/guide/jupyter.md)

## Building a site

```bash
python -m pip install jupyterlite-core jupyter-server jupyterlite-shumway-prolog-kernel
jupyter lite build
```

`jupyter lite build` needs `jupyter-server` to include the notebooks and
files of the site's `files/` directory.

The site gets a kernel named **Prolog (Shumway)**. To make it the default
kernel for notebooks, add two settings. In the site's `jupyter-lite.json`:

```json
{
  "jupyter-lite-schema-version": 0,
  "jupyter-config-data": {
    "defaultKernelName": "shumway_prolog"
  }
}
```

And in its `overrides.json`, so that a notebook saved with a different
Prolog kernel opens with this one without asking the user to pick a
kernel:

```json
{
  "@jupyterlab/notebook-extension:tracker": {
    "autoStartDefaultKernel": true
  }
}
```

## What the build adds to the site

The engine runs on threads, and browsers only allow threads on pages that
are cross-origin isolated. A host normally enables isolation by sending
two HTTP headers, but some hosts cannot send them. For those hosts, the
build adds:

| What | Where | Why |
|---|---|---|
| The runtime, about 47 MB | `shumway/` | The page loads it from the site's own origin |
| A service worker | `sw.js`, at the site's root | It adds the isolation headers to the responses when the host does not send them |
| A script at the top of each page | `lab/index.html` and the others | It registers the service worker. The page reloads once on the first visit |

The build also turns off JupyterLite's own service worker, because a page
can only have one service worker in control of it. Other kernels in the
same site keep working. The package is tested in a site that also has
`jupyterlite-pyodide-kernel`: the Python kernel runs cells, reads and
writes the site's files, and asks for input.

## A host that sends the headers

If your host sends `Cross-Origin-Opener-Policy: same-origin` and
`Cross-Origin-Embedder-Policy: require-corp` with every file, build with:

```bash
jupyter lite build --shumway-isolation headers
```

The build then adds neither the service worker nor the script,
JupyterLite's own service worker stays on, and the first visit does not
reload.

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
| `sessionLimit` | Maximum number of kernels running in a page | 10 |
| `runtimePatience` | Seconds to wait for the runtime before checking whether it still answers | 10 |
| `runtimeTimeout` | Seconds the runtime has to answer that check. After that, the cells tell the user to reload the page | 30 |
| `runtimeStartTimeout` | Seconds the runtime has to download and start | 180 |
| `runtimeUrl` | Path, from the site's root, of a runtime already published on the same origin. The site then does not include its own copy | The site's own copy, `shumway/` |

`jupyter lite check` validates these settings.

## Versions

- The package version is the version of the Shumway runtime it contains.
- It is built for JupyterLite 0.8.
- Every change is tested in Chromium, Firefox and WebKit.

## License

MIT. The wheel also includes components under their own licenses, the
.NET runtime among them. They are listed in `THIRD-PARTY-NOTICES.md`,
inside the wheel.
