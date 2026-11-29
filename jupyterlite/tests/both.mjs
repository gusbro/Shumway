// A site with this kernel and JupyterLite's Python kernel, built from the
// wheel by `jupyter lite build` with nothing else: each kernel answers a
// cell, reads and writes the site's files, reads what the other wrote and
// asks for input, with a notebook of each open at once. One service worker
// has the page: this site's, which isolates it, and with --headers
// JupyterLite's own, on a host that sends the isolation headers.
//
//   node both.mjs <dir> [chromium|firefox|webkit] [--headers]
//
// <dir> holds the site as its directory jupyter/. The site's settings have
// to expose the app (exposeAppInBrowser). The Python kernel takes its
// runtime from a CDN: this check needs the network.
import { webkit, chromium, firefox } from 'playwright';

import { serve } from './serve.mjs';
import { guarded, hung, MINUTE, watch } from './watch.mjs';

const engineName = process.argv.slice(3).find((argument) => !argument.startsWith('--')) ?? 'chromium';
const headers = process.argv.includes('--headers');
const server = await serve(process.argv[2], null, {}, headers ? {
  'Cross-Origin-Opener-Policy': 'same-origin',
  'Cross-Origin-Embedder-Policy': 'require-corp',
  'Cross-Origin-Resource-Policy': 'same-origin'
} : {});
const browser = await { webkit, chromium, firefox }[engineName].launch();
const page = await (await browser.newContext()).newPage();
const { diagnose } = watch(page, engineName);

let failures = 0;
const check = (ok, what, detail) => {
  if (!ok) failures++;
  console.log(`${ok ? 'ok  ' : 'FAIL'} [${engineName}] ${what}${ok ? '' : ' ' + JSON.stringify(detail).slice(0, 900)}`);
};

try {
  await page.goto(server.url + 'jupyter/lab/index.html');
  await page.waitForFunction(() => window.crossOriginIsolated === true
      && !!window.jupyterapp?.serviceManager?.contents
      && !!document.querySelector('#jp-main-dock-panel, .jp-LabShell'),
    null, { timeout: 180000, polling: 500 });
  await page.evaluate(() => window.jupyterapp.serviceManager.ready);

  const report = await guarded(page.evaluate(async () => {
    const app = window.jupyterapp;
    const contents = app.serviceManager.contents;
    const specs = app.serviceManager.kernelspecs;
    await specs.ready;
    const lines = [];
    const check = (ok, what, detail) => lines.push({ ok: !!ok, what, detail: ok ? undefined : detail });
    const strip = (text) => String(text).replace(/\x1b\[[0-9;]*m/g, '');
    const within = (promise, ms, what) => Promise.race([promise,
      new Promise((_, no) => setTimeout(() => no(new Error(`${what} did not end in ${ms / 1000} s`)), ms))]);

    /** Runs code as a cell would; answers its reply, its text and how often it asked for input. */
    async function run(kernel, code, answerInput) {
      const texts = [];
      let asked = 0;
      const future = kernel.requestExecute({ code, allow_stdin: true, store_history: true });
      future.onIOPub = (msg) => {
        const type = msg.header.msg_type;
        if (type === 'display_data' || type === 'execute_result') texts.push(strip(msg.content.data['text/plain'] ?? ''));
        else if (type === 'stream') texts.push(strip(msg.content.text));
        else if (type === 'error') texts.push(`ERROR ${msg.content.ename}: ${msg.content.evalue}`);
      };
      future.onStdin = (msg) => {
        if (msg.header.msg_type !== 'input_request') return;
        asked++;
        future.sendInputReply({ status: 'ok', value: answerInput ?? '' }, msg.header);
      };
      const cell = JSON.stringify(code).slice(0, 80);
      console.log(`[both.mjs] cell ${cell}`);
      const reply = await within(future.done, 240000, `the cell ${cell}`);
      return { status: reply.content.status, asked, text: texts.join('') };
    }

    /** A new notebook of that kernel, open, and its kernel. */
    async function notebook(name, kernelspec) {
      await contents.save(name, { type: 'notebook', format: 'json', content: {
        cells: [], nbformat: 4, nbformat_minor: 5, metadata: { kernelspec } } });
      const panel = await app.commands.execute('docmanager:open', { path: name });
      await panel.context.ready;
      console.log(`[both.mjs] the kernel of ${name}`);
      await within(panel.sessionContext.ready, 240000, `the kernel of ${name}`);
      return panel.sessionContext.session.kernel;
    }

    let stuck = null;
    try {
      const names = Object.keys(specs.specs?.kernelspecs ?? {});
      check(names.includes('shumway_prolog') && names.includes('python'), 'the two kernels are registered', names);

      const prolog = await notebook('both-prolog.ipynb',
        { name: 'shumway_prolog', display_name: 'Prolog (Shumway)', language: 'prolog' });
      let r = await run(prolog, 'X = 1.');
      check(r.text === 'X = 1.', 'a Prolog cell answers', r);

      const python = await notebook('both-python.ipynb', { name: 'python', display_name: 'Python', language: 'python' });
      check(python.name === 'python', 'a Python notebook has the Python kernel', python.name);
      r = await run(python, 'print(1 + 1)');
      check(r.text.trim() === '2', 'a Python cell answers', r);

      r = await run(python, "import os\nprint('first-steps.ipynb' in os.listdir('.'))\nprint(open('first-steps.ipynb').read()[:1])");
      check(r.text.includes('True') && r.text.includes('{'), 'Python reads a file of the site', r);

      r = await run(python, "open('from-python.txt', 'w').write('written_by(python).')\nprint('done')");
      // What Python writes reaches the contents a little after its cell ends.
      let seen = null;
      for (let i = 0; i < 20 && !seen; i++) {
        try { seen = (await contents.get('from-python.txt', { content: true })).content; }
        catch { await new Promise((resolve) => setTimeout(resolve, 500)); }
      }
      // As text, or in base64: the contents keep an unknown file either way.
      let written = seen;
      try { if (seen && !seen.includes('(')) written = atob(seen); } catch { /* not base64 */ }
      check(written === 'written_by(python).', 'a file Python writes is among the contents', { r, seen });

      r = await run(python, "x = input('name? ')\nprint('got', x)", 'abc');
      check(r.asked === 1 && r.text.includes('got abc'), 'Python asks for input and gets it', r);

      r = await run(prolog, "open('from-prolog.txt', write, S), write(S, hello), close(S).");
      r = await run(python, "print(open('from-prolog.txt').read())");
      check(r.text.includes('hello'), 'Python reads a file Prolog wrote', r);
      r = await run(prolog, "open('from-python.txt', read, S), read_term(S, T, []), close(S).");
      check(r.status === 'ok' && r.text.includes('T = written_by(python)'), 'Prolog reads a file Python wrote', r);

      r = await run(prolog, 'read(X).', 'foo(bar).');
      check(r.asked === 1 && r.text.includes('X = foo(bar)'), 'Prolog asks for input and gets it, beside Python', r);
    } catch (e) { stuck = String(e?.message ?? e); }

    const workers = (await navigator.serviceWorker.getRegistrations())
      .map((registration) => (registration.active ?? registration.waiting ?? registration.installing)?.scriptURL ?? '');
    return { lines, stuck, workers };
  }), 15 * MINUTE, 'the cells');

  for (const line of report.lines) check(line.ok, line.what, line.detail);
  if (report.stuck) check(false, 'the checks ran to the end', report.stuck);
  const names = report.workers.map((url) => new URL(url).pathname.split('/').pop());
  check(names.length === 1 && names[0] === (headers ? 'service-worker.js' : 'sw.js'),
    headers ? "the page's one service worker is JupyterLite's" : "the page's one service worker is the site's",
    report.workers);
} catch (e) {
  failures++;
  if (hung(e)) await diagnose();
  console.log(`[${engineName}] did not get there: ${String(e?.message).split('\n')[0]}`);
}
console.log(`[${engineName}] ${failures} failed`);
await guarded(browser.close(), MINUTE, 'closing the browser').catch((e) => console.log(e.message));
server.close();
process.exit(failures ? 1 : 0);
