"""What `jupyter lite build` does for a site with the Shumway kernels.

The kernel is a JupyterLab extension, which JupyterLite includes as it does
any other. A site needs three things more: the runtime, served from the
site's own origin; pages that are cross-origin isolated, which the runtime's
threads need; and JupyterLite's own service worker out of the way of the one
that isolates them. This addon puts them in the site once it is built.
"""

import json
import shutil
from pathlib import Path

from jupyterlite_core.addons.base import BaseAddon
from jupyterlite_core.constants import (
    DISABLED_EXTENSIONS,
    JSON_FMT,
    JUPYTER_CONFIG_DATA,
    JUPYTERLITE_JSON,
    LITE_PLUGIN_SETTINGS,
    UTF8,
)
from traitlets import Enum, Unicode

#: The plugin a site's settings for the kernels are under.
KERNEL_PLUGIN = "jupyterlite-shumway-prolog-kernel:kernel"

#: JupyterLite's plugin that registers its service worker. A page has one
#: worker in charge of it, and the one that isolates it has to be that one.
SERVICE_WORKER_PLUGIN = "@jupyterlite/application-extension:service-worker-manager"

#: The site's directory for the runtime and its scripts.
SHUMWAY = "shumway"

#: The runtime's scripts a page loads, whichever runtime it uses.
SCRIPTS = ["isolate.js", "session.js", "threads.js", "mirror.js", "libraries.js"]

HERE = Path(__file__).parent
RUNTIME = HERE / "runtime"
SCHEMA = HERE / "schema" / "kernel.v0.schema.json"


class ShumwayAddon(BaseAddon):
    """Puts the runtime, the isolation and the kernels' settings in a site."""

    __all__ = ["status", "post_build", "check"]

    runtime_url: str = Unicode(
        None,
        allow_none=True,
        help=(
            "Where a runtime already published is, from the site's root, on the"
            " site's own origin. The site then carries no runtime of its own, and"
            " uses that one and its service worker. It has to be the directory"
            " jupyter/ of that runtime's site."
        ),
    ).tag(config=True)

    isolation: str = Enum(
        ["worker", "headers"],
        default_value="worker",
        help=(
            "Who isolates the pages. 'worker': a service worker of the site, for a"
            " host that sends no headers; JupyterLite's own service worker is"
            " disabled. 'headers': the host sends Cross-Origin-Opener-Policy and"
            " Cross-Origin-Embedder-Policy, and the site is left as JupyterLite"
            " builds it."
        ),
    ).tag(config=True)

    aliases = {
        "shumway-runtime-url": "ShumwayAddon.runtime_url",
        "shumway-isolation": "ShumwayAddon.isolation",
    }

    # --- where things are ----------------------------------------------------

    @property
    def output_shumway(self) -> Path:
        return self.manager.output_dir / SHUMWAY

    @property
    def output_config(self) -> Path:
        return self.manager.output_dir / JUPYTERLITE_JSON

    def pages(self) -> list[Path]:
        """The page of each app of the site."""
        return sorted(self.manager.output_dir.glob("*/index.html"))

    # --- the hooks -----------------------------------------------------------

    def status(self, manager):
        yield self.task(
            name="runtime",
            actions=[
                lambda: print(f"     runtime: {self.packaged_runtime()}"),
                lambda: print(f" runtime URL: {self.runtime_url or 'in the site'}"),
                lambda: print(f"   isolation: {self.isolation}"),
            ],
        )

    def post_build(self, manager):
        yield self.task(
            name="install",
            doc="put the runtime, the isolation and the kernels' settings in the site",
            actions=[self.install],
        )

    def check(self, manager):
        yield self.task(
            name="site",
            doc="the site has what the kernels need",
            actions=[self.check_site],
        )

    # --- what they do --------------------------------------------------------

    def packaged_runtime(self) -> str:
        """What the package's own runtime says of itself."""
        manifest = RUNTIME / "runtime.json"
        if not manifest.exists():
            return "none in this package"
        said = json.loads(manifest.read_text(**UTF8))
        return f"Shumway {said.get('version')}, session API {said.get('api')}"

    def read_config(self) -> dict:
        return json.loads(self.output_config.read_text(**UTF8))

    def write_config(self, config: dict) -> None:
        self.output_config.write_text(json.dumps(config, **JSON_FMT), **UTF8)
        self.maybe_timestamp(self.output_config)

    def runtime_in_site(self, settings: dict) -> bool:
        """Whether the site carries the runtime: it does unless its settings
        say where another one is."""
        url = (settings.get("runtimeUrl") or "").removeprefix("./").rstrip("/")
        return url in ("", SHUMWAY)

    def install(self) -> None:
        config = self.read_config()
        data = config.setdefault(JUPYTER_CONFIG_DATA, {})
        settings = data.get(LITE_PLUGIN_SETTINGS, {}).get(KERNEL_PLUGIN, {})
        if self.runtime_url is not None:
            settings = data.setdefault(LITE_PLUGIN_SETTINGS, {}).setdefault(KERNEL_PLUGIN, {})
            settings["runtimeUrl"] = self.runtime_url
        inside = self.runtime_in_site(settings)

        # The scripts, and the runtime when the site carries it. Emptied
        # first: a runtime's files are named by their contents, and those of
        # an earlier build would stay.
        if self.output_shumway.exists():
            shutil.rmtree(self.output_shumway)
        self.output_shumway.mkdir(parents=True)
        for script in SCRIPTS:
            shutil.copy2(RUNTIME / script, self.output_shumway / script)
        if inside:
            if not (RUNTIME / "runtime.json").exists():
                raise FileNotFoundError(
                    f"this package has no runtime ({RUNTIME}): it was built without one,"
                    " and the site has to say where a runtime is (--shumway-runtime-url)"
                )
            shutil.copy2(RUNTIME / "runtime.json", self.output_shumway / "runtime.json")
            shutil.copytree(RUNTIME / "_framework", self.output_shumway / "_framework")
        self.maybe_timestamp(self.output_shumway)

        worker = self.manager.output_dir / "sw.js"
        if worker.exists():
            worker.unlink()
        if self.isolation == "worker":
            # The worker has to hold the runtime's files in its scope: its
            # threads are workers, whose scripts need the headers too. With
            # the runtime in the site it is the site's own, at its root, told
            # that the whole site is notebooks. Otherwise it is the worker of
            # the runtime's site.
            if inside:
                shutil.copy2(RUNTIME / "sw.js", worker)
                self.maybe_timestamp(worker)
                where = "../sw.js?notebooks="
            else:
                # The page gives the address from the script's directory;
                # the setting gives it from the site's root, one above.
                url = settings["runtimeUrl"].rstrip("/")
                rooted = url.startswith("/") or "://" in url
                where = f"{url}/sw.js" if rooted else f"../{url}/sw.js"
            tag = f'<script src="../{SHUMWAY}/isolate.js" data-worker="{where}"></script>'
            pages = self.pages()
            if not pages:
                raise FileNotFoundError(
                    f"{self.manager.output_dir} has no page: nothing would be isolated"
                )
            for page in pages:
                self.isolate(page, tag)
            disabled = data.setdefault(DISABLED_EXTENSIONS, [])
            if SERVICE_WORKER_PLUGIN not in disabled:
                disabled.append(SERVICE_WORKER_PLUGIN)

        self.write_config(config)

    def isolate(self, page: Path, tag: str) -> None:
        """Writes the isolation script first in the page, once."""
        html = page.read_text(**UTF8)
        marker = f'<script src="../{SHUMWAY}/isolate.js"'
        if marker in html:
            start = html.index(marker)
            end = html.index("</script>", start) + len("</script>")
            html = html[:start] + tag + html[end:]
        elif "<head>" in html:
            html = html.replace("<head>", "<head>\n" + tag, 1)
        else:
            raise ValueError(f"{page} has no <head> to put the isolation script in")
        page.write_text(html, **UTF8)
        self.maybe_timestamp(page)

    def check_site(self) -> None:
        config = self.read_config()
        data = config.get(JUPYTER_CONFIG_DATA, {})
        settings = data.get(LITE_PLUGIN_SETTINGS, {}).get(KERNEL_PLUGIN, {})

        validator = self.get_validator(SCHEMA)
        if validator is not None:
            validator.validate(settings)

        for script in SCRIPTS:
            assert (self.output_shumway / script).exists(), f"{SHUMWAY}/{script} not found"
        if self.runtime_in_site(settings):
            manifest = self.output_shumway / "runtime.json"
            assert manifest.exists(), f"{manifest} not found"
            entry = json.loads(manifest.read_text(**UTF8))["entry"]
            assert (self.output_shumway / entry).exists(), f"{SHUMWAY}/{entry} not found"

        if self.isolation == "worker":
            assert SERVICE_WORKER_PLUGIN in data.get(DISABLED_EXTENSIONS, []), (
                f"{SERVICE_WORKER_PLUGIN} is not disabled: its service worker would"
                " take the pages from the one that isolates them"
            )
            for page in self.pages():
                assert f"{SHUMWAY}/isolate.js" in page.read_text(**UTF8), (
                    f"{page} does not load the isolation script"
                )
