// Drives the whole browser path without a human: consult, pull solutions one at
// a time, failure, a syntax error, engine output, completion. Loading the page
// with #selftest and reading the transcript is an end-to-end check of the
// DEPLOYED app — the part no xUnit test can reach, since it needs a browser.
//
// Loaded on demand, so a normal page never fetches it.
 
import * as settings from './settings.js';
import * as libraries from './libraries.js';

/**
 * Whether a file survives a reload — the whole point of mirroring to OPFS, and
 * the one claim a single page load cannot check. Run the page twice against the
 * same browser profile: `#persist=write` leaves a marker, `#persist=check`
 * reports whether it came back.
 */
export async function persistProbe(workspace, emit, mode) {
  const marker = 'persist_marker.pl';
  if (mode === 'write') {
    await workspace.write(marker, 'marker(survived).\n');
    const ok = await workspace.persist();
    emit(`persist write: stored=${ok}${ok ? '' : ' reason=' + workspace.storageError()}\n`,
         ok ? 'note' : 'error');
    return;
  }
  const content = await workspace.read(marker);
  const ok = content === 'marker(survived).\n';
  emit(`persist check: ${ok ? 'ok   restored across reload' : 'FAIL not restored'}`
     + ` (${JSON.stringify(content)})\n`, ok ? 'note' : 'error');
  await workspace.remove(marker);
  await workspace.persist();
}

export async function run(session, emit, out, editor, workspace) {
  let failures = 0;

  const check = (name, got, want) => {
    const ok = got === want;
    if (!ok) failures++;
    emit(`${ok ? 'ok  ' : 'FAIL'} ${name}: ${JSON.stringify(got)}`
       + (ok ? '\n' : ` (wanted ${JSON.stringify(want)})\n`), ok ? 'note' : 'error');
  };

  /** Every solution of a query, joined — or "error: …". */
  const solutions = async (q) => {
    const acc = [];
    const err = await session.start(q);
    if (err) return 'error: ' + err;
    for (;;) {
      const { tag, text } = await session.next(80);
      if (tag === session.FAILED) return acc.join(' | ');
      if (tag === session.ERROR) return 'error: ' + text;
      acc.push(text);
      if (tag === session.LAST) return acc.join(' | ');
    }
  };

  emit('--- selftest ---\n', 'note');

  check('consult', await session.consult(
    'anc(X,Y) :- par(X,Y).  anc(X,Z) :- par(X,Y), anc(Y,Z).  par(a,b).  par(b,c).'), null);
  check('arithmetic', await solutions('X is 6*7.'), 'X = 42');
  check('backtracking', await solutions('member(X,[a,b,c]).'), 'X = a | X = b | X = c');
  check('consulted rules', await solutions('anc(a,X).'), 'X = b | X = c');
  check('failure', await solutions('fail.'), '');
  check('no variables', await solutions('atom(foo).'), 'true');
  check('value chaining', await solutions('X = Y, Y = shared.'), 'X = Y,\nY = shared');

  const syntax = await session.start('this is not( prolog.');
  check('syntax error is reported', typeof syntax === 'string' && syntax.includes('1:20'), true);

  // An undefined predicate must come back as a real ISO error, with the engine's
  // stack — this is the diagnostic the console REPL prints, shared verbatim.
  const undef = await solutions('no_such_predicate_xyz(1).');
  check('existence error', undef.includes('existence_error'), true);

  check('completion', (await session.complete('appen')).includes('append'), true);

  const before = out.textContent.length;
  await solutions('write(engine_output), nl.');
  check('engine output reaches the page',
        out.textContent.slice(before).includes('engine_output'), true);

  // A BURST. Output crosses from the search thread to the page in batches —
  // one post carrying everything written while the previous one was in flight,
  // because posting per write left a trace-heavy goal painting for minutes
  // after it was abandoned. Batching must not lose a line, split one, or
  // deliver any of it out of order, and everything written before the query
  // ends must be on the page by the time it does.
  const burstFrom = out.textContent.length;
  await solutions('between(1, 2000, N), write(N), nl, fail.');
  const burst = out.textContent.slice(burstFrom);
  const lines = burst.split('\n').filter(l => l.length > 0);
  check('burst output is complete', lines.length, 2000);
  check('burst output is in order',
        lines[0] === '1' && lines[1999] === '2000'
        && lines.every((l, i) => l === String(i + 1)), true);

  // Cancelling a search must stop it rather than run to completion.
  await session.start('between(1, 100000000, X), X > 99999999.');
  await session.cancel();
  check('cancel leaves no run', (await session.next(80)).tag, session.FAILED);

  // --- the editor's highlighting, over the real DOM -----------------------
  // ONE copy of the text: the element that gets coloured IS the element being
  // edited. So these are also checks that what is on screen is what the caret
  // is in — there is no second copy that could disagree.
  const program = document.getElementById('program');

  // setText rather than the input event: the scheduled repaint waits for a
  // frame, and a headless browser's virtual clock does not reliably deliver one.
  const paint = async (src) => { await editor.setText(src); return program; };

  const painted = await paint("foo(X) :- bar(X). % note\n");
  check('the editor holds the text exactly',
        editor.getText(), "foo(X) :- bar(X). % note\n");
  check('variables are coloured',
        [...painted.querySelectorAll('.tok-variable')].some(e => e.textContent === 'X'), true);
  check('comments are coloured',
        [...painted.querySelectorAll('.tok-comment')].some(e => e.textContent === '% note'), true);
  check('operators are coloured',
        [...painted.querySelectorAll('.tok-operator')].some(e => e.textContent === ':-'), true);

  await paint("p('unterminated");
  check('half-typed text still reproduces', editor.getText(), "p('unterminated");

  // A file written on Windows ends its lines with CR LF. A carriage return in
  // the element is a character of its line, and the caret could not climb
  // past a blank line between two of them: the editor keeps line feeds only.
  await paint('a.\r\n\r\nb.\r\n');
  check('line ends arrive as line feeds', editor.getText(), 'a.\n\nb.\n');
  {
    program.focus();
    const sel = getSelection();
    sel.collapse(program, program.childNodes.length);
    const caret = () => {
      const r = document.createRange();
      r.selectNodeContents(program);
      r.setEnd(sel.focusNode, sel.focusOffset);
      return r.toString().length;
    };
    const climbed = [caret()];
    for (let i = 0; i < 3; i++) { sel.modify('move', 'backward', 'line'); climbed.push(caret()); }
    // From the end: b., the blank line, a. -- one line per step.
    check('the caret climbs a blank line', climbed.join(' '), '7 4 3 0');
  }

  // A program-declared operator must colour as one once consulted — the payoff
  // of asking the live table instead of a fixed pattern list.
  await paint('X #= Y.');
  const beforeOp = [...program.querySelectorAll('.tok-operator')].some(e => e.textContent === '#=');
  await session.consult(':- op(700, xfx, #=).');
  await paint('X #= Y.');
  const afterOp = [...program.querySelectorAll('.tok-operator')].some(e => e.textContent === '#=');
  check('program-declared operator colours after consult', [beforeOp, afterOp].join(), 'false,true');

  // Editing where the caret is: put text in, place the caret inside it, and
  // check that what the DOM reports back is the same offset in the same text.
  // With two copies this is exactly what came apart.
  await paint('abc(def).');
  const range = document.createRange();
  const walk = document.createTreeWalker(program, NodeFilter.SHOW_TEXT);
  let node, seen = 0, target = null, targetOffset = 0;
  while ((node = walk.nextNode())) {
    if (seen + node.data.length >= 5) { target = node; targetOffset = 5 - seen; break; }
    seen += node.data.length;
  }
  range.setStart(target, targetOffset);
  range.collapse(true);
  const sel = document.getSelection();
  sel.removeAllRanges();
  sel.addRange(range);
  const probe = document.createRange();
  probe.selectNodeContents(program);
  probe.setEnd(target, targetOffset);
  check('the caret is where the text says it is', probe.toString(), 'abc(d');

  // Keys. A synthetic event runs the editor's handler but never the browser's
  // own action, so a Tab the editor lets through shows as not prevented.
  {
    program.focus();
    const offsetOf = (node, offset) => {
      const r = document.createRange();
      r.selectNodeContents(program);
      r.setEnd(node, offset);
      return r.toString().length;
    };
    const point = (at) => {
      const walk = document.createTreeWalker(program, NodeFilter.SHOW_TEXT);
      let node, seen = 0, last = null;
      while ((node = walk.nextNode())) {
        if (seen + node.data.length >= at) return [node, at - seen];
        seen += node.data.length;
        last = node;
      }
      return last ? [last, last.data.length] : [program, 0];
    };
    const select = (start, end = start) => {
      const r = document.createRange();
      r.setStart(...point(start));
      r.setEnd(...point(end));
      const s = getSelection();
      s.removeAllRanges();
      s.addRange(r);
    };
    /** The text and the selection, as `text|start` or `text|start-end`. */
    const state = () => {
      const r = getSelection().getRangeAt(0);
      const a = offsetOf(r.startContainer, r.startOffset);
      const b = offsetOf(r.endContainer, r.endOffset);
      return editor.getText() + '|' + (a === b ? a : `${a}-${b}`);
    };
    const key = (name, mods = {}) => {
      const ev = new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true, ...mods });
      program.dispatchEvent(ev);
      return ev.defaultPrevented;
    };
    const settles = async (holds) => {
      for (let i = 0; i < 250 && !holds(); i++) await new Promise((r) => setTimeout(r, 20));
      return holds();
    };

    await paint('foo :-\nbar.\n');
    select(7);
    check('Tab at the margin indents', [key('Tab'), state()].join(' '),
          'true foo :-\n    bar.\n|11');

    await paint('p(X),');
    select(5);
    key('Tab');
    check('Tab goes to the next stop of four', state(), 'p(X),   |8');

    await paint('zqzqzq');
    select(6);
    key('Tab');
    await settles(() => editor.getText() !== 'zqzqzq');
    check('Tab with nothing to complete indents', state(), 'zqzqzq  |8');

    await paint('appen');
    select(5);
    key('Tab');
    check('Tab still completes',
          await settles(() => editor.getText().startsWith('append')), true);

    await paint('a :-\n    b,\nc.\n');
    select(0, 14);
    key('Tab');
    check('Tab moves the selected lines one stop right', state(),
          '    a :-\n        b,\n    c.\n|0-26');
    key('Tab', { shiftKey: true });
    check('Shift-Tab moves them back', state(), 'a :-\n    b,\nc.\n|0-14');

    await paint('a.\nb.\nc.\n');
    select(0, 6);
    key('Tab');
    check('a selection ending at a line start leaves that line', editor.getText(),
          '    a.\n    b.\nc.\n');
    key('z', { ctrlKey: true });
    check('undoing the shift is one step',
          await settles(() => editor.getText() === 'a.\nb.\nc.\n'), true);

    await paint('      x\n');
    select(7);
    key('Tab', { shiftKey: true });
    check('Shift-Tab goes back to the stop before', state(), '    x\n|5');

    await paint('foo :-\nbar.\n');
    select(7);
    key('Escape');
    key('Shift');
    check('Escape, then Tab, leaves the editor',
          [key('Tab', { shiftKey: true }), state()].join(' '), 'false foo :-\nbar.\n|7');
    check('the next Tab is the editor\'s again', key('Tab'), true);

    const enter = async (src) => {
      await paint(src);
      select(src.length);
      key('Enter');
      return state();
    };
    check('Enter keeps the indentation', await enter('    b,'), '    b,\n    |11');
    check('Enter after a neck goes one stop in', await enter('foo :-'), 'foo :-\n    |11');
    check('Enter after a grammar neck too', await enter('s -->'), 's -->\n    |10');
    check('Enter after a neck and a comment', await enter('foo :- % why'),
          'foo :- % why\n    |17');
    check('Enter after a full stop goes to the margin', await enter('    b.'), '    b.\n|7');
    check('a full stop in a comment does not end a clause', await enter('    % see.'),
          '    % see.\n    |15');
    check('a full stop in a quoted atom does not end a clause', await enter("    X = 'a.'"),
          "    X = 'a.'\n    |17");
    check('=.. is not a full stop', await enter('    T =..'), '    T =..\n    |14');
    check('a line of indentation alone is emptied', await enter('foo :-\n    '),
          'foo :-\n\n    |12');
    await paint('\nfoo.\n');
    select(0);
    key('Enter');
    check('Enter at the very start', state(), '\n\nfoo.\n|1');

    await paint('a.\n');
    select(3);
    const clip = new DataTransfer();
    clip.setData('text/plain', 'b :-\r\n    c.\r\n');
    const paste = new ClipboardEvent('paste', { clipboardData: clip, bubbles: true, cancelable: true });
    // A browser may make the event without the text it was given, and then
    // there is no paste for a script to check.
    if (paste.clipboardData?.getData('text/plain')) {
      program.dispatchEvent(paste);
      check('a pasted program keeps its lines', state(), 'a.\nb :-\n    c.\n|15');
    } else {
      emit('note: a scripted paste carries no text in this browser, so pasting is not checked\n', 'note');
    }

    // An edit made by code keeps the caret in sight, which the browser does
    // only for its own edits, and moves the scroll only when the caret would
    // leave the box. Measured on the text around the caret, not the way the
    // editor measures it.
    {
      const many = Array.from({ length: 80 }, (_, i) => `l${i}.`).join('\n') + '\n';
      const lineHeight = parseFloat(getComputedStyle(program).lineHeight);
      const box = () => {
        const r = program.getBoundingClientRect();
        const top = r.top + program.clientTop;
        return { top, bottom: top + program.clientHeight };
      };
      const rectOf = (s) => {
        const i = editor.getText().indexOf(s);
        const r = document.createRange();
        r.setStart(...point(i));
        r.setEnd(...point(i + s.length));
        return r.getBoundingClientRect();
      };
      const endOf = (s) => editor.getText().indexOf(s) + s.length;
      /** The bottom of the line box `n` lines below the line holding `s`: the
       *  text's box sits half the leading inside its line box. */
      const lineBottomBelow = (s, n) => {
        const r = rectOf(s);
        return r.bottom + (lineHeight - r.height) / 2 + n * lineHeight;
      };

      await paint(many);
      program.scrollTop = 0;
      select(endOf('l2.'));
      key('Enter');
      check('Enter inside the box does not scroll', program.scrollTop, 0);

      await paint(many);
      program.scrollTop = 0;
      let last = 0;
      while (lineBottomBelow(`l${last + 1}.`, 0) <= box().bottom) last++;
      select(endOf(`l${last}.`));
      key('Enter');
      // The caret is on the new empty line, the one below l<last>.
      const moved = program.scrollTop;
      check('Enter on the last visible line brings the new line into the box',
            moved > 0 && lineBottomBelow(`l${last}.`, 1) <= box().bottom + 0.5, true);
      check('and scrolls by no more than a line', moved <= Math.ceil(lineHeight) + 1, true);

      await paint(many);
      program.scrollTop = program.scrollHeight;
      const atEnd = program.scrollTop;
      select(many.length);
      key('Enter');
      // The text ended in a line feed, so the caret was on the empty line
      // below l79; the new line feed puts it one further down.
      check('Enter at the end of the text follows the new last line',
            program.scrollTop > atEnd && lineBottomBelow('l79.', 2) <= box().bottom + 0.5, true);
    }
  }

  await editor.setText('');

  // A query left waiting for its next solution does not survive a load: the
  // program it was asked of is being replaced.
  await session.start('member(X, [a,b,c]).');
  check('a query is open', (await session.next(80)).tag, session.SOLUTION);
  await session.consult('unrelated_fact(1).');
  check('loading a program ended it', (await session.next(80)).tag, session.FAILED);

  // --- the workspace, and that Prolog can actually see it -----------------
  await workspace.write('selftest_data.pl', 'from_a_file(yes).\n');
  check('file appears in the workspace', (await workspace.list()).includes('selftest_data.pl'), true);
  check('file reads back', await workspace.read('selftest_data.pl'), 'from_a_file(yes).\n');
  check('consulting a workspace file', await workspace.consultFile('selftest_data.pl'), null);
  check('its clauses are solvable', await solutions('from_a_file(X).'), 'X = yes');

  // Prolog's own file I/O writes into the same workspace — the point of putting
  // it on a real filesystem rather than a bag of strings.
  await solutions("open('written_by_prolog.txt', write, S), write(S, hello), close(S).");
  check('open/4 wrote into the workspace',
        await workspace.read('written_by_prolog.txt'), 'hello');

  // A bundle built on Windows names its files with a drive. The page has no
  // drives, but such a path is still absolute: it is not put under the
  // workspace.
  check('a path with a drive is absolute',
        await solutions("absolute_file_name('C:/lib/x.pl', A), absolute_file_name('d:\\\\y', B)."),
        "A = 'C:/lib/x.pl',\nB = 'd:\\\\y'");
  check('a relative path is under the workspace',
        /^A = '\/.+\/x\.pl'$/.test(await solutions("absolute_file_name('x.pl', A).")), true);

  check('delete removes it', await workspace.remove('written_by_prolog.txt'), null);
  check('and it is gone', (await workspace.list()).includes('written_by_prolog.txt'), false);

  // --- workspaces ---------------------------------------------------------
  // A workspace is a directory, so the claim worth checking is separation: one
  // workspace's files are not the other's, and deleting one takes its files.
  const home = workspace.active();
  const ws = 'selftest_ws';
  check('creating a workspace', await workspace.create(ws), null);
  check('it is listed', (await workspace.names()).includes(ws), true);

  check('switching to it', await workspace.setActive(ws), null);
  check('the other workspace\'s files are not here',
        (await workspace.list()).includes('selftest_data.pl'), false);
  await workspace.write('only_here.pl', 'here(yes).\n');

  // Prolog resolves relative paths against the ACTIVE workspace, so a consult
  // from here must find this file and not one of the same name elsewhere.
  check('consult resolves inside it', await workspace.consultFile('only_here.pl'), null);
  check('and it ran', await solutions('here(X).'), 'X = yes');

  check('back to where we were', await workspace.setActive(home), null);
  check('and its files are still there',
        (await workspace.list()).includes('selftest_data.pl'), true);
  check('the other workspace\'s file is not', (await workspace.list()).includes('only_here.pl'), false);

  check('deleting the workspace', await workspace.removeWorkspace(ws), null);
  check('it is gone', (await workspace.names()).includes(ws), false);
  check('the active one cannot be deleted',
        typeof (await workspace.removeWorkspace(home)), 'string');

  await workspace.remove('selftest_data.pl');

  // --- exporting ----------------------------------------------------------
  // The zip is built by the engine (it owns the filesystem) and crosses as
  // base64. Checking the header is enough to know it is a zip and not a
  // stringified something.
  await workspace.write('zipped.pl', 'in_the_zip(yes).\n');
  const zipped = await session.exports().WorkspaceZip();
  const zipBytes = atob(zipped);
  check('the export is a zip', zipBytes.slice(0, 2), 'PK');
  check('and it holds the file', zipBytes.includes('zipped.pl'), true);
  await workspace.remove('zipped.pl');

  // --- settings -----------------------------------------------------------
  // An envelope of another version is discarded rather than half-read. Done on
  // a copy: the real preferences are put back afterwards.
  const saved = localStorage.getItem('shumway.settings');
  try {
    // The stored theme is 'light' PRECISELY because the default is 'dark':
    // discarding and keeping must be distinguishable by the value that
    // survives, or the check proves nothing.
    localStorage.setItem('shumway.settings', JSON.stringify({ v: 0, theme: 'light' }));
    const fresh = settings.load();
    check('settings of another version are discarded', settings.wasDiscarded(), true);
    check('and the defaults are used', fresh.theme, 'dark');
    localStorage.setItem('shumway.settings', JSON.stringify({ v: settings.SETTINGS_VERSION, theme: 'light' }));
    check('a current envelope is kept', settings.load().theme, 'light');
    check('and nothing was discarded', settings.wasDiscarded(), false);
  } finally {
    if (saved === null) localStorage.removeItem('shumway.settings');
    else localStorage.setItem('shumway.settings', saved);
    settings.load();
  }

  // The mirror, both ways, through real storage: write a file, push it to OPFS,
  // erase it from the engine's filesystem, and pull it back. That is exactly
  // what a reload does, minus the reload — which a headless browser cannot be
  // made to perform reliably.
  if (workspace.persistent()) {
    await workspace.write('mirror_probe.pl', 'mirrored(yes).\n');
    const stored = await workspace.persist();
    if (!stored) {
      // A headless browser advertises origin-private storage and then never
      // answers. That is the harness, not the app — reported, not counted as a
      // failure, because the app's own behaviour (degrade, say so, carry on) is
      // exactly what happens here.
      emit(`note: storage unusable here — ${workspace.storageError()};`
         + ` mirror unverified in this environment\n`, 'note');
      await workspace.remove('mirror_probe.pl');
    } else {
      await workspace.remove('mirror_probe.pl');
      check('mirror: gone from memory', await workspace.read('mirror_probe.pl'), null);
      await workspace.restoreAll();
      check('mirror: restored from storage',
            await workspace.read('mirror_probe.pl'), 'mirrored(yes).\n');
      await workspace.remove('mirror_probe.pl');
      await workspace.persist();
    }
  }

  // --- sharing ------------------------------------------------------------
  const shared = 'p(1).\np(2).  % a comment with | and \\n in it\n';
  const packed = await session.shareFile('shared.pl', shared, 'p(X).');
  const unpacked = await session.shareDecode(packed);
  check('a file share says so', unpacked && unpacked.kind, 'file');
  check('it is labelled', unpacked && unpacked.label, 'shared.pl');
  check('share round-trips the program', unpacked && unpacked.files[0].text, shared);
  check('share round-trips the name', unpacked && unpacked.files[0].name, 'shared.pl');
  check('share round-trips the query', unpacked && unpacked.query, 'p(X).');
  check('share is url-safe', encodeURIComponent(packed), packed);
  check('a mangled link is rejected', await session.shareDecode('not a share'), null);

  // A workspace share carries every file in it, and says which workspace it was.
  await workspace.write('shared_a.pl', 'a(1).\n');
  await workspace.write('shared_b.pl', 'b(2).\n');
  const wsPacked = await session.shareWorkspace('a(X).');
  const wsShare = await session.shareDecode(wsPacked);
  check('a workspace share says so', wsShare && wsShare.kind, 'workspace');
  check('labelled with the workspace', wsShare && wsShare.label, workspace.active());
  const names = wsShare ? wsShare.files.map((f) => f.name) : [];
  check('it carries the files', names.includes('shared_a.pl') && names.includes('shared_b.pl'), true);
  await workspace.remove('shared_a.pl');
  await workspace.remove('shared_b.pl');

  // --- examples -------------------------------------------------------------
  // Every example must at least parse and load; one that does not is worse than
  // no example. (Their queries are exercised on the desktop REPL, where a wrong
  // answer is visible; here the point is that the files ship and consult.)
  for (const name of ['family.pl', 'boards.pl', 'zebra.pl', 'dcg.pl', 'tabling.pl', 'clpfd.pl']) {
    const source = await (await fetch('examples/' + name)).text();
    check(`example ${name} is served`, source.length > 0, true);
  }
  // A fresh engine per example is not available here, so two are consulted into
  // this one: the plain case, and the one that needs a library.
  check('example family.pl consults',
        await session.consult(await (await fetch('examples/family.pl')).text()), null);
  check('and answers', await solutions('ancestor(ana, W), W == beto.'), 'W = beto');

  // The library-dependent example names its library in a directive of its own,
  // so consulting it is enough — it does not depend on having arrived here by
  // a particular route. It used to, and came back from storage unloadable.
  check('example clpfd.pl consults',
        await session.consult(await (await fetch('examples/clpfd.pl')).text()), null);
  check('and its constraints hold', await solutions('X #> 3, X #< 7.'), 'X in 4..6');

  // boards.pl answers by DRAWING, so the drawing is what has to be checked: an
  // example that solves and prints nothing is half broken.
  check('example boards.pl consults',
        await session.consult(await (await fetch('examples/boards.pl')).text()), null);
  check('and queens answers',
        await solutions('\\+ \\+ (queens(6, Qs), Qs == [2,4,6,1,3,5]).'), 'true');
  const beforeBoard = out.textContent.length;
  await solutions('queens_show(6, _).');
  const board = out.textContent.slice(beforeBoard);
  check('and draws the queens board', board.includes('♛') && board.includes('┌───┬'), true);
  const beforeGrid = out.textContent.length;
  await solutions('sudoku_show(easy).');
  check('and solves the sudoku',
        out.textContent.slice(beforeGrid).includes('│ 5 3 4 │'), true);

  // --- libraries ------------------------------------------------------------
  // Importing a collection compiles forty libraries nobody asked about, one at
  // a time. Two claims here: none of that reaches the terminal, and a library
  // that will not compile SAYS SO in the list, because that is where someone
  // goes looking for a library to use.
  {
    const collection = 'selftest_libs';
    await libraries.remove(collection);            // a previous run's leftovers
    check('a collection is created', await libraries.create(collection, ''), null);
    await libraries.write(collection, 'lib_good.pl',
                          ':- module(lib_good, [g/1]).\ng(1).\n');
    await libraries.write(collection, 'lib_broken.pl',
                          ':- module(lib_broken, [b/1]).\nb(1) :- .\n');
    await libraries.write(collection, 'lib_noisy.pl',
                          ':- module(lib_noisy, [n/1]).\n:- no_such_directive(x).\nn(1).\n');

    // All three first, with nothing of our own in between: what is measured
    // here is what the COMPILES put in the transcript.
    const before = out.textContent.length;
    const good = await libraries.compile(collection, 'lib_good');
    const broke = await libraries.compile(collection, 'lib_broken');
    const noisy = await libraries.compile(collection, 'lib_noisy');
    const said = out.textContent.slice(before);

    check('a good library compiles', good, null);
    check('a broken one reports one line', typeof broke === 'string' && !broke.includes('\n'), true);
    check('a noisy one still compiles', noisy, null);
    // THE point of the whole arrangement: compiling libraries the user only
    // imported must not write into what the user is reading.
    check('compiling says nothing in the terminal', said, '');

    const listed = Object.fromEntries(
      (await libraries.entries(collection)).map((e) => [e.name, e]));
    check('the good one reads as compiled', listed.lib_good?.state, 'compiled');
    check('and carries no note', listed.lib_good?.note, null);
    check('the broken one is marked', listed.lib_broken?.state, 'failed');
    check('with a reason to show', (listed.lib_broken?.note ?? '').length > 0, true);
    check('the noisy one compiled', listed.lib_noisy?.state, 'compiled');
    check('but is marked as having warned', (listed.lib_noisy?.note ?? '').includes('warning'), true);
    check('the detail is kept', (await libraries.diagnostic(collection, 'lib_broken'))
                                 .startsWith('failed\n'), true);

    // Fixed, and the mark goes: the record describes the LAST compile.
    await libraries.write(collection, 'lib_broken.pl',
                          ':- module(lib_broken, [b/1]).\nb(1).\n');
    check('recompiling clears it', await libraries.compile(collection, 'lib_broken'), null);
    const again = (await libraries.entries(collection)).find((e) => e.name === 'lib_broken');
    check('and the list agrees', `${again?.state} ${again?.note}`, 'compiled null');

    await libraries.remove(collection);
  }

  // A folder from this computer brings each library compiled ahead beside its
  // source, as an archive does: the library is compiled the moment it lands,
  // and loads from its bundle. Of another format (ADR-076), one the page
  // compiled compiles from its source when it is used; one that cannot be
  // built again is refused, with the reason, and its source is not compiled
  // in its place.
  {
    const made = 'selftest_ahead_src';
    const collection = 'selftest_ahead';
    for (const c of [made, collection]) { await libraries.remove(c); await libraries.forget(c); }
    const text = ':- module(lib_ahead, [ahead/1]).\nahead(42).\n';
    await libraries.create(made, '');
    await libraries.write(made, 'lib_ahead.pl', text);
    check('a library to bring is compiled', await libraries.compile(made, 'lib_ahead'), null);
    const base64 = await session.exports().LibraryBundle(made, 'lib_ahead');
    const bytes = Uint8Array.from(atob(base64), (c) => c.charCodeAt(0));
    const paged = ':- module(lib_paged, [paged/1]).\npaged(8).\n';
    await libraries.write(made, 'lib_paged.pl', paged);
    check('and one more', await libraries.compile(made, 'lib_paged'), null);
    // Of another format: the stamp after the magic and the version.
    const pagedBytes = Uint8Array.from(atob(await session.exports().LibraryBundle(made, 'lib_paged')),
                                       (c) => c.charCodeAt(0));
    pagedBytes[8] ^= 0xFF;
    // Of a version before bundles said how they were built.
    const oldBytes = bytes.slice();
    oldBytes[4] = 6;
    await libraries.remove(made);
    await libraries.forget(made);

    const files = await libraries.folderFiles([
      { path: 'lib_ahead.pl', file: new Blob([text]) },
      { path: 'lib_ahead.shum', file: new Blob([bytes]) },
      { path: 'lib_stale.pl', file: new Blob([':- module(lib_stale, [stale/1]).\nstale(7).\n']) },
      { path: 'lib_stale.shum', file: new Blob([oldBytes]) },
      { path: 'lib_paged.pl', file: new Blob([paged]) },
      { path: 'lib_paged.shum', file: new Blob([pagedBytes]) },
      { path: 'README.md', file: new Blob(['not a library']) },
    ]);
    check('the folder gives its sources and its bundles',
          files.map((f) => `${f.path}:${libraries.compiledAhead(f)}`).join(' '),
          'lib_ahead.pl:false lib_ahead.shum:true lib_stale.pl:false lib_stale.shum:true '
          + 'lib_paged.pl:false lib_paged.shum:true');
    check('and it imports', await libraries.importFolder(collection, '', files), null);
    const entries = await libraries.entries(collection);
    const listed = Object.fromEntries(entries.map((e) => [e.name, e.state]));
    check('the library it brought compiled is compiled', listed.lib_ahead, 'compiled');
    check('one the page compiled, of another format, compiles from its source', listed.lib_paged, 'source');
    check('one that cannot be built again is refused', listed.lib_stale, 'refused');
    check('and the list says why',
          (entries.find((e) => e.name === 'lib_stale')?.note ?? '').includes('said how they were built'), true);
    check('and the first loads from its bundle',
          await solutions('use_module(library(lib_ahead)), ahead(X).'), 'X = 42');
    check('the second from its source',
          await solutions('use_module(library(lib_paged)), paged(X).'), 'X = 8');
    // Its load warns, with the reason its diagnostic keeps.
    await solutions('use_module(library(lib_stale)).');
    check('and the third does not load, nor its source in its place',
          await solutions('catch(stale(X), _, fail).'), '');
    check('and its diagnostic says why',
          (await libraries.diagnostic(collection, 'lib_stale')).includes('said how they were built'), true);
    await libraries.remove(collection);
    await libraries.forget(collection);

    // Picked file by file, the same files make the same collection, named
    // after its source.
    const loose = await libraries.collectionOfFiles([
      new File([text], 'lib_ahead.pl'), new File([bytes], 'lib_ahead.shum')]);
    check('files picked together make a collection',
          `${loose.name}: ${loose.files.map((f) => `${f.path}:${libraries.compiledAhead(f)}`).join(' ')}`,
          'lib_ahead: lib_ahead.pl:false lib_ahead.shum:true');
    const refused = async (chosen) => {
      try { await libraries.collectionOfFiles(chosen); return 'taken'; }
      catch (ex) { return ex.message; }
    };
    check('an archive with other files is refused',
          await refused([new File([bytes], 'a.tar.gz'), new File([text], 'lib_ahead.pl')]),
          'pick one archive, or the files of a collection, not both');

    // A bundle may come alone. It is listed as compiled with no source, and
    // it loads; one of another format alone could not, and is refused.
    const alone = await libraries.collectionOfFiles([new File([bytes], 'lib_ahead.shum')]);
    check('a bundle alone makes a collection', `${alone.name}: ${alone.files.length}`, 'lib_ahead: 1');
    check('and this engine reads it', libraries.unreadable(alone.files).join(' '), '');
    check('and it imports', await libraries.importFolder(collection, '', alone.files), null);
    check('it is listed as compiled, with no source',
          (await libraries.entries(collection)).map((e) => `${e.name} ${e.state} ${e.compiled} ${e.source}`).join(' | '),
          'lib_ahead bundle true false');
    check('no source is made up for it', await libraries.read(collection, 'lib_ahead.pl'), null);
    check('and it loads',
          await solutions('use_module(library(lib_ahead)), ahead(X).'), 'X = 42');
    await libraries.remove(collection);
    await libraries.forget(collection);
    const staleAlone = await libraries.collectionOfFiles([new File([new Uint8Array(32)], 'lib_old.shum')]);
    check('one this engine cannot read, alone, is named',
          libraries.unreadable(staleAlone.files).join(' '), 'lib_old.shum');
    check('but not with its source',
          libraries.unreadable((await libraries.collectionOfFiles([
            new File([new Uint8Array(32)], 'lib_old.shum'), new File([text], 'lib_old.pl')])).files).join(' '), '');
    check('one of another format a page compiled, alone, is named too',
          libraries.unreadable((await libraries.collectionOfFiles([
            new File([pagedBytes], 'lib_paged.shum')])).files).join(' '), 'lib_paged.shum');
  }

  // --- the file bar ---------------------------------------------------------
  // It is ONE row however many files there are. A wrapping list of forty chips
  // pushes the editor off the screen, and the editor is what you came for.
  {
    const strip = document.getElementById('files');
    const kept = [...strip.children];
    const filler = (i) => Object.assign(document.createElement('button'),
      { type: 'button', className: 'file', textContent: `filler_${i}.pl` });

    strip.replaceChildren(filler(0));
    const oneRow = strip.clientHeight;
    for (let i = 1; i < 40; i++) strip.append(filler(i));
    check('forty files stay one row', strip.clientHeight, oneRow);
    check('and the strip scrolls instead', strip.scrollWidth > strip.clientWidth, true);

    // The arrows are the visible affordance for that scrolling, and they show
    // up only when there IS something past the edge. Resize is what main.js
    // listens to, so this drives the real wiring rather than a copy of it.
    const right = document.getElementById('files-right');
    window.dispatchEvent(new Event('resize'));
    check('and the arrows appear', right.hidden, false);
    check('the left one is spent at the start',
          document.getElementById('files-left').disabled, true);

    strip.replaceChildren(...kept);
    window.dispatchEvent(new Event('resize'));
    check('a few files need no arrows', right.hidden, true);
  }

  // Creating and deleting a file, through the buttons and their dialogs — the
  // path a person takes, including the confirmation that stands between them
  // and losing a file.
  {
    const closed = (dialog) =>
      new Promise((resolve) => dialog.addEventListener('close', resolve, { once: true }));
    const promptDialog = document.getElementById('prompt-dialog');
    const confirmDialog = document.getElementById('confirm');
    const press = (root, label) =>
      [...root.querySelectorAll('button')].find((b) => b.textContent === label)?.click();
    // The handlers keep working after the dialog closes (they await storage),
    // so wait for the RESULT rather than for a fixed number of turns.
    const until = async (holds, ms = 5000) => {
      const stop = performance.now() + ms;
      do {
        if (await holds()) return true;
        await new Promise((resolve) => setTimeout(resolve, 20));
      } while (performance.now() < stop);
      return false;
    };
    const open = () => document.querySelector('#files .file.current')?.textContent ?? '';

    document.getElementById('new-file').click();
    document.getElementById('prompt-input').value = 'selftest_doomed.pl';
    press(promptDialog, 'Create');
    await closed(promptDialog);
    check('the new file exists',
          await until(async () => (await workspace.list()).includes('selftest_doomed.pl')), true);
    check('and it is the one open',
          await until(() => open() === 'selftest_doomed.pl'), true);

    document.getElementById('delete-file').click();
    check('deleting asks first', await until(() => confirmDialog.open), true);
    press(document.getElementById('confirm-actions'), 'Delete');
    await closed(confirmDialog);
    check('and then it is gone',
          await until(async () => !(await workspace.list()).includes('selftest_doomed.pl')), true);
    check('leaving another file open',
          await until(async () => (await workspace.list()).includes(open())), true);

    // A file that is not a Prolog source is in the workspace like any other,
    // and Consult is off while it is on screen: a query loads it its own way.
    const consultButton = document.getElementById('consult');
    check('Consult is on for a Prolog source', consultButton.disabled, false);
    document.getElementById('new-file').click();
    document.getElementById('prompt-input').value = 'selftest_other.lgt';
    press(promptDialog, 'Create');
    await closed(promptDialog);
    check('a file of another language opens',
          await until(() => open() === 'selftest_other.lgt'), true);
    check('and Consult is off for it', await until(() => consultButton.disabled), true);
    document.getElementById('delete-file').click();
    await until(() => confirmDialog.open);
    press(document.getElementById('confirm-actions'), 'Delete');
    await closed(confirmDialog);
    check('and on again for the file after it',
          await until(async () => !(await workspace.list()).includes('selftest_other.lgt')
                                  && !consultButton.disabled), true);

    // A library source opens beside the workspace's files and stays there: a
    // chip to come back to, several at once, and the button closes it instead
    // of deleting anything. An edit is stored on the way out; a source that
    // was only looked at is not written at all.
    const collection = 'selftest_srcs';
    await libraries.remove(collection);
    await libraries.forget(collection);
    await libraries.create(collection, '');
    await libraries.write(collection, 'src_a.pl', 'a(1).\n');
    await libraries.write(collection, 'src_b.pl', 'b(1).\n');
    const home = open();
    const a = `library(${collection}) src_a.pl`;
    const b = `library(${collection}) src_b.pl`;
    const chip = (text) =>
      [...document.querySelectorAll('#files .file')].find((c) => c.textContent === text);
    const libChips = () =>
      [...document.querySelectorAll('#files .file.lib')].map((c) => c.textContent)
        .filter((t) => t === a || t === b);
    const button = () => document.getElementById('delete-file').textContent;
    const librariesDialog = document.getElementById('libraries-dialog');
    const fromDialog = async (library) => {
      document.getElementById('libraries').click();
      await until(() => librariesDialog.open && [...librariesDialog.querySelectorAll('button')]
        .some((x) => x.textContent === `library(${library})`));
      press(librariesDialog, `library(${library})`);
    };
    // What OPFS holds of one source, or null.
    const stored = async (file) => {
      try {
        const src = await (await (await (await navigator.storage.getDirectory())
          .getDirectoryHandle('libraries')).getDirectoryHandle(collection))
          .getDirectoryHandle('src');
        return await (await (await src.getFileHandle(file)).getFile()).text();
      } catch { return null; }
    };

    await fromDialog('src_a');
    check('a library source opens', await until(() => open() === a), true);
    check('and the button closes it', button(), 'Close file');
    await fromDialog('src_b');
    check('a second one opens beside it', await until(() => open() === b), true);
    check('both have chips', libChips().length, 2);

    chip(home).click();
    check('a workspace file opens again', await until(() => open() === home), true);
    check('the library sources keep their chips', libChips().length, 2);
    check('and the button deletes again', button(), 'Delete file');

    chip(a).click();
    check('a chip brings its source back',
          await until(() => open() === a && editor.getText().includes('a(1).')), true);
    await editor.setText('a(2).\n');
    chip(home).click();
    check('an edit is saved on the way out', await until(async () =>
      (await libraries.read(collection, 'src_a.pl'))?.includes('a(2).') ?? false), true);
    if (libraries.persistent()) {
      check('and stored', await until(async () =>
        (await stored('src_a.pl'))?.includes('a(2).') ?? false), true);
      check('a source only looked at is not written', await stored('src_b.pl'), null);
    }

    chip(b).click();
    await until(() => open() === b);
    chip(a).click();
    await until(() => open() === a);
    document.getElementById('delete-file').click();
    check('closing goes back to the file before', await until(() => open() === b), true);
    check('and takes its chip away', libChips().includes(a), false);
    check('without asking', confirmDialog.open, false);
    check('the file stays in its library',
          (await libraries.read(collection, 'src_a.pl'))?.includes('a(2).') ?? false, true);
    document.getElementById('delete-file').click();
    check('the last one goes back to the workspace', await until(() => open() === home), true);
    check('nothing is left open for a reload',
          JSON.stringify(settings.get().libraryFiles), '[]');

    await libraries.remove(collection);
    await libraries.forget(collection);
  }

  // --- keeping the examples current ------------------------------------------
  // A corrected example has to reach a profile that already has the old one,
  // and a file someone edited must never be written over. The baseline is what
  // this profile was last given, so both cases come down to comparing the local
  // copy against it. The served files cannot be changed from inside the page,
  // so the OLD version is planted here instead, baseline and all.
  {
    const name = 'family.pl';
    const was = workspace.active();
    const baseline = async (text) => settings.update(
      { exampleHashes: { ...(settings.get().exampleHashes ?? {}),
                         [name]: await workspace.fingerprint(text) } });

    await workspace.setActive('examples');
    const shipped = await workspace.read(name);

    // Untouched: the local copy IS the baseline, and what ships differs from
    // it, so the newer one lands.
    const old = '% an older version of this example\n';
    await workspace.write(name, old);
    await baseline(old);
    await workspace.seedExamples(true);
    await workspace.setActive('examples');
    check('an untouched example is brought up to date', await workspace.read(name), shipped);

    // Edited: the local copy differs from the baseline, so it survives
    // whatever ships, now and later.
    const mine = '% mine, do not touch\n';
    await workspace.write(name, mine);
    await baseline(old);
    await workspace.seedExamples(true);
    await workspace.setActive('examples');
    check('an edited example is left alone', await workspace.read(name), mine);

    // Put the workspace back the way it was found.
    await workspace.write(name, shipped);
    await baseline(shipped);
    await workspace.persist();
    await workspace.setActive(was);
  }

  // --- offline ---------------------------------------------------------------
  // ONE visit has to be enough. The worker caches what passes through it, and
  // the assets of the load that INSTALLED it never did — so where the server
  // sends the isolation headers itself and there is no first-visit reload, the
  // cache held four entries and going offline did not boot. main.js asks for
  // them again once the worker is in charge; this is that, from the outside.
  if ('serviceWorker' in navigator && navigator.serviceWorker.controller) {
    const entries = async () => {
      let n = 0;
      for (const name of await caches.keys())
        n += (await (await caches.open(name)).keys()).length;
      return n;
    };
    const stop = performance.now() + 30000;
    let filled = 0;
    do {
      filled = await entries();
      if (filled > 20) break;
      await new Promise((resolve) => setTimeout(resolve, 250));
    } while (performance.now() < stop);
    check('one visit fills the offline cache', filled > 20, true);
    check('including the runtime itself',
          (await (await caches.open((await caches.keys())[0])).keys())
            .some((r) => r.url.includes('/_framework/')), true);
  } else {
    emit('note: no service worker here, so the offline cache is not checked\n', 'note');
  }

  // --- debug (spike) --------------------------------------------------------
  // The whole loop, without a human: enable → consult debuggable → breakpoint
  // → run → the stop event arrives while the query's promise stays pending →
  // frames carry variables → resume → the query answers. Last, because enable
  // restarts the engine (debuggability is decided at compile time).
  {
    check('debug enable', await session.debugEnable(), null);
    // 1: dbg_run(Out) :-   2: dbg_mark(X),   3: Out = X.   4: dbg_mark(1).
    check('debug consult', await session.consult(
      'dbg_run(Out) :-\n    dbg_mark(X),\n    Out = X.\ndbg_mark(1).\n'), null);
    // Line 3: at that goal dbg_mark has already exited, so X is 1 — the stop
    // can prove the frame carries VALUES, not just names.
    check('breakpoint binds', await session.debugBreakpoint('<string>', 3, true), null);

    let stop = null;
    const stopped = new Promise((resolve) => {
      window.shumwayDebug.onStop = (s) => { stop = s; resolve('stopped'); };
    });
    const answer = solutions('dbg_run(Out).');   // deliberately NOT awaited yet
    const arrived = await Promise.race([
      stopped, new Promise((r) => setTimeout(() => r('timeout'), 15000))]);
    window.shumwayDebug.onStop = null;

    check('the stop event arrives', arrived, 'stopped');
    if (stop) {
      check('stopped at the breakpoint', `${stop.reason} ${stop.file}:${stop.line}`,
            'breakpoint <string>:3');
      const top = stop.frames.find((f) => f.name === 'dbg_run');
      check('the caller is on the stack', top ? `${top.name}/${top.arity}` : '(missing)',
            'dbg_run/1');
      check('its variables are visible',
            top && top.vars.some((v) => v.value === '1'), true);
      // The Immediate window, engine-side: a goal naming a frame variable
      // evaluates against the frame's CURRENT value (X is 1 here).
      check('evaluate against the frame', await session.debugEvaluate(0, 'X =:= 1.'), 'true');
      check('evaluate binds a copy', await session.debugEvaluate(0, 'Y = X.'), 'Y = 1');
      check('frames re-capture while stopped',
            (await session.debugFrames())?.frames.length > 0, true);
      check('resume wakes the search', await session.debugResume('continue'), true);
      check('and the query answers', await answer, 'Out = 1');
    }
    // A fresh, non-debug engine for whatever runs after this file. Cancel
    // first: it is ungated and wakes a stop, so even a query left stopped by
    // a failed check cannot leave the engine gate held against the reset.
    await session.cancel();
    await session.resetEngine();
  }

  // --- debug view docks -----------------------------------------------------
  // Pure page behaviour, no engine involved: the ⇄ button re-homes a view's
  // BUTTON and PANEL into the other dock, an emptied dock collapses (.empty),
  // and sending the view back restores the single-dock default.
  {
    const left = document.getElementById('debug-tabs-left');
    const right = document.getElementById('debug-tabs');
    check('left dock starts empty', left.classList.contains('empty'), true);
    right.querySelector('[data-tab="tab-locals"]').click();       // make Locals current
    right.querySelector('.tab-move').click();                     // send it left
    check('locals moved to the left dock', !!left.querySelector('#tab-locals'), true);
    check('left dock now shows', left.classList.contains('empty'), false);
    check('locals panel is visible there',
          left.querySelector('#tab-locals').hidden, false);
    check('the stack stays on the right', !!right.querySelector('#tab-stack'), true);
    left.querySelector('.tab-move').click();                      // send it back
    check('left dock collapses again', left.classList.contains('empty'), true);
    check('locals is home again', !!right.querySelector('#tab-locals'), true);
  }

  // --- resizable seams ------------------------------------------------------
  // Synthetic pointer drags against the real handlers: the pane splitter and a
  // dock handle resize by dragging, the shares persist (settings.layout), and
  // a double-click gives the default back. Geometry under a REAL pointer is
  // the visual harness's job; this checks the wiring.
  {
    const drag = (el, from, to) => {
      const ev = (type, p) => new PointerEvent(type,
        { bubbles: true, pointerId: 1, clientX: p.x, clientY: p.y });
      el.dispatchEvent(ev('pointerdown', from));
      el.dispatchEvent(ev('pointermove', to));
      el.dispatchEvent(ev('pointerup', to));
    };
    const panes = document.querySelector('.panes');
    const splitter = document.getElementById('split-panes');
    const r = panes.getBoundingClientRect();
    drag(splitter, { x: r.left + r.width * 0.5, y: r.top + 50 },
                   { x: r.left + r.width * 0.65, y: r.top + 50 });
    check('dragging the splitter sets the split',
          panes.style.getPropertyValue('--split') !== '', true);
    check('and the split persists', typeof settings.get().layout?.split, 'number');
    splitter.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    check('double-click restores the default split',
          panes.style.getPropertyValue('--split'), '');
    check('and clears what was stored', settings.get().layout?.split ?? null, null);

    const dock = document.getElementById('debug-tabs');
    const handle = dock.querySelector('.dock-resize');
    const d = dock.getBoundingClientRect();
    drag(handle, { x: d.left + 40, y: d.top }, { x: d.left + 40, y: d.top - 80 });
    check('dragging a dock handle sets its height', dock.style.flexBasis !== '', true);
    check('and the height persists', typeof settings.get().layout?.rdock, 'number');
    handle.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    check('double-click restores the dock default', dock.style.flexBasis, '');
  }

  // --- reopening a file the picker brought in ------------------------------
  // The picker itself needs a human, but everything it decides does not: these
  // hand acceptFiles the files a picker would have read. What is checked is
  // that only a file with something to lose asks a question.
  {
    const name = 'selftest_reopen.pl';
    const asked = [];
    const answer = (yes) => async (n) => { asked.push(n); return yes; };

    await workspace.remove(name);
    let got = await workspace.acceptFiles([{ name, text: 'a(1).\n' }], answer(false));
    check('a file that is not here yet arrives unasked',
          JSON.stringify([got[0].kept, asked.length]), '[false,0]');
    check('and holds what was picked', await workspace.read(name), 'a(1).\n');

    got = await workspace.acceptFiles([{ name, text: 'a(1).\n' }], answer(false));
    check('reopening the same text asks nothing', asked.length, 0);
    check('and keeps nothing back', got[0].kept, false);

    got = await workspace.acceptFiles([{ name, text: 'a(1).\r\n' }], answer(false));
    check('line endings alone are not a difference', asked.length, 0);

    got = await workspace.acceptFiles([{ name, text: 'a(2).\n' }], answer(false));
    check('different text asks, and Keep mine keeps mine',
          JSON.stringify([asked, got[0].kept]), `[["${name}"],true]`);
    check('so the workspace copy is untouched', await workspace.read(name), 'a(1).\n');

    got = await workspace.acceptFiles([{ name, text: 'a(2).\n' }], answer(true));
    check('and Replace replaces', await workspace.read(name), 'a(2).\n');
    check('reporting that nothing was kept back', got[0].kept, false);

    await workspace.remove(name);
    await workspace.persist();
  }

  // --- Open saves the buffer before it opens the picker ---------------------
  // The reported bug: it saved AFTER the picker returned, so reopening the file
  // you were editing wrote your stale buffer back over what had just arrived —
  // and deleting the file first was the only way to bring it in. Driving the
  // real button needs a picker, so one is stood in.
  {
    const name = 'selftest_picked.pl';
    const realPicker = window.showOpenFilePicker;
    const picks = (text) => async () => [{
      getFile: async () => ({ name, text: async () => text }),
    }];
    const dismisses = async () => {
      const ex = new Error('dismissed');
      ex.name = 'AbortError';
      throw ex;
    };
    const confirmDialog = document.getElementById('confirm');
    const press = (root, label) =>
      [...root.querySelectorAll('button')].find((b) => b.textContent === label)?.click();
    const answer = (label) => press(document.getElementById('confirm-actions'), label);
    const until = async (holds, ms = 5000) => {
      const stop = performance.now() + ms;
      do {
        if (await holds()) return true;
        await new Promise((resolve) => setTimeout(resolve, 20));
      } while (performance.now() < stop);
      return false;
    };
    const holds = (text) => until(async () => (await workspace.read(name)) === text);

    try {
      document.getElementById('new-file').click();
      document.getElementById('prompt-input').value = name;
      press(document.getElementById('prompt-dialog'), 'Create');
      check('the file to reopen is the one open',
            await until(() =>
              document.querySelector('#files .file.current')?.textContent === name), true);

      window.showOpenFilePicker = dismisses;
      await editor.setText('typed(1).\n');
      document.getElementById('open-file').click();
      check('dismissing the picker still saves what you typed',
            await holds('typed(1).\n'), true);

      window.showOpenFilePicker = picks('picked(2).\n');
      await editor.setText('typed(3).\n');
      document.getElementById('open-file').click();
      check('reopening the file being edited asks', await until(() => confirmDialog.open), true);
      answer('Replace');
      check('and Replace wins over the buffer that was open',
            await holds('picked(2).\n'), true);
      check('which is what the editor then shows',
            await until(() => editor.getText() === 'picked(2).\n'), true);

      window.showOpenFilePicker = picks('picked(4).\n');
      await editor.setText('typed(5).\n');
      document.getElementById('open-file').click();
      check('the reopen asks again', await until(() => confirmDialog.open), true);
      answer('Keep mine');
      check('and Keep mine keeps what was typed, saved before the picker opened',
            await until(async () => editor.getText() === 'typed(5).\n'
                                 && (await workspace.read(name)) === 'typed(5).\n'), true);
    } finally {
      window.showOpenFilePicker = realPicker;
    }

    document.getElementById('delete-file').click();
    await until(() => confirmDialog.open);
    answer('Delete');
    check('and the file is gone again',
          await until(async () => !(await workspace.list()).includes(name)), true);
  }

  // The wasm tier's runtime switch, end to end on the LIVE session engine:
  // attach at threshold 1, run something hot, and the status must show it
  // promoted — and keep answering exactly what Tier-0 answered above.
  {
    const on = await session.exports().JitCompileControl('1');
    // Threshold 1 is the batch mode, which answers "jit_compile: all -- ...".
    const attached = on.includes('attached') || on.includes('threshold=1')
                     || on.includes('jit_compile: all');
    check('jit_compile attaches', attached
          || on.includes('capability is off'), true);
    if (attached) {
      await session.consult(
        'wloop(0).  wloop(N) :- N > 0, N1 is N - 1, wloop(N1).');
      // Batch mode compiles at the boundary the page ticks after a consult.
      await session.exports().JitCompileAllTick();
      check('promoted code still answers', await solutions('wloop(50000).'), 'true');
      // A table filled by the query that reads it has no snapshot: the module
      // reads the engine's own fact table, where it is and after it grew.
      await session.consult(
        ':- dynamic(wfact/2).\n'
        + 'wfill(N, N) :- !.\n'
        + 'wfill(I, N) :- I1 is I + 1, assertz(wfact(I1, I1)), wfill(I1, N).\n'
        + 'wsum(0, S, S) :- !.\n'
        + 'wsum(N, S0, S) :- wfact(N, V), S1 is S0 + V, N1 is N - 1, wsum(N1, S1, S).');
      await session.exports().JitCompileAllTick();
      check('a table filled by its query is read from a module',
            await solutions('wfill(0, 300), wsum(300, 0, A), wfill(300, 900), wsum(900, 0, B).'),
            'A = 45150,\nB = 405450');
      // A call with several rows goes on over them from the module, in a
      // table that grew since the call before.
      await session.consult(
        ':- dynamic(wrow/2).\n'
        + 'wput(N, N) :- !.\n'
        + 'wput(I, N) :- I1 is I + 1, K is I1 mod 10, assertz(wrow(K, I1)), wput(I1, N).\n'
        + 'wtop(K, Min, V) :- wrow(K, V), V > Min, !.');
      await session.exports().JitCompileAllTick();
      check('the rows of a key are followed from a module',
            await solutions('wput(0, 300), wtop(3, 250, A), wtop(4, 250, B), wput(300, 900), wtop(7, 880, C).'),
            'A = 253,\nB = 254,\nC = 887');
      // Rows with structures, lists and floats: a term of the call with
      // variables is unified with the row's, and a call keyed by its functor
      // goes over the rows.
      await session.consult(
        ':- dynamic(wterm/2).\n'
        + 'wtfill(N, N) :- !.\n'
        + 'wtfill(I, N) :- I1 is I + 1, W is I1 * 0.5, assertz(wterm(I1, p(I1, [a, W]))), wtfill(I1, N).\n'
        + 'wtsum(0, S, S) :- !.\n'
        + 'wtsum(N, S0, S) :- wterm(N, p(K, [_, W])), S1 is S0 + K + W, N1 is N - 1, wtsum(N1, S1, S).\n'
        + 'wtall(K, L) :- findall(N, wterm(N, p(K, _)), L).');
      await session.exports().JitCompileAllTick();
      check('rows with terms are read from a module',
            await solutions('wtfill(0, 300), wtsum(300, 0, A), wtfill(300, 900), wtsum(900, 0, B), wtall(7, L), wtall(7, M).'),
            'A = 67725.0,\nB = 608175.0,\nL = M,\nM = [7]');
      // Facts beside a rule: a call whose first clause is a fact is answered
      // from the table, and the rule is tried in its place in clause order.
      await session.consult(
        ':- dynamic(wrule/2).\n'
        + 'wrfill(N, N) :- !.\n'
        + 'wrfill(I, N) :- I1 is I + 1, assertz(wrule(I1, I1)), wrfill(I1, N).\n'
        + 'wrsum(0, S, S) :- !.\n'
        + 'wrsum(N, S0, S) :- wrule(N, V), !, S1 is S0 + V, N1 is N - 1, wrsum(N1, S1, S).\n'
        + 'wrall(K, L) :- findall(V, wrule(K, V), L).');
      await session.exports().JitCompileAllTick();
      check('facts beside a rule are read from a module',
            await solutions('wrfill(0, 300), assertz((wrule(K, big) :- K > 250)), wrsum(300, 0, A), wrall(7, L), wrall(260, M).'),
            'A = 45150,\nL = [7],\nM = [260, big]');
      const status = await session.exports().JitCompileControl('status');
      check('jit_compile status shows a promotion',
            /promoted \([1-9]/.test(status), true);
      // The first line of the page names the tier from the same place.
      check('the tier is named Tier-1', await session.tierName(), 'Tier-1 WebAssembly');
      // The form: the program is built again as continuation functions, and
      // answers as before; nocps builds it back.
      check('jit_compile(cps) answers',
            (await session.exports().JitCompileControl('cps')).includes('continuation functions'), true);
      check('the tier names the form', await session.tierName(),
            'Tier-1 WebAssembly, continuation functions');
      check('continuation functions still answer', await solutions('wloop(50000).'), 'true');
      check('jit_compile(nocps) answers',
            (await session.exports().JitCompileControl('nocps')).includes('partitions'), true);
      check('the default form is named again', await session.tierName(), 'Tier-1 WebAssembly');
      check('jit_compile off answers',
            (await session.exports().JitCompileControl('off')).includes('off'), true);
      check('off names the interpreter', await session.tierName(), 'Tier-0 interpreter');
    }
  }

  // A browser has no sockets and cannot start programs. Each predicate says so, rather
  // than a missing program, a quiet failure or a .NET exception.
  check('the network libraries load', await solutions(
    'use_module(library(sockets)), use_module(library(tls)), use_module(library(process)).'), 'true');
  for (const goal of [
    "socket_client_open('127.0.0.1':1, _, [])", "socket_server_open('127.0.0.1':_, _)",
    "socket_server_open('127.0.0.1':_, _, [])", 'socket_server_accept(x, _, _, [])',
    'socket_server_close(x)', 'socket_shutdown(x, write)', 'socket_select([], _, [], _, [], _, 0)',
    'current_host(_)', 'current_hostname(_)',
    'udp_socket(_)', 'udp_socket(_, [])', 'udp_bind(x, 1)', "udp_send(x, a, '127.0.0.1':1, [])",
    'udp_receive(x, _, _, [])', 'udp_close(x)',
    'tls_client_context(_, [])', 'tls_server_context(_, [])',
    'tls_client_negotiate(x, y, _)', 'tls_server_negotiate(x, y, _)',
    'process_create(path(ls), [], [])', "process_create('/bin/ls', [], [])",
    'process_wait(x, _)', 'process_wait(x, _, [])', 'process_kill(x)', 'process_kill(x, 9)',
    'process_group_kill(x)', 'process_group_kill(x, 9)', 'process_release(x)',
    'process_id(_)', 'process_id(x, _)', 'process_which(ls, _)',
    'shell(ls)', 'shell(ls, _)',
  ]) {
    check(`in a browser ${goal} refuses`, await solutions(
      `catch((${goal}, R = ran), error(system_error(_), _), R = refused).`), 'R = refused');
  }
  check('in a browser is_process/1 fails', await solutions('is_process(x).'), '');

  // Persistence is reported rather than assumed: a browser may refuse storage,
  // and the session must still work when it does.
  emit(`note: origin-private storage ${workspace.persistent() ? 'available' : 'UNAVAILABLE'}`
     + `, file pickers ${workspace.canPickFiles() ? 'available' : 'unavailable (download fallback)'}\n`,
       'note');

  emit(`--- selftest ${failures === 0 ? 'passed' : failures + ' FAILED'} ---\n`,
       failures === 0 ? 'note' : 'error');
}
