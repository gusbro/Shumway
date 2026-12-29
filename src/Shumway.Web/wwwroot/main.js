// WebShumway's front end: a Prolog top level in the page.
//
// The interaction is the one every Prolog top level has, and the reason the
// engine hands back solutions one at a time: show a solution, then wait to be
// asked for the next. Here `;` (or space) asks, `.` (or Enter, or Escape)
// stops — the same keys the console REPL answers to, so the habit transfers.

import * as session from './session.js';
import * as workspace from './workspace.js';
import * as libraries from './libraries.js';
import * as settings from './settings.js';
import * as theme from './theme.js';
import * as layout from './layout.js';
import { attach } from './editor.js';
import * as debugUi from './debug.js';
import { oneLine } from './oneline.js';

const out = document.getElementById('out');
const queryInput = document.getElementById('query');
const programEl = document.getElementById('program');

/// The program text. There is one copy of it, in the editor.
const program = () => (editor ? editor.getText() : '');
const statusEl = document.getElementById('status');

// --- starting ------------------------------------------------------------
// What the page is doing while it starts: index.html has it from the first
// paint. It stays the transcript's last line, with what is written meanwhile
// above it, until the page can be used and its stored libraries are back.
let startupEl = document.getElementById('startup');
let askedWhileStarting = false;    // Enter on a goal before there was an engine
const startup = {
  counting: '',
  share: 0,
  /** Says the step. With `done` of `total`, the bar shows how far it is. */
  step(text, done, total) {
    if (!startupEl) return;
    const counted = total > 0;
    document.getElementById('startup-step').textContent =
      counted ? `${text}: ${done} of ${total}…` : `${text}…`;
    startupEl.classList.toggle('counted', counted);
    // A total that grows while the step finds out how much there is must
    // not take the bar back.
    if (startup.counting !== text) { startup.counting = text; startup.share = 0; }
    if (counted) startup.share = Math.max(startup.share, done / total);
    document.getElementById('startup-fill').style.width =
      counted ? `${Math.round(100 * startup.share)}%` : '';
  },
  /** Everything is in place, or the page will not start. */
  end() {
    startupEl?.remove();
    startupEl = null;
  },
};

// Attached once the engine exists (its colouring comes from the engine's lexer),
// so the handlers registered below must tolerate it being absent for that moment.
let editor = null;

// --- the transcript ------------------------------------------------------

// Whether the transcript is at the start of a line. A program that writes
// without a newline would otherwise have the next answer run onto its output.
let atLineStart = true;

// Whether the view was following the tail when this frame's output began.
//
// The question is "was the reader at the bottom BEFORE the new text arrived",
// so it has to be asked before appending — appending grows scrollHeight, which
// by itself puts the view above the bottom without the reader having moved.
// (Answering it from the scroll event instead looked cheaper and was wrong:
// more output landing between the auto-scroll and the event made the handler
// read "the reader scrolled up", and the transcript stopped following for
// good.) Asking once per FRAME rather than per write is what keeps the layout
// out of the hot path: three reads a frame, not three per line.
let stickToBottom = true;
let scrollQueued = 0;

/** Appends text in a role: 'query' | 'answer' | 'error' | 'note' | '' (engine).
 * The node lands synchronously — the transcript is always current for anything
 * that reads it — while the scroll that follows the tail is coalesced to one
 * per frame, since that is the part that costs a layout. */
function emit(text, role = '') {
  if (!text) return;
  if (!scrollQueued) {
    // First write of this frame: measure, then schedule the one scroll that
    // will follow everything appended until the frame ends.
    stickToBottom = out.scrollHeight - out.scrollTop - out.clientHeight < 40;
    scrollQueued = requestAnimationFrame(() => {
      scrollQueued = 0;
      // Follow the tail only if the reader was already there — scrolling back
      // to read something should not be undone by the next line of output.
      if (stickToBottom) out.scrollTop = out.scrollHeight;
    });
  }
  const span = document.createElement('span');
  if (role) span.className = role;
  span.textContent = text;
  out.insertBefore(span, startupEl);     // at the end, once the page has started
  atLineStart = text.endsWith('\n');
}

/** Starts a line, unless one is already started. */
function freshLine() {
  if (!atLineStart) emit('\n');
}

const emitEngineOutput = (text) => emit(text);
// Standard error, which in a browser has nowhere else to go.
const emitDiagnostic = (text) => emit(text, 'error');
// The engine's own asides -- what it compiled, what it restored. Not
// program output (that competes with what the program prints) and not a
// diagnostic (nothing went wrong): the same grey the page uses for its
// own remarks.
const emitNote = (text) => emit(text, 'note');

// A page that dies silently looks like a page that is still loading. Anything
// that escapes lands in the transcript, where it can be read and reported.
// EXCEPT the deliberate boot abort while isolation is pending: that path has
// already said what is happening, and "% script error" on top of it read as a
// breakage to report (it was reported).
const ISOLATION_ABORT = 'boot aborted: the page is not cross-origin isolated';
const emitFailure = (what, detail) => {
  if (detail && detail.message === ISOLATION_ABORT) return;
  // What escapes before the page can be used is the start itself failing.
  if (document.body.classList.contains('starting')) startup.end();
  emit(`% ${what}: ${detail && detail.stack ? detail.stack : detail}\n`, 'error');
};
addEventListener('error', (e) => emitFailure('script error', e.error ?? e.message));
addEventListener('unhandledrejection', (e) => emitFailure('unhandled rejection', e.reason));

// --- pending-solution state ---------------------------------------------
// A query is "pending" between solutions: the engine has one more it could
// look for, and the UI is waiting to be told whether to.

let pending = false;

function setPending(on) {
  pending = on;
  document.body.classList.toggle('pending', on);
  statusEl.textContent = on
    ? 'more solutions?  ;  next    a  all    f  five    h  keys    .  stop' : '';
}

/** Columns available for an answer, so long terms wrap where they are read. */
function answerWidth() {
  const probe = document.createElement('span');
  probe.textContent = '0'.repeat(10);
  probe.style.cssText = 'position:absolute;visibility:hidden;white-space:pre';
  out.appendChild(probe);
  const charWidth = probe.getBoundingClientRect().width / 10;
  probe.remove();
  const cols = Math.floor((out.clientWidth - 24) / (charWidth || 8));
  return Math.max(40, Math.min(200, cols));
}

let aborted = false;
let stepping = false;      // a solution is being searched for right now
let autoAdvancing = false; // an a/f advance loop is draining solutions
let autoStop = false;      // `.` during that loop: stop after the current step
let answersShown = 0;      // answers reported for the query in progress — what
                           // `f` counts from, so its chunks stay aligned

// --- input for the running program ---------------------------------------
// A goal may READ. The engine's read blocks the thread it is on — a pool
// thread, so the page stays live — and asks here for a line. The query box does
// double duty: while a program is reading, what is typed into it goes to the
// program instead of being a new query.

let awaitingInput = false;
// The goal running now has read input: how long it runs is the user's time
// too, and is not shown (time/1 says it, when asked).
let inputThisRun = false;

// Initialization goals running inside a consult, nested when one loads a file
// with its own: the program is running then, not the consult.
let initializing = 0;
let initStarted = 0;

/** Called by the engine when an initialization goal starts and ends. */
function initializationRunning(on) {
  if (on) {
    if (initializing++ === 0) initStarted = performance.now();
  } else if (initializing > 0) {
    initializing--;
  }
}

/** Called by the engine when a read has no characters left to give. */
function askForInput() {
  awaitingInput = true;
  inputThisRun = true;
  freshLine();
  emit('|: ', 'note');
  statusEl.textContent = 'the program is reading — type a term and press Enter  (Esc: end of file)';
  queryInput.placeholder = 'input for the program';
  queryInput.focus();
}

// --- work that takes a while ---------------------------------------------
// The page stays responsive while the engine works (that is what the pool
// thread is for), which is exactly why silence is wrong: nothing is frozen, so
// nothing tells you anything is happening. Loading a library can take a good
// many seconds.

let busyTimer = 0;

async function withBusy(label, work) {
  const started = performance.now();
  // The label may be a function, for work that goes through phases: reading
  // files is not compiling, and a wait that says which is which is a wait
  // somebody can judge.
  const text = typeof label === 'function' ? label : () => label;
  inputThisRun = false;
  const tick = () => {
    // As runningIndicator's: a program asking for input, or stopped at a
    // breakpoint, owns the line, and an initialization goal is the program
    // running.
    if (awaitingInput || debugUi.isStopped()) return;
    if (initializing > 0) {
      const running = Math.round((performance.now() - initStarted) / 1000);
      statusEl.textContent = inputThisRun || running < 2 ? '' : `running goal… ${running}s`;
      return;
    }
    const seconds = Math.round((performance.now() - started) / 1000);
    statusEl.textContent = seconds < 1 ? `${text()}…` : `${text()}… ${seconds}s`;
  };
  tick();
  busyTimer = setInterval(tick, 500);
  document.body.classList.add('busy');
  try {
    return await work();
  } finally {
    clearInterval(busyTimer);
    busyTimer = 0;
    document.body.classList.remove('busy');
    statusEl.textContent = '';
  }
}

function inputDone() {
  awaitingInput = false;
  statusEl.textContent = '';
  queryInput.placeholder = '';
}

async function supplyInput(text) {
  emit(text + '\n', 'query');
  inputDone();
  await session.supplyInput(text);
}

async function supplyEndOfFile() {
  emit('end_of_file\n', 'note');
  inputDone();
  await session.supplyEndOfFile();
}

/**
 * Says the engine is searching — but only once it has gone on long enough to
 * wonder. Under a couple of seconds an indicator is just a flash, and a line
 * that appears and vanishes on every query is worse than none.
 *
 * Returns the function that takes it down again.
 */
function runningIndicator() {
  const started = performance.now();
  let ticking = 0;
  inputThisRun = false;
  const tick = () => {
    // The status line belongs to whoever needs it more: a program asking for
    // input has something for the user to DO, and a query STOPPED at a
    // breakpoint is not running — the debug UI owns the line then. Once the
    // goal has read input, its time is not shown.
    if (awaitingInput || debugUi.isStopped() || inputThisRun) return;
    statusEl.textContent =
      `running goal… ${((performance.now() - started) / 1000).toFixed(0)}s   (Stop to abandon)`;
  };
  const waiting = setTimeout(() => { tick(); ticking = setInterval(tick, 500); }, 2000);
  return () => {
    clearTimeout(waiting);
    clearInterval(ticking);
    if (!awaitingInput) statusEl.textContent = '';
  };
}

// Under jit_compile(all): re-run the batch compile at the BOUNDARY — after
// a consult, after a completed query (a query may consult) — so the cost
// never lands inside the user's next real query. One int compare when
// nothing changed; fire-and-forget, the page never waits on it.
function wasmAllTick() {
  try { session.exports().JitCompileAllTick(); } catch { }
}

async function step() {
  stepping = true;
  debugUi.setRunning(true);        // Break's moment, if the mode is on
  const searching = runningIndicator();
  let tag, text;
  try { ({ tag, text } = await session.next(answerWidth())); }
  finally { stepping = false; debugUi.setRunning(false); searching(); }
  keepCompiledOnDemand();
  // The promise resolving means the search is no longer suspended at a stop.
  debugUi.clearStopped();
  // The goal may have written as it ran; an answer starts its own line.
  freshLine();
  if (aborted || tag === session.ABORTED) { aborted = false; emit('% Execution aborted.\n\n', 'note'); setPending(false); wasmAllTick(); return; }
  if (tag === session.FAILED) { emit('false.\n\n', 'answer'); setPending(false); wasmAllTick(); return; }
  if (tag === session.ERROR) { emit(text + '\n\n', 'error'); setPending(false); wasmAllTick(); return; }
  if (tag === session.LAST) {
    answersShown++;
    emit(text + '.\n\n', 'answer'); setPending(false); wasmAllTick(); return;
  }
  // No newline: the answer waits on its line for the `;` or `.` that follows
  // it, exactly as a console top level leaves it.
  answersShown++;
  emit(text + ' ', 'answer');
  setPending(true);
}

async function run(queryText) {
  freshLine();
  emit('?- ' + queryText + '\n', 'query');
  // `restart.` is answered by the PAGE, not the engine: a fresh engine with
  // nothing loaded — what switching workspaces does, without the switch.
  // Files and the editor stay; consult again to reload them.
  if (/^\s*restart\s*\.?\s*$/.test(queryText)) {
    await abandonQuery();
    if (debugUi.active()) await debugUi.onWorkspaceChanged();
    else await session.resetEngine();
    consultedSomething = false;
    consultEpoch++;
    emit('% the engine is fresh — nothing is loaded (consult to reload)\n\n', 'note');
    return;
  }
  // `jit_compile.` — answered by the PAGE, like `restart.`. The engine has
  // a jit_compile/1 builtin of its own and it does the same thing; the page
  // intercepts the top-level form to print the report, and to answer
  // `status`, which is a report of this tier rather than a setting.
  // attaches the promotion store to the LIVE engine (safe between queries;
  // nothing already running changes). Variants: jit_compile(N). sets the
  // promotion threshold (1 = promote on first call), jit_compile(all).
  // compiles the whole static program now and after every consult,
  // jit_compile(off). returns everything to the interpreter from the next
  // goal, bundles' wasm modules included, and the OFF sticks: a later
  // restart. boots without the tier), jit_compile(cps). and
  // jit_compile(nocps). choose the form, jit_compile(status). reports,
  // jit_compile(bundles_off). compiles the predicates of bundle modules like
  // the program's own (to measure a baked module against a live build) and
  // jit_compile(bundles_on). installs the modules again.
  const jitCompile = /^\s*jit_compile\s*(?:\(\s*(on|off|all|status|cps|nocps|bundles_on|bundles_off|\d+)\s*\))?\s*\.?\s*$/
    .exec(queryText);
  if (jitCompile) {
    const report = await session.exports().JitCompileControl(jitCompile[1] || 'on');
    emit(report + '\n', 'note');
    return;
  }
  await untilLibrariesRestored();
  const err = await session.start(queryText);
  if (err) { emit(err + '\n\n', 'error'); return; }
  answersShown = 0;
  await step();
}

/**
 * Ends whatever query is open, in either of its two states, and says so.
 * Returns whether there was one.
 *
 * A query SEARCHING is on a pool thread: cancelling only asks it to stop, and
 * the pending step() prints the abort when the engine reaches its next safe
 * point — which is why the message is not printed here. A query WAITING for `;`
 * has nobody to print it, so this does.
 */
async function abandonQuery() {
  if (stepping) {
    aborted = true;
    // A query stopped at a breakpoint may have an Immediate/watch evaluation
    // running ON the parked machine; cancelling under it races the engine.
    // Drain (capped) so Stop stays a stop, not a coin toss.
    if (debugUi.isStopped()) await debugUi.drainEvals();
    await session.cancel();
    // A goal blocked on input is not at a safe point and will never see the
    // cancellation. Closing the stream lets the read return so it can.
    if (awaitingInput) { inputDone(); await session.supplyEndOfFile(); }
    return true;
  }
  if (pending) {
    emit('.\n\n', 'answer');
    setPending(false);
    await session.cancel();
    return true;
  }
  return false;
}

const stop = abandonQuery;

document.getElementById('clear').addEventListener('click', () => {
  out.replaceChildren(...(startupEl ? [startupEl] : []));
  atLineStart = true;
  queryInput.focus();
});

/** The transcript as text: what the pane shows, without the start-up line. */
function transcriptText() {
  let text = '';
  for (const node of out.childNodes) if (node !== startupEl) text += node.textContent;
  return text;
}

const copyButton = document.getElementById('copy');
let copyLabelTimer = 0;
function sayOnCopyButton(label) {
  copyButton.textContent = label;
  clearTimeout(copyLabelTimer);
  copyLabelTimer = setTimeout(() => { copyButton.textContent = 'Copy'; }, 1500);
}
copyButton.addEventListener('click', () => {
  // The write is asked for in the click itself: Safari allows one only while
  // the gesture lasts, so nothing is awaited before it.
  const written = navigator.clipboard
    ? navigator.clipboard.writeText(transcriptText())
    : Promise.reject(new Error('no clipboard'));
  written.then(() => sayOnCopyButton('Copied'), () => {
    // Refused: the transcript is selected, for the keyboard to copy it.
    const range = document.createRange();
    range.selectNodeContents(out);
    const selection = getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
    sayOnCopyButton('Selected');
  });
});

// --- query entry ---------------------------------------------------------

// The query history. NOT `history`: that name is the browser's own, and
// shadowing it turned Share into a TypeError on history.replaceState.
const queryHistory = [];
let historyAt = 0;      // index into history; == length means "the live line"
let draft = '';         // what was typed before arrowing into history

document.getElementById('query-form').addEventListener('submit', async (e) => {
  e.preventDefault();
  if (awaitingInput) {          // the program is reading; this line is for it
    const line = queryInput.value;
    queryInput.value = '';
    await supplyInput(line);
    return;
  }
  if (pending) return;          // Enter means "stop" while a query is pending
  // No engine yet: the goal stays in the box, and is asked once there is.
  if (document.body.classList.contains('starting')) { askedWhileStarting = true; return; }
  const text = queryInput.value.trim();
  if (!text) return;
  queryInput.value = '';
  if (queryHistory[queryHistory.length - 1] !== text) queryHistory.push(text);
  historyAt = queryHistory.length;
  draft = '';
  // While a query is STOPPED at a breakpoint the box is the Immediate window:
  // the goal evaluates against the selected frame (a real QueryStart would
  // queue behind the engine gate the suspended search holds).
  if (debugUi.isStopped()) { await debugUi.evaluate(text); return; }
  await run(text.endsWith('.') ? text : text + '.');
});

// While answers are pending, Enter is "stop here" (below), not a new query.
oneLine(queryInput, () => awaitingInput || !pending);

queryInput.addEventListener('keydown', async (e) => {
  // While a program is reading, the box is its input: only Escape is ours, and
  // it means what Ctrl-D means at a terminal.
  if (awaitingInput) {
    if (e.key === 'Escape') { e.preventDefault(); await supplyEndOfFile(); }
    return;
  }

  // While solutions are pending the keys mean what they mean in a top level.
  if (pending) {
    // A key landing while the NEXT solution is still computing (step() in
    // flight, or an a/f advance loop running) must not start a second
    // concurrent step — two session.next() in flight interleave answers and
    // double the ';' echoes. `.` below still ends an advance loop; Stop
    // still aborts the in-flight search.
    const busy = stepping || autoAdvancing;
    if (e.key === ';' || e.key === ' ' || e.key === 'n') {
      e.preventDefault();
      if (busy) return;
      // Echo the request and close the line, so the next solution starts on
      // its own — `X = 1 ;` then the next answer, as a top level reads.
      emit(';\n', 'answer');
      await step();
      return;
    }
    // `a` takes every remaining solution, `f` the rest of the current group of
    // five. Both keep asking the engine for as long as one is pending, so Stop
    // (or a goal that runs out) ends them: step() clears `pending` on the last
    // answer, on failure, on an error and on an abort alike.
    if (e.key === 'a' || e.key === 'f') {
      e.preventDefault();
      if (busy) return;
      // Not "five more": five is a chunk BOUNDARY, so `f` fills out the
      // current group — four after one answer, five after five. Answers then
      // arrive in aligned blocks however you got there.
      let left = e.key === 'a' ? Infinity : 5 - (answersShown % 5);
      autoAdvancing = true;
      autoStop = false;
      try {
        while (pending && left > 0 && !autoStop) {
          left--;
          emit(';\n', 'answer');
          await step();
        }
      } finally { autoAdvancing = false; }
      return;
    }
    if (e.key === 'h') {
      e.preventDefault();
      emit('\n;  SPACE  n   the next solution'
         + '\na               every remaining solution'
         + '\nf               on to the next multiple of five'
         + '\nh               this list'
         + '\n.  RETURN       stop here\n', 'note');
      return;
    }
    if (e.key === '.' || e.key === 'Enter' || e.key === 'Escape') {
      e.preventDefault();
      // During an a/f advance the `.` means "stop taking more": let the
      // in-flight step finish and the loop end — no second cancel path.
      if (autoAdvancing) { autoStop = true; return; }
      if (stepping) return;         // computing: Stop is the abort
      emit('.\n\n', 'answer');
      await session.cancel();
      setPending(false);
      return;
    }
    return;
  }

  if (e.key === 'ArrowUp' && historyAt > 0) {
    e.preventDefault();
    if (historyAt === queryHistory.length) draft = queryInput.value;
    queryInput.value = queryHistory[--historyAt];
    queryInput.setSelectionRange(queryInput.value.length, queryInput.value.length);
  } else if (e.key === 'ArrowDown' && historyAt < queryHistory.length) {
    e.preventDefault();
    queryInput.value = ++historyAt === queryHistory.length ? draft : queryHistory[historyAt];
  }
});

document.getElementById('stop').addEventListener('click', () => stop());

// --- dialogs -------------------------------------------------------------
// Native <dialog>: modal, focus-trapping and Escape-closing without help, and
// unlike window.confirm it does not block the whole page while it is open —
// which matters here, because a search may be running behind it.

const confirmDialog = document.getElementById('confirm');
const promptDialog = document.getElementById('prompt-dialog');
const shareDialog = document.getElementById('share-dialog');
// Declared with the others rather than beside the code that uses them: the loop
// below wires every dialog's closing button, and a const is unreachable before
// its declaration runs.
const referenceDialog = document.getElementById('reference-dialog');
const guideDialog = document.getElementById('guide-dialog');
const librariesDialog = document.getElementById('libraries-dialog');
const importDialog = document.getElementById('import-dialog');
const urlDialog = document.getElementById('url-dialog');

// Cancel closes without submitting, so the only submit button is the one Enter
// should press. Escape closes with an empty returnValue, which reads as cancel
// too — nothing here treats anything but a named answer as yes.
//
// The confirmation dialog has no such button in the markup: its answers vary by
// question, so askChoice builds them — including the cancelling one.
for (const dialog of [promptDialog, shareDialog, referenceDialog, guideDialog,
                       librariesDialog, importDialog, urlDialog]) {
  dialog.querySelector('[data-close]')
    .addEventListener('click', () => dialog.close('cancel'));
}

/**
 * Asks a question with named answers. `choices` are `{value, label, primary}`;
 * a null value is the one that cancels — it does not submit, so Enter presses
 * the first real answer. Escape closes with '', which every caller reads as the
 * cautious answer.
 */
function askChoice(title, detail, choices) {
  document.getElementById('confirm-title').textContent = title;
  document.getElementById('confirm-detail').textContent = detail;
  document.getElementById('confirm-actions').replaceChildren(...choices.map((choice) => {
    const button = document.createElement('button');
    button.textContent = choice.label;
    if (choice.value === null) {
      button.type = 'button';
      button.addEventListener('click', () => confirmDialog.close(''));
    } else {
      button.value = choice.value;
      if (choice.primary) button.className = 'primary';
    }
    return button;
  }));
  confirmDialog.showModal();
  return new Promise((resolve) =>
    confirmDialog.addEventListener('close',
      () => resolve(confirmDialog.returnValue), { once: true }));
}

const ask = async (title, detail, okLabel = 'OK') =>
  (await askChoice(title, detail, [
    { value: null, label: 'Cancel' },
    { value: 'ok', label: okLabel, primary: true },
  ])) === 'ok';

function askFor(title, value) {
  const input = document.getElementById('prompt-input');
  document.getElementById('prompt-title').textContent = title;
  input.value = value;
  promptDialog.showModal();
  input.select();
  return new Promise((resolve) =>
    promptDialog.addEventListener('close',
      () => resolve(promptDialog.returnValue === 'ok' ? input.value.trim() : null),
      { once: true }));
}

// --- libraries -----------------------------------------------------------
// Global, not part of any workspace: what a program builds ON rather than what
// it is. Editable, because reading the library you are calling is half of
// learning it — a library file opened here saves back into the library.

// --- building a collection in the background ------------------------------
// Importing a collection makes forty-odd libraries available; compiling them is
// what makes each one load fast, and there is no reason to make anyone ask for
// that one at a time. So it runs by itself, one library after another, and each
// becomes fast the moment its own build lands — the whole thing does not have
// to finish to be worth having.
//
// Each compile takes the engine gate for its own duration and no longer, so a
// query or a consult waits for ONE library rather than for the batch.

const buildStatusEl = document.getElementById('build-status');
let buildRun = null;

/** Above this many libraries, a collection is not compiled through unasked. */
const BIG_COLLECTION = 80;

// A consult PAUSES the batch. Not for the engine's sake — each compile holds
// the engine gate for its own duration, so the two never run at once — but so
// that what a consult resolves against is a settled set of bundles, and so that
// pressing Consult does not mean waiting behind a library nobody asked for.
// The batch stops starting new ones and picks up where it left off after.
let consultsInFlight = 0;

// Bumped whenever the answer to "what do the programs here import" may have
// changed: a consult, and a switch to a different workspace's files.
let consultEpoch = 0;

/** A consult or a query waits for the stored libraries' bundles: without them
 *  the engine finds only the sources, and compiles them again. */
async function untilLibrariesRestored() {
  if (!libraries.restoring()) return;
  emit('% waiting for the stored libraries\n', 'note');
  await libraries.restored();
}

async function whileConsulting(work) {
  consultsInFlight++;
  try {
    await untilLibrariesRestored();
    return await work();
  }
  finally {
    consultsInFlight--; consultEpoch++;
    await keepCompiledOnDemand();
  }
}

// A consult, a query or the compile of another library compiles a library it
// needs that has no bundle yet: the bundle is stored like the batch's, so a
// reload does not compile it again.
async function keepCompiledOnDemand() {
  try {
    const compiled = await libraries.takeCompiledOnDemand();
    if (compiled.length === 0) return;
    for (const { name, library } of compiled) await libraries.persistLibrary(name, library);
    if (librariesDialog.open) await refreshLibraries();
  } catch { /* storing is a convenience; the bundle is in place either way */ }
}

/**
 * The libraries this workspace's programs ask for.
 *
 * Read out of the sources rather than from the engine, because the point is to
 * compile them BEFORE anything imports them. A regular expression is enough
 * for that: it decides what to build FIRST, so a false positive costs a
 * library compiled early and a miss costs nothing but the original order.
 */
async function librariesInUse() {
  const wanted = new Set();
  const seen = [program(), ...await Promise.all(
    (await workspace.list()).map((f) => workspace.read(f)))];
  for (const text of seen) {
    for (const [, name] of (text ?? '').matchAll(/use_module\s*\(\s*library\s*\(\s*([\w.]+)/g))
      wanted.add(name);
  }
  return wanted;
}

const idle = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function showBuildStatus(text, onStop) {
  buildStatusEl.replaceChildren(document.createTextNode(text));
  if (onStop) {
    const stopIt = document.createElement('button');
    stopIt.type = 'button';
    stopIt.className = 'heading-action';
    stopIt.textContent = 'stop';
    stopIt.addEventListener('click', onStop);
    buildStatusEl.appendChild(stopIt);
  }
  buildStatusEl.hidden = false;
}

/** Stops the build of `name`, if it is running, once the library it is
 *  compiling lands. A removal waits for this: a build left running stores into
 *  the collection again, and refuses to build the next import of it. */
async function stopBuilding(name) {
  const run = buildRun;
  if (!run || run.name !== name) return;
  run.cancel = true;
  showBuildStatus('finishing the current library…');
  while (buildRun === run) await idle(100);
}

async function buildCollection(name) {
  if (buildRun) { emit(`% already building ${buildRun.name}\n`, 'note'); return; }
  const run = { name, cancel: false };
  buildRun = run;

  // Nor one refused: compiling its source in its place is for whoever asks
  // for that library (ADR-076).
  const queue = (await libraries.entries(name))
    .filter((e) => !e.compiled && e.state !== 'native' && e.state !== 'refused');
  const total = queue.length;
  // A collection that came compiled has nothing to build, and the import
  // said so.
  if (total === 0) { buildRun = null; return; }
  let built = 0, stoppedEarly = false;
  const failed = [];
  let wanted = await librariesInUse();
  let knownAt = consultEpoch;
  const started = performance.now();
  try {
    while (queue.length > 0) {
      if (run.cancel) break;

      // Between libraries, not inside one: a compile that has started finishes,
      // and the next one waits for the user to be done.
      if (consultsInFlight > 0) {
        showBuildStatus(`paused while consulting — ${name}: ${queue.length} to go`);
        while (consultsInFlight > 0 && !run.cancel) await idle(200);
        if (run.cancel) break;
      }

      // What the programs here import goes FIRST — those are the ones whose
      // being slow is felt. Re-read after each consult, because a consult is
      // when a program's imports change.
      if (consultEpoch !== knownAt) { wanted = await librariesInUse(); knownAt = consultEpoch; }
      let next = queue.findIndex((e) => wanted.has(e.name));

      // A big collection is not compiled through unasked. SWI's library is two
      // hundred files; grinding for an hour on libraries nobody here calls is
      // rude, and the ones that ARE called have just been done. The rest stay a
      // button away.
      if (next < 0 && total > BIG_COLLECTION) { stoppedEarly = true; break; }
      if (next < 0) next = 0;
      const [entry] = queue.splice(next, 1);

      showBuildStatus(
        `compiling ${name}: ${entry.name} (${total - queue.length}/${total})`,
        () => { run.cancel = true; showBuildStatus('finishing the current library…'); });
      // The error is NOT emitted: what a library from another system says
      // while it compiles is not the output of whatever the user is doing.
      // It is filed against the library and the summary names it, so the
      // reason is a click away in the library list.
      const err = await libraries.compile(name, entry.name);
      if (err) failed.push(entry.name); else built++;
      // Stored as each one lands: a reload keeps what is already built. So
      // are the libraries it imports that its compile built first.
      await libraries.persistLibrary(name, entry.name);
      await keepCompiledOnDemand();
      if (librariesDialog.open) await refreshLibraries();
    }
  } finally {
    buildRun = null;
    buildStatusEl.hidden = true;
    buildStatusEl.replaceChildren();
  }

  const seconds = ((performance.now() - started) / 1000).toFixed(0);
  emit(`% ${name}: ${built} librar${built === 1 ? 'y' : 'ies'} compiled in ${seconds}s`
     + (run.cancel ? ' (stopped)' : '')
     + (stoppedEarly
          ? '. That is what your programs import; “compile the rest” for the others,'
            + ' which still load from source.\n'
          : queue.length > 0 ? '. The rest still load from source.\n' : '.\n'), 'note');

  // Named, because "11 could not be" leaves you having to find out which. The
  // list marks them and holds the reason.
  if (failed.length > 0) {
    emit(`% ${name}: ${nameList(failed)} would not compile`
       + ' — Libraries marks them, with the reason\n', 'note');
  }
}

/** A few names, then a count: forty of them is not a sentence. */
function nameList(names, shown = 6) {
  if (names.length <= shown) return names.join(', ');
  return `${names.slice(0, shown).join(', ')} and ${names.length - shown} more`;
}

async function refreshLibraries() {
  const body = document.getElementById('libraries-body');
  const known = await libraries.names();
  if (known.length === 0) {
    body.replaceChildren(Object.assign(document.createElement('p'),
      { className: 'doc-empty', textContent: 'no libraries imported yet' }));
    return;
  }

  const parts = [];
  for (const name of known) {
    const tag = await libraries.dialect(name);
    const provided = await libraries.entries(name);
    const head = document.createElement('h4');
    head.textContent = (tag ? `${name} — ${tag}` : name)
      + ` — ${provided.length} librar${provided.length === 1 ? 'y' : 'ies'}`;

    // Compiling what is left, for a collection imported before this existed or
    // one whose batch was stopped.
    if (provided.some((e) => !e.compiled && e.state !== 'refused')) {
      const buildRest = document.createElement('button');
      buildRest.type = 'button';
      buildRest.className = 'heading-action';
      buildRest.textContent = 'compile the rest';
      buildRest.addEventListener('click', () => { librariesDialog.close(''); buildCollection(name); });
      head.appendChild(buildRest);
    }

    const drop = document.createElement('button');
    drop.type = 'button';
    drop.className = 'heading-action';
    drop.textContent = 'remove';
    drop.addEventListener('click', async () => {
      if (!await ask(`Remove library “${name}”?`,
                     'Its files are deleted from this browser. Programs that '
                     + 'import it will stop finding it.', 'Remove')) return;
      await stopBuilding(name);
      await libraries.remove(name);
      await libraries.forget(name);
      await dropLibraryFiles(name);
      await refreshLibraries();
      emit(`% removed library ${name}\n`, 'note');
    });
    head.appendChild(drop);
    parts.push(head);

    // One row per LIBRARY the collection provides — the names use_module can
    // ask for. Compiling is per library: nobody wants to wait for forty-six of
    // them to get the one they came for.
    for (const entry of provided) {
      const row = document.createElement('div');
      row.className = 'doc-entry';

      const open = document.createElement('button');
      open.type = 'button';
      open.className = 'file';
      open.textContent = `library(${entry.name})`;
      if (entry.source) {
        open.title = `open ${entry.name}.pl`;
        open.addEventListener('click', async () => {
          await openLibraryFile(name, entry.name + '.pl');
          librariesDialog.close('');
        });
      } else {
        open.disabled = true;
        open.title = 'it came compiled, without its source';
      }

      const state = document.createElement('span');
      state.textContent = entry.state === 'native' ? 'provided by Shumway'
        : entry.state === 'failed' ? 'will not compile'
        : entry.state === 'refused' ? 'could not be built again'
        : entry.note ? 'compiled, with warnings'
        : !entry.source ? 'compiled, no source'
        : entry.compiled ? 'compiled'
        : 'source only';
      if (entry.note) {
        state.className = entry.state === 'failed' || entry.state === 'refused'
          ? 'library-broken' : 'library-note';
        state.title = entry.note;
      }

      // What went wrong, on request. Out of the LIST rather than out of the
      // terminal: a collection compiles forty libraries nobody asked about one
      // at a time, and the answer to "why does this one not work" is wanted
      // when you go looking for the library, not while you are typing.
      let why = null;
      if (entry.note) {
        why = document.createElement('button');
        why.type = 'button';
        why.className = 'heading-action';
        why.textContent = 'details';
        why.addEventListener('click', async () => {
          const said = await libraries.diagnostic(name, entry.name);
          librariesDialog.close('');          // modal: its backdrop hides output
          emit(`% ${entry.name}:\n${said.split('\n').slice(1).join('\n')}\n`,
               entry.state === 'failed' || entry.state === 'refused' ? 'error' : 'note');
        });
      }

      // Editing a source does nothing until the library is built again: what
      // library(X) resolves to is the bundle beside the sources.
      const build = document.createElement('button');
      build.type = 'button';
      build.className = 'heading-action';
      build.textContent = entry.compiled ? 'rebuild' : 'compile';
      build.addEventListener('click', async () => {
        const failed = await withBusy(`compiling ${entry.name}`,
                                      () => libraries.compile(name, entry.name, true));
        await libraries.persistLibrary(name, entry.name);
        await keepCompiledOnDemand();
        emit(failed ? `% ${entry.name}: ${failed}\n` : `% ${entry.name} compiled\n`,
             failed ? 'error' : 'note');
        await refreshLibraries();
      });

      // The engine has its own version: nothing to build.
      // Nor for one that came compiled without its source.
      row.append(open, state, ...(entry.state === 'native' || !entry.source ? [] : [build]));
      if (why) row.append(why);
      parts.push(row);
    }
  }
  body.replaceChildren(...parts);
}

document.getElementById('libraries').addEventListener('click', async () => {
  await refreshLibraries();
  librariesDialog.showModal();
});

/** Names a set of fetched sources, writes them in, and starts building. Shared
 *  by both ways in — where the files came from stops mattering here. */
async function adoptCollection(files, { name: suggestedName, dialect = '', from, source = '' }) {
  // A bundle this engine cannot read nor build again, with no source of its
  // library, is a library that could not load: one built with this
  // Shumway's tools is what to bring.
  const stale = libraries.unreadable(files);
  if (stale.length > 0) {
    const many = stale.length > 1;
    emit(`% ${nameList(stale)}: ${many ? 'these bundles use' : 'this bundle uses'}`
       + ' a format of compiled code that this Shumway cannot read, and'
       + ` ${many ? 'they do' : 'it does'} not say how to build ${many ? 'them' : 'it'} again.`
       + ` Build ${many ? 'them' : 'it'} with this Shumway's tools, or import the library's`
       + ' source in its place.\n', 'error');
    return;
  }
  const compiled = files.filter(libraries.compiledAhead).length;
  const sources = files.length - compiled;
  document.getElementById('import-detail').textContent = `From “${from}”: `
    + [sources > 0 ? `${sources} source file(s)` : '',
       compiled > 0 ? `${compiled} librar${compiled === 1 ? 'y' : 'ies'} compiled ahead` : '']
      .filter(Boolean).join(', ') + '.';
  const nameInput = document.getElementById('import-name');
  nameInput.value = suggestedName;
  document.getElementById('import-dialect').value = dialect;
  importDialog.showModal();
  // Selected, as askFor does: a name typed replaces the suggested one.
  nameInput.focus();
  nameInput.select();
  const answer = await new Promise((resolve) =>
    importDialog.addEventListener('close', () => resolve(importDialog.returnValue), { once: true }));
  if (answer !== 'ok') return;

  const name = document.getElementById('import-name').value.trim();
  const dial = document.getElementById('import-dialect').value;
  if (!name) return;

  let phase = 'importing';
  const err = await withBusy(
    () => `${phase} ${name}`,
    () => libraries.importFolder(name, dial, files, (p) => { phase = p; }, source));

  if (err) { emit(`% ${name}: ${err}\n`, 'error'); return; }
  const provided = await libraries.entries(name);
  const ready = provided.filter((entry) => entry.compiled).length;
  emit(`% ${name}: ${provided.length} librar${provided.length === 1 ? 'y' : 'ies'} available`
     + (ready === provided.length ? ', compiled ahead\n'
       : ` — compiling ${ready > 0 ? 'the others' : 'them'} in the background;`
         + ' each gets faster as it lands\n'), 'note');
  await refreshLibraries();
  buildCollection(name);        // not awaited: it runs while the page is used
}

document.getElementById('import-library').addEventListener('click', async () => {
  // Out of the way first: this dialog is modal, so anything reported while it
  // is open is drawn behind its backdrop — which reads as nothing happening.
  librariesDialog.close('');
  const picked = await libraries.pickFolder();
  if (!picked) return;
  if (picked.files.length === 0) {
    emit('% that folder holds no Prolog sources nor libraries compiled ahead\n', 'error');
    return;
  }
  await adoptCollection(picked.files, { name: picked.name, from: picked.name });
});

document.getElementById('import-files').addEventListener('click', async () => {
  librariesDialog.close('');          // see import-library: modal hides progress
  // Opened before anything is awaited: see libraries.pickCollectionFiles.
  const chosen = await libraries.pickCollectionFiles();
  if (chosen.length === 0) return;
  let picked;
  try {
    picked = await withBusy('reading the files', () => libraries.collectionOfFiles(chosen));
  } catch (ex) {
    emit(`% ${ex.message ?? ex}\n`, 'error');
    return;
  }
  await adoptCollection(picked.files, { name: picked.name, from: picked.name });
});

// --- from a URL -----------------------------------------------------------

const urlSuggested = document.getElementById('url-suggested');
const urlInput = document.getElementById('url-input');

urlSuggested.replaceChildren(
  Object.assign(document.createElement('option'), { value: '', textContent: 'another address…' }),
  ...libraries.SUGGESTED.map((s, i) =>
    Object.assign(document.createElement('option'), { value: String(i), textContent: s.label })));
urlSuggested.addEventListener('change', () => {
  const chosen = libraries.SUGGESTED[Number(urlSuggested.value)];
  if (chosen) urlInput.value = chosen.url;
});

document.getElementById('import-url').addEventListener('click', async () => {
  librariesDialog.close('');          // see import-library: modal hides progress
  urlSuggested.value = '0';
  urlInput.value = libraries.SUGGESTED[0].url;
  urlDialog.showModal();
  const answer = await new Promise((resolve) =>
    urlDialog.addEventListener('close', () => resolve(urlDialog.returnValue), { once: true }));
  if (answer !== 'ok') return;

  const url = urlInput.value.trim();
  let address;
  try { address = new URL(url); } catch {
    emit('% that is not a URL\n', 'error');
    return;
  }
  // A GitHub directory, or a Prolog file or an archive anywhere.
  const where = libraries.parseGitHubTree(url);
  const known = libraries.SUGGESTED.find((s) => s.url === url);
  emit(`% fetching ${where ? `${where.owner}/${where.repo}${where.path ? `/${where.path}` : ''}` : url}…\n`,
    'note');

  let fetched = 0, expected = 0;
  let got;
  try {
    got = await withBusy(
      () => !where ? `fetching from ${address.host}`
        : expected === 0 ? `asking GitHub what is in ${where.repo}`
          : `fetching ${where.repo}: ${fetched} of ${expected} files`,
      () => libraries.fetchCollection(url, (done, total) => { fetched = done; expected = total; }));
  } catch (ex) {
    emit(`% ${ex.message ?? ex}\n`, 'error');
    return;
  }
  emit(`% fetched ${got.files.length} file(s)\n`, 'note');

  await adoptCollection(got.files, {
    name: libraries.collectionName(url),
    dialect: known?.dialect ?? '',
    from: got.from,
    source: url,
  });
});

// --- the reference and the guide -----------------------------------------
// The reference is built from the ENGINE's own predicate metadata — the same
// metadata that generates docs/guide/predicates.md — so what the page shows
// cannot drift from what the engine actually provides.

let reference = null;                 // fetched once, on first opening

function renderReference(filter) {
  const body = document.getElementById('reference-body');
  const wanted = filter.trim().toLowerCase();
  const shown = wanted.length === 0 ? reference : reference.filter((entry) =>
    entry.template.toLowerCase().includes(wanted)
    || entry.summary.toLowerCase().includes(wanted)
    || entry.category.toLowerCase().includes(wanted));

  if (shown.length === 0) {
    body.replaceChildren(Object.assign(document.createElement('p'),
      { className: 'doc-empty', textContent: `nothing matches “${filter.trim()}”` }));
    return;
  }

  const parts = [];
  let category = null;
  for (const entry of shown) {
    if (entry.category !== category) {
      category = entry.category;
      parts.push(Object.assign(document.createElement('h4'), { textContent: category }));
    }
    const row = document.createElement('div');
    row.className = 'doc-entry';
    row.append(
      Object.assign(document.createElement('code'), { textContent: entry.template }),
      Object.assign(document.createElement('span'), { textContent: entry.summary }));
    parts.push(row);
  }
  body.replaceChildren(...parts);
}

document.getElementById('reference').addEventListener('click', async () => {
  if (reference === null) {
    try { reference = JSON.parse(await session.predicateReference()); }
    catch (ex) { emit(`% could not read the reference: ${ex}\n`, 'error'); return; }
  }
  const filter = document.getElementById('reference-filter');
  renderReference(filter.value);
  referenceDialog.showModal();
  filter.focus();
});

document.getElementById('reference-filter')
  .addEventListener('input', (e) => renderReference(e.target.value));

document.getElementById('guide').addEventListener('click', () => guideDialog.showModal());

// The notebook site is published beside the demo (ADR-073), but a demo hosted
// on its own has none: its links show only when the site answers.
fetch('jupyter/jupyter-lite.json', { method: 'HEAD', cache: 'no-store' })
  .then((response) => {
    if (!response.ok) return;
    for (const element of document.querySelectorAll('[data-needs-notebooks]')) element.hidden = false;
  })
  .catch(() => { });

// --- workspaces ----------------------------------------------------------
// A workspace is a project: its own directory, its own files, and — because
// switching starts a fresh engine — its own program. The buffer being edited is
// itself a file in it, so it persists like any other.

const filesEl = document.getElementById('files');
const filesLeft = document.getElementById('files-left');
const filesRight = document.getElementById('files-right');
const workspaceEl = document.getElementById('workspace');

// The strip is one row and scrolls sideways. The arrows show up only when
// something is actually off the edge, so the common case — a handful of files
// that fit — looks like a plain row of chips and nothing has been added to it.
function updateFileNav() {
  const hidden = filesEl.scrollWidth <= filesEl.clientWidth + 1;
  filesLeft.hidden = hidden;
  filesRight.hidden = hidden;
  if (hidden) return;
  filesLeft.disabled = filesEl.scrollLeft <= 0;
  filesRight.disabled =
    filesEl.scrollLeft + filesEl.clientWidth >= filesEl.scrollWidth - 1;
}

const scrollFiles = (direction) =>
  filesEl.scrollBy({ left: direction * Math.max(120, filesEl.clientWidth * 0.8) });

filesLeft.addEventListener('click', () => scrollFiles(-1));
filesRight.addEventListener('click', () => scrollFiles(1));
filesEl.addEventListener('scroll', updateFileNav);
window.addEventListener('resize', updateFileNav);
let currentFile = 'scratch.pl';
// The library the open file belongs to, or null for the workspace's own. One
// editor, two places a file can live — and saving has to reach the right one.
let currentLib = null;
// And which system's Prolog it is. A library's source means what ITS system
// says it means — Scryer's double_quotes is not SWI's is not ISO's — so
// consulting it has to read it that way. Empty for a workspace file, which is
// the user's own program.
let currentDialect = '';

// The library sources open beside the workspace's files, in the order they were
// opened: each keeps its chip until it is closed. `saved` is its text as last
// read or written, so leaving one that was only looked at writes nothing.
let libraryFiles = [];
const libraryFile = (lib, file) =>
  libraryFiles.find((f) => f.lib === lib && f.file === file);

// Where the editor has been, most recent last: closing a library source goes
// back to the file shown before it.
let visited = [];
function visit(lib, file) {
  visited = visited.filter((v) => v.lib !== lib || v.file !== file);
  visited.push({ lib, file });
  if (visited.length > 32) visited.shift();
}

// Global like the libraries themselves: switching workspace keeps them open.
const rememberLibraryFiles = (patch = {}) =>
  settings.update({ libraryFiles: libraryFiles.map((f) => [f.lib, f.file]), ...patch });

/** Opens a WORKSPACE file — the user's own program, in ISO Prolog. Going
 *  through one function is what keeps `currentLib` from being left pointing at
 *  a library after moving off one: saveBuffer would then write the workspace's
 *  text into the library's file. */
function editingWorkspaceFile(name) {
  currentLib = null;
  currentDialect = '';
  currentFile = name;
  visit(null, name);
  // Remembered like the theme: a reload reopens the file you were looking at.
  settings.update({ openFile: name, openLibraryFile: null });
}

/** Writes the editor's buffer back to its file, then mirrors to storage. */
async function saveBuffer() {
  if (currentLib !== null) {
    // Only an edit is written. A library source that was closed has been
    // saved on its way out.
    const open = libraryFile(currentLib, currentFile);
    const text = program();
    if (!open || open.saved === text) return;
    await libraries.write(currentLib, currentFile, text);
    open.saved = text;
    if (!await libraries.persistSource(currentLib, currentFile) && workspace.persistent())
      emit(`% Not saved in this browser: ${currentLib}/${currentFile}. It lasts until you close the page.\n`, 'error');
    return;
  }
  await workspace.write(currentFile, program());
  await workspace.persist();
  await refreshFiles();
}

/** Opens a library's file in the editor, beside the ones already open. It
 *  saves back into the library. Returns false when there is no such file. */
async function openLibraryFile(name, file) {
  await saveBuffer();
  const text = await libraries.read(name, file);
  if (text === null) return false;
  const open = libraryFile(name, file);
  if (open) open.saved = text;
  else libraryFiles.push({ lib: name, file, saved: text });
  currentLib = name;
  currentDialect = await libraries.dialect(name);
  currentFile = file;
  visit(name, file);
  rememberLibraryFiles({ openLibraryFile: [name, file] });
  await editor.setText(text);
  await refreshFiles();
  if (!open) {
    emit(`% editing library ${name}/${file}`
       + (currentDialect ? ` — consulting it reads ${currentDialect} Prolog\n` : '\n'), 'note');
  }
  return true;
}

/** Back to the file shown before the one that was closed: a library source
 *  still open, or a workspace file, or the workspace's first. */
async function showPrevious() {
  const names = await workspace.list();
  const back = visited.findLast((v) => (v.lib === null
    ? names.includes(v.file) : libraryFile(v.lib, v.file) !== undefined));
  if (back && back.lib !== null && await openLibraryFile(back.lib, back.file)) return;
  const next = (back?.lib === null ? back.file : names[0]) ?? 'scratch.pl';
  if (names.length === 0) await workspace.write(next, '');
  await openWorkspaceFile(next);
}

/** Takes the library source on screen off the strip. The file stays in its
 *  library, with an edit to it saved, as leaving it would. */
async function closeLibraryFile() {
  await saveBuffer();
  const [lib, file] = [currentLib, currentFile];
  libraryFiles = libraryFiles.filter((f) => f.lib !== lib || f.file !== file);
  visited = visited.filter((v) => v.lib !== lib || v.file !== file);
  rememberLibraryFiles();
  await showPrevious();
}

/** Takes a removed collection's sources off the strip. */
async function dropLibraryFiles(name) {
  const shown = currentLib === name;
  libraryFiles = libraryFiles.filter((f) => f.lib !== name);
  visited = visited.filter((v) => v.lib !== name);
  rememberLibraryFiles();
  if (shown) await showPrevious();
  else await refreshFiles();
}

async function refreshWorkspaces() {
  const all = await workspace.names();
  const active = workspace.active();
  workspaceEl.replaceChildren(...all.map((name) => {
    const option = document.createElement('option');
    option.value = name;
    option.textContent = name;
    option.selected = name === active;
    return option;
  }));
  // Deleting the one you are in would leave the engine's current directory
  // pointing at nothing, so it is switch-away-then-delete by construction.
  document.getElementById('delete-workspace').disabled = all.length < 2;
}

/** Opens a workspace file in the editor, saving whatever was there first.
 *  Returns false when there is no such file — which is also how the debugger
 *  declines to navigate to a frame that lives outside the workspace. */
async function openWorkspaceFile(name) {
  const text = await workspace.read(name);
  if (text === null) return false;
  await saveBuffer();               // whichever place the open file lives in
  editingWorkspaceFile(name);
  await editor.setText(text);
  await refreshFiles();
  return true;
}

async function refreshFiles() {
  // Runs after every change of which file is on screen, so it is also the
  // one place that tells the debug gutter to show THAT file's dots, and the
  // Consult button whether it loads that file.
  debugUi.fileChanged();
  syncConsultButton();
  const names = await workspace.list();
  const chips = names.map((name) => {
    const item = document.createElement('button');
    item.type = 'button';
    item.className = 'file' + (currentLib === null && name === currentFile ? ' current' : '');
    item.textContent = name;
    item.title = `open ${name}`;
    item.addEventListener('click', () => openWorkspaceFile(name));
    return item;
  });

  // A library source is not one of the workspace's files, so its chip says
  // where it is from, and the button beside the editor closes it rather than
  // deleting it.
  for (const f of libraryFiles) {
    const item = document.createElement('button');
    item.type = 'button';
    item.className = 'file lib'
      + (currentLib === f.lib && currentFile === f.file ? ' current' : '');
    item.textContent = `library(${f.lib}) ${f.file}`;
    item.title = `open ${f.file} from library ${f.lib}`;
    item.addEventListener('click', () => openLibraryFile(f.lib, f.file));
    chips.push(item);
  }
  filesEl.replaceChildren(...chips);
  const deleteButton = document.getElementById('delete-file');
  deleteButton.textContent = currentLib === null ? 'Delete file' : 'Close file';
  deleteButton.title = currentLib === null ? 'delete this file from the workspace'
    : 'close this library source; it stays in its library';
  // The open file has to be the one you can see, whatever the strip was
  // scrolled to before: `nearest` so it moves the strip and not the page.
  filesEl.querySelector('.current')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  updateFileNav();
}

/** Opens a workspace. Its files are a different program, so the engine starts
 *  over — with a word first if there was anything to lose. False when it was
 *  not opened. */
async function openWorkspace(name, { confirm = true } = {}) {
  if (name === workspace.active()) return true;
  if (confirm && (consultedSomething || pending || stepping)) {
    const ok = await ask(
      `Open workspace “${name}”?`,
      'A workspace is a separate program, so the engine starts fresh: what is '
      + 'loaded now, and any query in progress, are discarded.',
      'Open');
    if (!ok) { workspaceEl.value = workspace.active(); return false; }
  }
  await abandonQuery();
  await saveBuffer();

  const err = await workspace.setActive(name);
  if (err) { emit(`% ${err}\n`, 'error'); await refreshWorkspaces(); return false; }
  // In debug mode the fresh engine must be debug-compiled again for the new
  // workspace (onWorkspaceChanged does that); otherwise a plain reset.
  if (debugUi.active()) await debugUi.onWorkspaceChanged();
  else await session.resetEngine();
  consultedSomething = false;
  // Different files, so possibly different imports: a background build should
  // re-aim at what THIS workspace uses.
  consultEpoch++;
  settings.update({ workspace: name });

  const files = await workspace.list();
  editingWorkspaceFile(files[0] ?? 'scratch.pl');
  if (files.length === 0) await workspace.write(currentFile, '');
  await editor.setText((await workspace.read(currentFile)) ?? '');
  await refreshWorkspaces();
  await refreshFiles();
  emit(`% workspace ${name} — the engine is fresh\n`, 'note');
  return true;
}

workspaceEl.addEventListener('change', () => openWorkspace(workspaceEl.value));

document.getElementById('new-workspace').addEventListener('click', async () => {
  const name = await askFor('New workspace', '');
  if (!name) return;
  const err = await workspace.create(name);
  if (err) { emit(`% ${err}\n`, 'error'); return; }
  await refreshWorkspaces();
  await openWorkspace(name);
});

document.getElementById('delete-workspace').addEventListener('click', async () => {
  const doomed = workspace.active();
  const count = (await workspace.list()).length;
  const ok = await ask(
    `Delete workspace “${doomed}”?`,
    `Its ${count} file(s) are deleted from this browser's storage. This cannot `
    + 'be undone — export the workspace first if you want to keep it.',
    'Delete');
  if (!ok) return;

  // Move out of it before removing it: the active workspace is the engine's
  // current directory.
  const others = (await workspace.names()).filter((n) => n !== doomed);
  await openWorkspace(others[0], { confirm: false });
  const err = await workspace.removeWorkspace(doomed);
  emit(err ? `% ${err}\n` : `% deleted workspace ${doomed}\n`, err ? 'error' : 'note');
  // The workspace is gone; its remembered breakpoints go with it.
  if (!err) debugUi.forgetWorkspace(doomed);
  await refreshWorkspaces();
});

document.getElementById('export-workspace').addEventListener('click', async () => {
  await saveBuffer();
  try {
    emit(`% exported ${await workspace.exportZip()}\n`, 'note');
  } catch (ex) {
    emit(`% export failed: ${ex && ex.message ? ex.message : ex}\n`, 'error');
  }
});

// --- files ---------------------------------------------------------------

document.getElementById('open-file').addEventListener('click', async () => {
  // The picker opens first, in the click: a browser that wants a user's
  // gesture for it does not see one after an await. What you typed is saved
  // while it is open, and before what you picked comes in: it belongs to the
  // file you were on whether you go on to open that same file, a different
  // one, or nothing at all. (Saved after, reopening the file you were editing
  // wrote the stale buffer back over what had just arrived.)
  const picking = workspace.pickFiles();
  await saveBuffer();               // may be a library file: it saves where it belongs
  const arrived = await workspace.acceptFiles(await picking, async (name) =>
    (await askChoice(
      `Replace “${name}” in this workspace?`,
      'The file you picked holds different text from the copy here. '
      + 'Replacing it discards this workspace’s own.',
      [{ value: null, label: 'Keep mine' },
       { value: 'replace', label: 'Replace', primary: true }])) === 'replace');
  if (arrived.length === 0) return;
  editingWorkspaceFile(arrived[0].name);
  await editor.setText((await workspace.read(currentFile)) ?? '');
  await workspace.persist();
  await refreshFiles();
  const opened = arrived.filter((f) => !f.kept).map((f) => f.name);
  const kept = arrived.filter((f) => f.kept).map((f) => f.name);
  if (opened.length > 0) emit(`% opened ${opened.join(', ')}\n`, 'note');
  if (kept.length > 0) emit(`% kept this workspace's ${kept.join(', ')}\n`, 'note');
});

document.getElementById('download-file').addEventListener('click', async () => {
  await saveBuffer();
  const saved = await workspace.saveFile(currentFile, program());
  emit(`% saved ${saved}\n`, 'note');
});

// Keys that mean something here rather than to the browser.
//
// Ctrl-Enter loads the buffer. Not a Ctrl-letter: there is no letter free
// across browsers — B, I and M open a sidebar, page info or mute the tab in
// Firefox; E, K and L go to the address bar; J, D, P, R, U, W are taken
// everywhere. Ctrl-Enter is claimed by none of them, and it is already what
// "run this" means in SWISH, Jupyter and every playground of this shape.
//
// Ctrl-S saves the FILE. The browser's own meaning here — download this HTML —
// is never what someone editing a program wants.
addEventListener('keydown', async (e) => {
  if (!(e.ctrlKey || e.metaKey) || e.altKey) return;
  if (e.key === 'Enter') {
    e.preventDefault();
    // Focus the query box FIRST: consulting is always followed by querying,
    // and moving focus after the await can lose to an editor refocus.
    queryInput.focus();
    await consultBuffer('% consulted.\n');
    return;
  }
  if (e.key.toLowerCase() === 's') {
    e.preventDefault();
    await saveBuffer();
    emit(`% saved ${currentFile}\n`, 'note');
  }
});

document.getElementById('new-file').addEventListener('click', async () => {
  const name = await askFor('New file', 'program.pl');
  if (!name) return;
  await saveBuffer();               // may be a library file: it saves where it belongs
  await workspace.write(name, '');
  editingWorkspaceFile(name);
  await editor.setText('');
  await workspace.persist();
  await refreshFiles();
});

document.getElementById('delete-file').addEventListener('click', async () => {
  // A library file is not the workspace's to delete: it belongs to the
  // collection, so the button closes it.
  if (currentLib !== null) {
    await closeLibraryFile();
    return;
  }
  const doomed = currentFile;
  const ok = await ask(
    `Delete “${doomed}”?`,
    'Its text is deleted from this browser. Whatever you already consulted '
    + 'stays in the engine until you consult again.',
    'Delete');
  if (!ok) return;

  // Deliberately NOT saving the buffer first: that would write the file back
  // out on the way to deleting it.
  await workspace.remove(doomed);
  const left = await workspace.list();
  const next = left[0] ?? 'scratch.pl';
  if (left.length === 0) await workspace.write(next, '');
  editingWorkspaceFile(next);
  await editor.setText((await workspace.read(next)) ?? '');
  await workspace.persist();
  await refreshFiles();
  emit(`% deleted ${doomed}\n`, 'note');
});

// --- sharing -------------------------------------------------------------
// No server to store anything on, so the program travels in the URL fragment —
// which browsers never send anywhere. Sharing a link does not hand the code to
// a third party.

// The fragment reads `#<label>~<payload>`: a name a person can recognise before
// the encoded part. The label is decoration — the payload says what it is — so a
// hand-edited one cannot make the loader do the wrong thing.
const SHARE_MARK = '~';
const labelFor = (name) => name.replace(/[^A-Za-z0-9._-]/g, '_').slice(0, 40);

document.getElementById('share').addEventListener('click', async () => {
  shareDialog.showModal();
  const what = await new Promise((resolve) =>
    shareDialog.addEventListener('close', () => resolve(shareDialog.returnValue), { once: true }));
  if (what !== 'file' && what !== 'workspace') return;

  let label, payload;
  if (what === 'file') {
    await saveBuffer();
    label = labelFor(currentFile);
    payload = await session.shareFile(currentFile, program(), queryInput.value);
  } else {
    await saveBuffer();
    label = labelFor(workspace.active());
    payload = await session.shareWorkspace(queryInput.value);
  }

  // The link goes to the clipboard and nowhere else. Putting it in the address
  // bar would leave YOUR page sitting on a share link, so reloading would
  // re-open what you just shared.
  const url = location.origin + location.pathname + '#' + label + SHARE_MARK + payload;
  try {
    await navigator.clipboard.writeText(url);
    emit(`% link copied — ${what}, ${url.length} characters\n`, 'note');
  } catch {
    emit(`% link: ${url}\n`, 'note');
  }
});

/** Same name, same text — then there is nothing to do. */
const sameText = (a, b) => (a ?? null) === (b ?? null);

/**
 * Writes one file a link brought, asking before replacing anything.
 *
 * A file that is not here yet, or that is here and identical, needs no
 * question. Only a DIFFERENT file of the same name is a decision, and it is the
 * user's. `state.policy` carries an Always/Never through the rest of THIS
 * link's files, so a workspace of twenty does not ask twenty times.
 *
 * @returns 'written' | 'kept' | 'stopped'
 */
async function mergeSharedFile(file, state) {
  const existing = await workspace.read(file.name);
  if (existing === null) { await workspace.write(file.name, file.text); return 'written'; }
  if (sameText(existing, file.text)) return 'kept';

  if (state.policy === 'never') return 'kept';
  if (state.policy !== 'always') {
    const answers = [
      { value: 'yes', label: 'Yes', primary: true },
      { value: 'no', label: 'No' },
    ];
    // Always / Never only mean something while files remain to ask about.
    if (state.remaining > 1) {
      answers.push({ value: 'always', label: 'Always' }, { value: 'never', label: 'Never' });
    }
    const answer = await askChoice(
      `Replace ${file.name}?`,
      `You already have a ${file.name}, and the link's is different. Replacing `
      + 'it overwrites what is in this workspace.',
      answers);
    if (answer === 'always' || answer === 'never') state.policy = answer;
    if (answer === 'no' || answer === '') return 'kept';
    if (answer === 'never') return 'kept';
  }
  await workspace.write(file.name, file.text);
  return 'written';
}

/** Merges every file of a share into the active workspace, reporting what
 *  happened once rather than file by file. */
async function mergeSharedFiles(files) {
  const state = { policy: null, remaining: files.length };
  let written = 0, kept = 0;
  for (const file of files) {
    const outcome = await mergeSharedFile(file, state);
    state.remaining--;
    if (outcome === 'written') written++; else kept++;
  }
  await workspace.persist();
  return { written, kept };
}

/**
 * Opens what a link carried.
 *
 * Nothing is ever overwritten, and nothing is duplicated either: what arrives is
 * compared against what is already here, and only a DIFFERENT thing of the same
 * name gets a name of its own. Following the same link twice therefore leaves
 * one copy, not a trail of them.
 */
async function openShared(shared) {
  if (shared.kind === 'file') {
    const [file] = shared.files;
    if (!file) return;
    const { written } = await mergeSharedFiles([file]);
    editingWorkspaceFile(file.name);
    await editor.setText((await workspace.read(file.name)) ?? '');
    await refreshFiles();
    emit(written
      ? `% loaded ${file.name} from a shared link\n`
      : `% opened your own ${file.name} — the link's is the same or you kept yours\n`,
      'note');
    return;
  }

  // A workspace: the link names one, and that is the one it goes into. A new
  // name is created; an existing one is merged into, file by file, asking
  // before anything of yours is replaced.
  const target = shared.label || 'shared';
  const existing = await workspace.names();
  if (!existing.includes(target)) {
    const err = await workspace.create(target);
    if (err) { emit(`% ${err}\n`, 'error'); return; }
    // FILLED before it is opened: opening an empty workspace seeds it with an
    // empty scratch.pl, which would then sit next to the files that arrived.
    for (const file of shared.files) await workspace.write(file.name, file.text, target);
    await workspace.persist(target);
    if (!await openWorkspace(target)) {
      await refreshWorkspaces();
      emit(`% workspace ${target} from the link is in the list, and was not opened\n`, 'note');
      return;
    }
    emit(`% loaded workspace ${target} from a shared link\n`, 'note');
  } else {
    if (!await openWorkspace(target)) {
      emit('% the link was not opened\n', 'note');
      return;
    }
    const { written, kept } = await mergeSharedFiles(shared.files);
    emit(`% workspace ${target}: ${written} file(s) from the link, ${kept} of yours kept\n`,
         'note');
  }

  const here = await workspace.list();
  editingWorkspaceFile(here[0] ?? 'scratch.pl');
  await editor.setText((await workspace.read(currentFile)) ?? '');
  await refreshWorkspaces();
  await refreshFiles();
}

/** Reads a share out of the URL fragment, if there is one there. */
async function openSharedFromHash() {
  const found = /^#[^~]*~(.+)$/.exec(location.hash);
  if (!found) return false;
  const unpacked = await session.shareDecode(found[1]);
  if (!unpacked) { emit('% that link could not be read\n', 'error'); return false; }
  await openShared(unpacked);
  queryInput.value = unpacked.query;
  // The link has been applied, so the page stops standing on it: the address
  // goes back to the plain site. That is also what makes the SAME link work a
  // second time — a browser already sitting on a URL does not navigate to it
  // again, and a fragment that never changes fires no event.
  history.replaceState(null, '', location.pathname + location.search);
  return true;
}

// Pasting a link into the address bar of a page that is ALREADY open changes
// only the fragment, and a fragment change does not reload anything — the
// browser fires this instead. Without it a link appeared to do nothing until
// the page was refreshed by hand. (Our own Share button uses replaceState,
// which deliberately does not fire it: sharing must not re-open what you are
// already looking at.)
addEventListener('hashchange', () => openSharedFromHash());

/**
 * Loads the buffer into the engine. The buffer IS a file, so it is saved first:
 * what ran and what is stored are the same text. Reports either way, and
 * returns whether it loaded.
 */
async function consultBuffer(note) {
  if (!consultable(currentFile)) {
    emit(`% ${currentFile} is not a Prolog source: Consult loads .pl, .pro and .prolog files\n`, 'note');
    return false;
  }
  // Loading a program ends any query still open over the old one — running, or
  // waiting for the next solution. Otherwise `;` would go on asking a search
  // whose clauses have been replaced underneath it.
  await abandonQuery();
  await saveBuffer();
  // In debug mode a workspace file is consulted BY ITS FILE (it was just
  // saved), so its debug sites — and everyone's breakpoints — key by the
  // file's name instead of the anonymous buffer. A library file keeps the
  // buffer path either way.
  const err = await whileConsulting(
    () => withBusy('consulting', () =>
      debugUi.active() && currentLib === null
        ? workspace.consultFile(currentFile)
        : session.consult(program(), currentDialect)));
  if (!err) {
    editor?.markError(null);
    // Operators the program declared are now in the table, so the buffer's
    // colouring can change on consult — repaint it.
    editor?.repaint();
    // A reconsult replaced the compiled clauses: in debug mode the engine-side
    // breakpoints are re-applied against the new code.
    await debugUi.afterConsult();
    consultedSomething = true;
    wasmAllTick();
    // No time: time/1 says how long, when asked.
    emit(note, 'note');
    return true;
  }
  emit(err + '\n', 'error');
  // A parse error names its position; put it on the editor too, so the report
  // and the text the user has to fix are not in different places.
  const at = /(\d+):(\d+):/.exec(err);
  if (at) editor?.markError(Number(at[1]), Number(at[2]), err);
  return false;
}

// Whether this engine has been given a program — what makes switching workspace
// worth a word first.
let consultedSomething = false;

/** Whether Consult loads this file: a Prolog source, or a name with no
 *  extension. A workspace may hold other files, a program's data or another
 *  language's source, which a query loads its own way. */
const consultable = (name) => libraries.isSource(name) || !/\.[^./]+$/.test(name);

/** The Consult button says whether the file on screen is one it loads. */
function syncConsultButton() {
  const button = document.getElementById('consult');
  const yes = consultable(currentFile);
  button.disabled = !yes;
  button.title = yes ? 'load this program into the engine (Ctrl-Enter)'
    : `${currentFile} is not a Prolog source: Consult loads .pl, .pro and .prolog files`;
}

document.getElementById('consult').addEventListener('click',
  () => consultBuffer('% consulted.\n'));

// --- boot ----------------------------------------------------------------

const config = settings.load();
theme.attach(document.getElementById('theme'), config.theme,
             (choice) => settings.update({ theme: choice }));
layout.init();

// isolate.js (a plain script, ahead of this module) has already decided what
// to do about cross-origin isolation. Aborting boot is CONTROL FLOW here, not
// a failure — the marked throw below is skipped by the script-error reporter,
// whose "% script error: reloading to isolate the page" used to be the only
// thing a user saw when the wait outlived the hide.
function explainIsolationFailure() {
  // Booting anyway is not an option: the published runtime is the THREADED
  // one, and it asserts on SharedArrayBuffer before answering anything. The
  // old fallback message promised a shared-thread engine that no longer
  // exists in this build — what actually happened was that assert.
  startup.end();
  freshLine();
  emit('% the engine needs cross-origin isolation (SharedArrayBuffer) and this'
     + ' page has not managed it yet — the worker that provides it did not'
     + ' take control of this load.\n', 'error');
  emit('% if the worker is still installing, this page will reload itself'
     + ' when it is ready. Otherwise F5 almost always fixes it.\n', 'note');
  // The terminal case, seen in the wild: a browser-side worker registration
  // so corrupted that every operation on it hangs. No page can remove it;
  // only the user can. Say the action, not the diagnosis.
  emit('% if it KEEPS happening: clear this site\'s data (padlock icon next'
     + ' to the address → site settings → delete data) and reload —'
     + ' a corrupted worker registration can only be removed from outside the'
     + ' page. file:// and some private windows cannot isolate at all;'
     + ' self-hosting works with COOP/COEP headers'
     + ' (docs/guide/webshumway.md).\n', 'note');
  setPending(false);
}
if (!crossOriginIsolated) {
  if (window.shumwayIsolationFailed) {
    explainIsolationFailure();
  } else {
    // The dance window: isolate.js is installing the worker and will reload.
    // Normally invisible (the page is hidden and the reload is milliseconds
    // away); on a slow connection the hide times out and THIS text is what
    // the visitor reads while the install keeps going underneath.
    startup.step('Setting up the first visit');
    emit('% first visit setup: installing the worker that lets this page run'
       + ' the engine. The page reloads itself when it is ready.\n', 'note');
    window.addEventListener('shumway-isolation-failed',
      explainIsolationFailure, { once: true });
  }
  throw new Error(ISOLATION_ABORT);
}

// --- debug (spike) -------------------------------------------------------
// Console-driven, no UI yet: `shumwayDebug.*` in the devtools console drives
// the loop breakpoint → stop → frames → resume. The stop event lands here —
// while stopped, the query's own promise simply stays pending.
function onDebugStop(stop) {
  // An installed hook takes the stop first (the selftest awaits it this way);
  // then the debug UI, when its mode is on; the console fallback serves
  // whoever drove the engine directly through window.shumwayDebug.
  if (window.shumwayDebug.onStop) { window.shumwayDebug.onStop(stop); return; }
  if (debugUi.active()) { debugUi.onStop(stop); return; }
  emit(`% stopped (${stop.reason}) at ${stop.file}:${stop.line} — ${stop.goal}\n`, 'note');
  emit(`%   frames + vars in the devtools console; `
     + `resume: shumwayDebug.resume('continue'|'into'|'over'|'out')\n`, 'note');
  console.log('[shumway debug] stopped', stop);
  console.table(stop.frames.map((f) => ({
    frame: `${f.name}/${f.arity}`,
    at: `${f.file}:${f.line}`,
    vars: f.vars.map((v) => `${v.name} = ${v.value}`).join(', '),
    residuals: f.residuals.map((r) => r.goals).join(', '),
  })));
}
window.shumwayDebug = {
  enable: () => session.debugEnable(),
  bp: (line, file = '<string>') => session.debugBreakpoint(file, line, true),
  bpOff: (line, file = '<string>') => session.debugBreakpoint(file, line, false),
  resume: (mode = 'continue') => session.debugResume(mode),
  toggle: () => debugUi.toggle(),
};

// A runtime that stops answering cannot be started again from here: the
// page says so, once. In the transcript, which keeps what is written to it:
// the status line is written over by whatever happens next.
session.onRuntimeStopped(() => {
  const text = "The page's runtime stopped answering, and only reloading the page starts it again. "
    + 'Copy what you changed in the editor first: it may not be saved.';
  startup.end();
  emit(`\n% ${text}\n\n`, 'error');
  document.body.classList.add('runtime-stopped');
});

emit(await session.boot(emitEngineOutput, askForInput, emitDiagnostic, onDebugStop, emitNote, startup.step,
  initializationRunning) + '\n\n', 'note');
setPending(false);
startup.step('Bringing back your files');

editor = attach(
  programEl, session.highlight, await session.highlightKinds(), session.complete);

workspace.init(session.exports());
libraries.init(session.exports());
debugUi.init({
  emit, statusEl, consultBuffer,
  editorEl: programEl,
  getText: program,
  // The file whose lines the gutter's dots belong to — null for a library
  // file, where breakpoints are not offered.
  getFile: () => (currentLib === null ? currentFile : null),
  // Which workspace the breakpoints belong to — deleting it forgets them.
  getWorkspace: () => workspace.active(),
  // Clicking a stack frame in another workspace file navigates to it.
  openFile: openWorkspaceFile,
});

// Settings of another version are discarded rather than guessed at (see
// settings.js), and the stored files were written against the layout they
// described — so they go too. Prototype policy, stated where it happens.
if (settings.wasDiscarded()) {
  await workspace.forgetStorage();
  emit('% stored settings were from another version and have been reset\n', 'note');
} else {
  await workspace.forgetLegacyStorage();
}

// Files: bring back whatever the last session left, then open the workspace it
// was left in.
workspace.onStorageProblem((problem) => (problem
  ? emit(`% ${problem}\n`, 'error')
  : emit('% files are saved in this browser again\n', 'note')));
libraries.setPersistent(await workspace.probe());
const restored = await workspace.restoreAll(
  (done, total) => startup.step('Bringing back your files', done, total));
// The libraries' sources come back now; their bundles while the page is in use
// (see libraries.js). A consult or a query waits for those.
const storedLibs = await libraries.restoreSources();
const bundlesBack = libraries.restoreBundles(storedLibs,
  (collection, library) => startup.step(`Bringing back library(${library}) of ${collection}`),
  // Came as its bundle alone, in a format this Shumway does not read.
  (collection, library) => emit(`% library(${library}) of ${collection}: its bundle uses a format`
    + ' of compiled code that this Shumway cannot read. Import it again in the current format.\n', 'error'));
bundlesBack.then(() => {
  if (storedLibs.length > 0) emit(`% ${storedLibs.length} library(ies) restored\n`, 'note');
});
// The examples workspace reappears whenever it is ABSENT: deleting it and
// reloading is how you ask for a fresh, current copy of the examples. (The
// old once-ever flag respected deletion forever — which also meant an updated
// example could never reach an existing profile.)
if (!(await workspace.names()).includes('examples')) await workspace.seedExamples();
// An example added since this profile was created still arrives: seeding only
// the files it lacks leaves anything edited here untouched.
else await workspace.seedExamples(true);
const known = await workspace.names();
await workspace.setActive(known.includes(config.workspace) ? config.workspace : 'scratch');
await refreshWorkspaces();

const inWorkspace = await workspace.list();
// The file that was on screen, if it is still here; the first one otherwise.
editingWorkspaceFile(
  inWorkspace.includes(config.openFile) ? config.openFile
    : inWorkspace[0] ?? 'scratch.pl');
if (inWorkspace.length === 0) await workspace.write(currentFile, '');

// A shared link brings its own files. They are ADDED — never written over what
// is already here — so following a link cannot destroy someone's work.
await editor.setText((await workspace.read(currentFile)) ?? '');
// The library sources that were open come back as chips; one whose library has
// gone since is dropped.
for (const [lib, file] of config.libraryFiles ?? []) {
  let text = null;
  try { text = await libraries.read(lib, file); } catch { /* not a library name now */ }
  if (text !== null) libraryFiles.push({ lib, file, saved: text });
}
rememberLibraryFiles();
const linked = await openSharedFromHash();
// A link brings its own file to the screen; otherwise the library source that
// was on screen is again.
const [shownLib, shownFile] = config.openLibraryFile ?? [];
if (!linked && libraryFile(shownLib, shownFile)) await openLibraryFile(shownLib, shownFile);
await editor.repaintNow();
await refreshFiles();
// The debugger's memory: breakpoints, watches, and the mode itself come back
// the way the theme does. Re-entering the mode restarts the engine
// debug-compiled and reconsults, which also re-binds the dots. What a link
// brought is not run until the reader says so.
if (debugUi.restore() && location.hash !== '#selftest') {
  await debugUi.toggle({ consult: !linked });
  if (linked) emit('% press Consult to load the program of the link\n', 'note');
}
if (restored > 0) emit(`% ${restored} file(s) restored\n`, 'note');
else if (!workspace.persistent())
  emit('% this browser has no origin-private storage — files last for this session only\n', 'note');
if (!settings.persistent())
  emit('% this browser will not store preferences — the theme lasts for this session only\n', 'note');

// Offline. Registered after boot so it never competes with the runtime download
// on a first visit; the second visit is the one that benefits. (On a host that
// needs the worker for isolation, ensureIsolated already registered it — this
// is the case where the server sends the headers itself and the worker is only
// wanted for offline.)
if ('serviceWorker' in navigator && location.protocol !== 'file:') {
  navigator.serviceWorker.register('sw.js')
    .then(warmOfflineCache)
    .catch(() => { emit('% offline support unavailable in this browser\n', 'note'); });
}

/**
 * Puts this page's own assets in the offline cache.
 *
 * The worker caches what passes THROUGH it, and where the server sends the
 * isolation headers itself there is no first-visit reload — so everything the
 * page loaded was fetched before the worker was controlling anything, and the
 * cache ended up holding the four shell files and nothing else. Going offline
 * after that first visit did not boot: measured, 4 entries against 56.
 *
 * Asking for them a second time, once the worker IS in charge, is what files
 * them. It costs requests rather than bytes — the browser's HTTP cache answers
 * them, and on a later visit the worker answers from its own cache without
 * touching the network at all.
 */
async function warmOfflineCache() {
  try {
    await navigator.serviceWorker.ready;
    if (!navigator.serviceWorker.controller) {
      await new Promise((resolve) => navigator.serviceWorker
        .addEventListener('controllerchange', resolve, { once: true }));
    }
    const queue = [...new Set(performance.getEntriesByType('resource')
      .map((entry) => entry.name)
      .filter((url) => url.startsWith(location.origin)))];
    // A few at a time, behind whatever the user is already doing.
    const worker = async () => {
      while (queue.length > 0) {
        try { await fetch(queue.shift(), { cache: 'force-cache' }); }
        catch { /* no network: there is nothing to warm and nothing to report */ }
      }
    };
    await Promise.all(Array.from({ length: Math.min(4, queue.length) }, worker));
  } catch { /* no worker, or it never took control: the session is unaffected */ }
}

// The page can be used from here. What it is doing stays on show until the
// stored libraries are back too: a goal or a consult waits for them.
document.body.classList.remove('starting');
bundlesBack.finally(() => startup.end());
queryInput.focus();
if (askedWhileStarting) document.getElementById('query-form').requestSubmit();

const persistMode = /^#persist=(write|check)$/.exec(location.hash);
if (persistMode) {
  try {
    await (await import('./selftest.js')).persistProbe(workspace, emit, persistMode[1]);
  } catch (ex) { emitFailure('persist probe', ex); }
} else if (location.hash.startsWith('#wasmscalar')) {
  // #wasmscalar: where should the WAM's scalars live? Locals are registers but
  // need a prologue and an epilogue; imported globals need neither but may not
  // be registers. These are the hottest reads and writes in the engine.
  try {
    const spec = /^#wasmscalar=(\d+)x(\d+)$/.exec(location.hash);
    const iterations = spec ? Number(spec[1]) : 20000000;
    const rounds = spec ? Number(spec[2]) : 5;
    const report = await session.exports().WasmScalarHomeProbe(iterations, rounds);
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmscalar';
    pre.textContent = report;
    document.body.appendChild(pre);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }
  } catch (ex) {
    const t = 'scalar probe STOPPED: ' + (ex && ex.message ? ex.message : ex);
    emit(t);
    try { await fetch('/collect', { method: 'POST', body: t }); } catch { }
  }
  try { window.close(); } catch { }
} else if (location.hash.startsWith('#wasmthread')) {
  // #wasmthread: is engine work pinned to one thread? A module is registered
  // in the calling thread's own function table, so a pool that hands out a
  // different thread each time makes every module pay registration again.
  try {
    const report = await session.exports().WasmThreadProbe(8);
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmthread';
    pre.textContent = report;
    document.body.appendChild(pre);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }
  } catch (ex) {
    const t = 'thread probe STOPPED: ' + (ex && ex.message ? ex.message : ex);
    emit(t);
    try { await fetch('/collect', { method: 'POST', body: t }); } catch { }
  }
  try { window.close(); } catch { }
} else if (location.hash.startsWith('#notebook')) {
  // #notebook, or #notebook=<sessions>[&threads=<pool>]: notebook sessions
  // driven as a kernel drives them (ADR-068).
  let closing;
  try {
    const count = parseInt(location.hash.split('=')[1] ?? '2', 10) || 2;
    const { run } = await import('./notebookprobe.js');
    const lines = [];
    closing = await run(count, (line) => { lines.push(line); emit(line); });
    emit(closing);
    closing = lines.join('') + closing;
  } catch (ex) {
    closing = '--- notebook probe: done (STOPPED: ' + (ex && ex.message ? ex.message : ex) + ') ---\n';
    emit(closing);
  }
  try { await fetch('/collect', { method: 'POST', body: closing }); } catch { }
} else if (location.hash.startsWith('#sessionsmem')) {
  // #sessionsmem=<sessions>[&what=<level>][&threads=<pool>]: what a session
  // costs (ADR-068).
  try {
    const count = parseInt(location.hash.split('=')[1] ?? '4', 10) || 4;
    const before = session.wasmMemoryBytes();
    const what = /[#&]what=(\w+)/.exec(location.hash)?.[1] ?? 'clpfd';
    const report = await session.exports().SessionsMemoryProbe(count, what);
    const after = session.wasmMemoryBytes();
    const mb = (bytes) => (bytes / 1048576).toFixed(1);
    emit(`note the runtime's memory: ${mb(before)} MB before, ${mb(after)} MB after; `
       + `threads asked for at boot: ${session.threadPoolSize()}\n`);
    emit(report);
  } catch (ex) {
    emit('--- sessions memory probe: done (STOPPED: ' + (ex && ex.message ? ex.message : ex) + ') ---\n');
  }
} else if (location.hash.startsWith('#sessions')) {
  // #sessions, or #sessions=<rounds>: two sessions beside the page's own, each
  // with its engine, thread and tier (ADR-068), run against each other.
  try {
    const rounds = parseInt(location.hash.split('=')[1] ?? '3', 10) || 3;
    const report = await session.exports().SessionsProbe(rounds);
    emit(report);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }
  } catch (ex) {
    const t = '--- sessions probe: STOPPED: ' + (ex && ex.message ? ex.message : ex) + ' ---\n';
    emit(t);
    try { await fetch('/collect', { method: 'POST', body: t }); } catch { }
  }
} else if (location.hash.startsWith('#wasmsplit')) {
  // #wasmsplit, or #wasmsplit=<hops>x<rounds>. Phase 0 of the many-modules
  // arc: two modules hand control to each other with return_call_indirect
  // through this thread's function table, never returning to the host. G0 is
  // the gate that can kill the arc and it is a property, not a speed --
  // millions of hops in bounded stack. Everything runs in C#; the page starts
  // it and posts the report back, because a page cannot write to disk.
  try {
    // A negative round count means: carry the WAM scalar set on every
    // hop, which is what a real crossing does.
    const spec = /^#wasmsplit=(\d+)x(-?\d+)$/.exec(location.hash);
    const hops = spec ? Number(spec[1]) : 10000000;
    const rounds = spec ? Number(spec[2]) : 5;
    emit(`--- wasm split spike: ${hops} hops x${rounds} ---\n`);
    const report = await session.exports().WasmSplitProbe(hops, rounds);
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmsplit';
    pre.textContent = report;
    document.body.appendChild(pre);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }
  } catch (ex) {
    const t = 'split spike STOPPED: ' + (ex && ex.message ? ex.message : ex);
    emit(t + '\n');
    try { await fetch('/collect', { method: 'POST', body: t }); } catch { }
  }
  // A headless run has its answer; leaving the page open just holds the
  // browser's profile singleton against the next run.
  try { window.close(); } catch { }
} else if (location.hash.startsWith('#wasmspike')) {
  // #wasmspike, or #wasmspike=<iterations>x<rounds>. Everything runs in C#:
  // it holds the module bytes, registers them per thread through the C shim's
  // EM_JS (each worker has its OWN function table; only the memory is
  // shared), and calls through a single call_indirect. The page only starts
  // it and shows the report.
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  try {
    const spec = /^#wasmspike=(\d+)x(\d+)$/.exec(location.hash);
    const iterations = spec ? Number(spec[1]) : 3000000;
    const rounds = spec ? Number(spec[2]) : 3;
    emit(`--- wasm spike: ${iterations} iterations x${rounds} ---\n`);
    mark('probe: starting, ' + iterations + ' x' + rounds);

    const report = await session.exports().WasmProbe(iterations, rounds);
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmspike';
    pre.textContent = report;
    document.body.appendChild(pre);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }

    // Last, apart, because it may hang the worker it runs on: the raw calli
    // with an index that IS valid for the calling thread. If it answers, the
    // first attempt's hang was the cross-thread index all along.
    mark('calli with a thread-local index...');
    mark(await session.exports().WasmCalliCheck());
    mark('cross-thread: register on one pool thread, call from another...');
    mark(await session.exports().WasmCrossThreadCheck());
    mark('all checks done');
  } catch (ex) {
    const text = `wasm spike CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    try { await fetch('/collect', { method: 'POST', body: text }); } catch { }
  }
} else if (location.hash.startsWith('#wasmtier')) {
  // #wasmtier, or #wasmtier=<rounds>: the phase-2 measurement — a tiered
  // engine (wasm Tier-1, threshold 1) against a plain Tier-0 engine over
  // the counter, nrev and tak, correctness cross-checked first.
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  try {
    const spec = /^#wasmtier=(\d+)$/.exec(location.hash);
    const rounds = spec ? Number(spec[1]) : 5;
    emit(`--- wasm tier: x${rounds} rounds ---\n`);
    mark('tier: starting rounds=' + rounds);
    const report = await session.exports().WasmTierProbe(rounds);
    mark('tier: probe returned');
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmtier';
    pre.textContent = report;
    document.body.appendChild(pre);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }
  } catch (ex) {
    const text = `wasm tier CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    try { await fetch('/collect', { method: 'POST', body: text }); } catch { }
  }
} else if (location.hash === '#wasmcompilecheck') {
  // The jit_compile pseudo-goal's export, end to end on the live session
  // engine: attach at threshold 1, run something hot through the REPL path,
  // and status must show the promotion (plus the compile-time tally).
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: 'mark: ' + t }); } catch { } };
  try {
    const lines = [];
    mark('attach 1');
    lines.push(await session.exports().JitCompileControl('1'));
    await session.consult('wloop(0).  wloop(N) :- N > 0, N1 is N - 1, wloop(N1).');
    mark('wloop query');
    const err = await session.start('wloop(50000).');
    if (err) lines.push('start error: ' + err);
    else lines.push('wloop: ' + JSON.stringify(await session.next(80)));
    lines.push(await session.exports().JitCompileControl('status'));
    // jit_compile(all): the batch runs NOW and again after a consult —
    // status must show the new predicate promoted without any query
    // having dispatched it. Registration is EAGER at install, so a module
    // the browser refuses fails the batch here, cleanly.
    mark('all');
    lines.push(await session.exports().JitCompileControl('all'));
    mark('post-all query');
    const err2 = await session.start('numlist(1, 20, L), msort(L, S), length(S, 20), wloop(1000).');
    if (err2) lines.push('post-all start error: ' + err2 + '\n');
    else lines.push('post-all: ' + JSON.stringify(await session.next(80)) + '\n');
    mark('consult later');
    await session.consult('later(0).  later(N) :- N > 0, N1 is N - 1, later(N1).');
    lines.push('tick: ' + await session.exports().JitCompileAllTick() + '\n');
    mark('later query');
    const err3 = await session.start('later(500).');
    if (err3) lines.push('later start error: ' + err3 + '\n');
    else lines.push('later: ' + JSON.stringify(await session.next(80)) + '\n');
    // A library load under `all` promotes its whole module (clpfd is
    // hundreds of predicates): status must fold it into a count, not bury
    // the user's own predicates under it.
    mark('clpfd');
    await session.consult(':- use_module(library(clpfd)).  b(X) :- X in 1..3, X #> 1.');
    lines.push('clpfd tick: ' + await session.exports().JitCompileAllTick() + '\n');
    mark('final status');
    lines.push(await session.exports().JitCompileControl('status'));
    // A library the page compiles under the tier carries its wasm module:
    // loading it installs the predicates from the archive, and status counts
    // them among the baked instead of the compiled.
    mark('library archive');
    {
      const collection = 'wcc_libs';
      await libraries.remove(collection);
      await libraries.create(collection, '');
      await libraries.write(collection, 'wccl.pl',
        ':- module(wccl, [wrev/2]).\nwrev(L, R) :- wrev(L, [], R).\n' +
        'wrev([], A, A).\nwrev([X|Xs], A, R) :- wrev(Xs, [X|A], R).\n');
      const baked = (status) => Number(/(\d+) baked/.exec(status)?.[1] ?? 0);
      const before = baked(await session.exports().JitCompileControl('status'));
      lines.push('library compile: ' + JSON.stringify(await libraries.compile(collection, 'wccl', true)) + '\n');
      await session.consult(':- use_module(library(wccl)).');
      const errL = await session.start('numlist(1, 100, L), wrev(L, R), R = [100|_].');
      if (errL) lines.push('library start error: ' + errL + '\n');
      else lines.push('library: ' + JSON.stringify(await session.next(80)) + '\n');
      const after = baked(await session.exports().JitCompileControl('status'));
      lines.push(`library archive: ${after - before} more baked (expected 2)\n`);
      await libraries.remove(collection);
    }
    // The boards.pl shape: clpfd labeling under the tier — attvar binds,
    // wakeup drains, backtracking through promoted code. The reported
    // corruption ("reserved_invalid opcode") came from exactly this.
    mark('queens');
    await session.consult(
      'qn(N, Qs) :- length(Qs, N), Qs ins 1..N, all_distinct(Qs), qdiag(Qs).\n' +
      'qdiag([]).  qdiag([Q|Qs]) :- qoff(Q, Qs, 1), qdiag(Qs).\n' +
      'qoff(_, [], _).\n' +
      'qoff(Q, [R|Rs], D) :- Q + D #\\= R, R + D #\\= Q, D1 is D + 1, qoff(Q, Rs, D1).\n');
    lines.push('queens tick: ' + await session.exports().JitCompileAllTick() + '\n');
    const errQ = await session.start('qn(8, Qs), labeling([], Qs), msort(Qs, [1,2,3,4,5,6,7,8]).');
    if (errQ) lines.push('queens start error: ' + errQ + '\n');
    else lines.push('queens: ' + JSON.stringify(await session.next(120)) + '\n');
    // The status right here, before anything else moves the counters: a clpfd
    // run is where the builtin exits dominate, and the ranking says which
    // builtins they are.
    lines.push(await session.exports().JitCompileControl('status'));
    // A fresh engine (restart.): the bundle's module must reinstall — interning
    // is idempotent, so the replay validation passes again — and `all` must
    // still find nothing of the prelude to compile.
    // jit_compile(off) must SURVIVE a restart: the boot skips both the
    // tier and the bundle's module, or "an engine with no wasm at all" would
    // be false the moment it booted.
    mark('off then restart');
    lines.push(await session.exports().JitCompileControl('off'));
    await session.resetEngine();
    lines.push('after off+restart:\n');
    lines.push(await session.exports().JitCompileControl('status'));
    lines.push(await session.exports().JitCompileControl('on'));
    mark('restart');
    await session.resetEngine();
    lines.push('after restart:\n');
    lines.push(await session.exports().JitCompileControl('status'));
    mark('post-restart all');
    lines.push(await session.exports().JitCompileControl('all'));
    lines.push(await session.exports().JitCompileControl('off'));
    const report = lines.join('');
    emit(report);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }
    // A headless run is done once the report is posted; without this the
    // browser lingers and the NEXT run trips over its profile singleton.
    try { window.close(); } catch { }
  } catch (ex) {
    const text = `wasmcompilecheck CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    try { await fetch('/collect', { method: 'POST', body: text }); } catch { }
    try { window.close(); } catch { }
  }
} else if (location.hash.startsWith('#wasmbench')) {
  // #wasmbench, or #wasmbench=<rounds>: phase B — five programs (counter,
  // nrev, tak, crypt, zebra), tiered against plain Tier-0, best-of-rounds
  // and the geometric mean. The report feeds docs/benchmarks/browser.md.
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  try {
    const spec = /^#wasmbench=(\d+)$/.exec(location.hash);
    const rounds = spec ? Number(spec[1]) : 5;
    emit(`--- wasm bench: x${rounds} rounds ---\n`);
    mark('bench: starting rounds=' + rounds);
    const report = await session.exports().WasmBenchProbe(rounds);
    mark('bench: probe returned');
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmbench';
    pre.textContent = report;
    document.body.appendChild(pre);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }
  } catch (ex) {
    const text = `wasm bench CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    try { await fetch('/collect', { method: 'POST', body: text }); } catch { }
  }
} else if (location.hash === '#clpzvar') {
  // The #clpz* and #wasmclpz hooks fetch 'scryerlib/': Scryer's library tree
  // served beside the page from a LOCAL checkout (gitignored). It is used as
  // input, never vendored; in a clean checkout these hooks just 404.
  // use_module(library(clpz)) reports success and loads NOTHING on a
  // page-created collection. Not the registration (re-creating does not
  // help) and not a dialect pack (scryer has no clpz entry). The two
  // remaining variables, one run: the DIALECT tag, and whether the library
  // is COMPILED first -- which is the path the page's own UI uses, and the
  // only one that reads the dialect marker explicitly (Libraries.cs).
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  const ask = async (g) => {
    await session.start(g);
    const r = await session.next(200);
    if (r.tag === 's') await session.cancel();
    return `${r.tag} ${r.text}`;
  };
  try {
    const out = [];
    const say = (t) => { out.push(t); mark('var: ' + t); };
    const manifest = await (await fetch('scryerlib/manifest.txt')).text();
    const files = manifest.split('\n').map(x => x.trim()).filter(Boolean);
    const texts = {};
    for (const f of files) texts[f] = await (await fetch('scryerlib/' + f)).text();

    // Each variant gets its OWN engine, so one cannot contaminate the next.
    async function variant(label, dialect, compileFirst) {
      await session.resetEngine();
      const c = 'v_' + label;
      await libraries.remove(c);
      await libraries.create(c, dialect);
      for (const f of files) await libraries.write(c, f, texts[f]);
      let compiled = '(not compiled)';
      if (compileFirst) {
        const t = performance.now();
        compiled = JSON.stringify(await libraries.compile(c, 'clpz', true))
                 + ` in ${Math.round(performance.now() - t)}ms`;
      }
      const t2 = performance.now();
      const err = await session.consult(':- use_module(library(clpz)).');
      const ms = Math.round(performance.now() - t2);
      const probe = await ask('catch(all_distinct([_,_]), E, true).');
      say(`[${label}] dialect=${JSON.stringify(dialect)} compile=${compiled}`);
      say(`[${label}] consult ${ms}ms -> ${err ? 'ERROR ' + err : 'null'}; `
        + `all_distinct -> ${probe}`);
      return probe.indexOf('existence_error') < 0;
    }

    const r1 = await variant('scryer_src', 'scryer', false);
    const r2 = await variant('nodialect', '', false);
    const r3 = await variant('scryer_compiled', 'scryer', true);
    say(`VERDICT scryer=${r1} nodialect=${r2} scryer+compiled=${r3}`);

    const report = 'clpz load variants:\n' + out.join('\n') + '\n';
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'clpzvar';
    pre.textContent = report;
    document.body.appendChild(pre);
    mark('VAR DONE\n' + report);
  } catch (ex) {
    const text = `clpz var CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    mark(text);
  }
} else if (location.hash === '#clpzpage') {
  // The engine ALREADY says why: TryResolveLibrary failing lands in branch
  // (4) of ExecuteUseModuleDirectiveCore, which warns "unknown library 'X'
  // ... (searched: <dirs>)" and returns null -- a silent no-op to the caller,
  // because consult's return value carries errors, not warnings. Those
  // warnings go to the PAGE (WebShumwayApp.PageWriter -> Emit -> #out), and
  // a headless run that only reads /collect never sees them. So: read #out.
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  try {
    const page = () => (document.getElementById('out')?.textContent ?? '');
    let seen = page().length;
    const newPageText = () => { const t = page(); const d = t.slice(seen); seen = t.length; return d; };

    const manifest = await (await fetch('scryerlib/manifest.txt')).text();
    const files = manifest.split('\n').map(x => x.trim()).filter(Boolean);
    const collection = 'scryer_clpz';
    await libraries.remove(collection);
    await libraries.create(collection, 'scryer');
    for (const f of files)
      await libraries.write(collection, f, await (await fetch('scryerlib/' + f)).text());
    mark(`page: wrote ${files.length}, collection files=${(await libraries.files(collection)).length}`);
    newPageText();

    const err = await session.consult(':- use_module(library(clpz)).');
    const said = newPageText();
    mark(`page: consult -> ${err ? 'ERROR ' + err : 'null'}`);
    mark('page: WHAT THE PAGE SAID DURING THE CONSULT >>>\n'
         + (said.trim() || '(nothing at all)') + '\n<<<');

    await session.start('catch(all_distinct([_,_]), E, true).');
    const r = await session.next(200);
    mark(`page: all_distinct -> ${r.tag} ${r.text}`);
    mark('page: after the probe >>>\n' + (newPageText().trim() || '(nothing)') + '\n<<<');

    // And what the engine thinks its search path IS, from Prolog.
    for (const g of ["catch(current_prolog_flag(library_directory, D), E, true).",
                     "catch(exists_source(library(clpz)), E, true).",
                     "catch(exists_source(library(lists)), E, true).",
                     "catch(use_module(library(clpz)), E, true)."]) {
      await session.start(g);
      const x = await session.next(200);
      if (x.tag === 's') await session.cancel();
      mark(`page: ${g} -> ${x.tag} ${x.text}`);
      const w = newPageText().trim();
      if (w) mark('page:   said: ' + w);
    }

    mark('PAGE DONE');
    emit('\nclpz page-instrumentation done\n');
  } catch (ex) {
    mark(`clpz page CRASHED: ${ex && ex.stack ? ex.stack : ex}`);
  }
} else if (location.hash === '#libondemand') {
  // A program consulted while the batch is still compiling an imported
  // collection: atts compiled, clpz not yet. clpz used to load from source
  // over atts' bundle, whose expansion hooks a bundle did not keep live
  // (`attribute/1` unknown at the consult, get_atts/2 at the query). Now the
  // consult compiles what it needs, and a bundle's hooks are live: the sudoku
  // and a program of its own over library(atts) both answer.
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  try {
    const page = () => (document.getElementById('out')?.textContent ?? '');
    let seen = page().length;
    const newPageText = () => { const t = page(); const d = t.slice(seen); seen = t.length; return d; };
    const collection = 'scryer';
    const m = await import('./measure.js');
    const loaded = await m.loadScryerLibrary(libraries, collection);
    mark(`ondemand: collection holds ${(await libraries.files(collection)).length} files (wrote ${loaded.files})`);
    const native = (await libraries.entries(collection))
      .filter((e) => e.state === 'native').map((e) => e.name);
    mark(`ondemand: provided by Shumway: ${native.join(', ')}`);

    const batch = buildCollection(collection);   // as an import starts it
    const compiled = async (lib) =>
      (await libraries.entries(collection)).find((e) => e.name === lib)?.compiled ?? false;
    for (let i = 0; i < 1200 && !(await compiled('atts')); i++) await idle(250);
    mark(`ondemand: atts compiled=${await compiled('atts')}, clpz compiled=${await compiled('clpz')}`);

    const consultTimed = async (text, label) => {
      newPageText();
      const t = performance.now();
      const err = await whileConsulting(() => session.consult(text, ''));
      mark(`ondemand: ${label} consult ${Math.round(performance.now() - t)}ms -> ${err ? 'ERROR ' + err : 'ok'}`);
      mark(`ondemand: ${label} page said >>>\n${newPageText().trim() || '(nothing)'}\n<<<`);
    };
    const answer = async (goal, label) => {
      const e0 = await session.start(goal);
      const r = e0 ? { tag: 'e', text: e0 } : await session.next(200);
      if (r.tag === 's') await session.cancel();
      mark(`ondemand: ${label} -> ${r.tag} ${r.text}`);
    };

    await consultTimed([
      ':- use_module(library(clpz)).',
      ':- use_module(library(lists)).',
      'sudoku(Rows) :- length(Rows, 9), maplist(same_length(Rows), Rows),',
      '    append(Rows, Vs), Vs ins 1..9, maplist(all_distinct, Rows),',
      '    transpose(Rows, Columns), maplist(all_distinct, Columns),',
      '    Rows = [As,Bs,Cs,Ds,Es,Fs,Gs,Hs,Is],',
      '    blocks(As, Bs, Cs), blocks(Ds, Es, Fs), blocks(Gs, Hs, Is).',
      'blocks([], [], []).',
      'blocks([N1,N2,N3|Ns1], [N4,N5,N6|Ns2], [N7,N8,N9|Ns3]) :-',
      '    all_distinct([N1,N2,N3,N4,N5,N6,N7,N8,N9]), blocks(Ns1, Ns2, Ns3).',
      'problem(1, [[_,_,_,_,_,_,_,_,_],[_,_,_,_,_,3,_,8,5],[_,_,1,_,2,_,_,_,_],',
      '            [_,_,_,5,_,7,_,_,_],[_,_,4,_,_,_,1,_,_],[_,9,_,_,_,_,_,_,_],',
      '            [5,_,_,_,_,_,_,7,3],[_,_,2,_,1,_,_,_,_],[_,_,_,_,4,_,_,_,9]]).',
    ].join('\n') + '\n', 'sudoku');
    await answer('problem(1, Rows), sudoku(Rows), maplist(labeling([ff]), Rows), Rows = [R|_].', 'sudoku');
    // What the consult compiled is stored by the time it returns, so a reload
    // does not compile it again.
    const storedBundle = async (lib) => {
      try {
        await (await (await (await (await navigator.storage.getDirectory())
          .getDirectoryHandle('libraries')).getDirectoryHandle(collection))
          .getDirectoryHandle('bundles')).getFileHandle(lib);
        return true;
      } catch { return false; }
    };
    mark(`ondemand: clpz stored=${await storedBundle('clpz')}`);

    await consultTimed([
      ':- use_module(library(atts)).',
      ':- attribute color/1.',
      'paint(X, C) :- put_atts(X, color(C)).',
      'color_of(X, C) :- get_atts(X, color(C)).',
    ].join('\n') + '\n', 'atts');
    await answer('paint(X, red), color_of(X, C).', 'atts');

    mark(`ondemand: clpz compiled=${await compiled('clpz')}, lists compiled=${await compiled('lists')}`);
    if (buildRun) buildRun.cancel = true;
    await batch;
    // The batch must not have built a library the engine replaces: its bundle
    // would be all a later import finds.
    for (const lib of native)
      await answer(`( exists_file('/libraries/${collection}/${lib}.shum') -> B = built ; B = none ).`,
                   `${lib} bundle`);
    mark('ONDEMAND DONE');
  } catch (ex) {
    mark(`ondemand CRASHED: ${ex && ex.stack ? ex.stack : ex}`);
  }
} else if (location.hash === '#clpzwho') {
  // WHO answers library(clpz) in the browser? The smoke goal FAILS rather
  // than raising existence_error, so in/2 exists and something is answering
  // -- the question is what. Cheap: no tier, no benchmark, just goals.
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  const ask = async (g) => {
    await session.start(g);
    const r = await session.next(200);
    if (r.tag === 's') await session.cancel();
    return `${r.tag} ${r.text}`;
  };
  try {
    const out = [];
    const say = (t) => { out.push(t); mark('who: ' + t); };

    const manifest = await (await fetch('scryerlib/manifest.txt')).text();
    const files = manifest.split('\n').map(x => x.trim()).filter(Boolean);
    const collection = 'scryer_clpz';
    await libraries.remove(collection);
    say('create -> ' + await libraries.create(collection, 'scryer'));
    for (const f of files)
      await libraries.write(collection, f, await (await fetch('scryerlib/' + f)).text());
    say('collections: ' + JSON.stringify(await libraries.names()));
    say('dialect: ' + await libraries.dialect(collection));
    const inColl = await libraries.files(collection);
    say(`files in collection: ${inColl.length}, clpz.pl present: ${inColl.includes('clpz.pl')}`);

    // BEFORE loading anything: is in/2 already there? If it is, something
    // other than the file is providing it and use_module never had to.
    say('BEFORE use_module, in/2: ' + await ask('catch((X in 1..3), E, true).'));
    say('BEFORE, clpz:fd_var/1: ' + await ask('catch(clpz:fd_var(_), E, true).'));

    // A: the directive ALONE -- what every failing run did.
    const errA = await session.consult(':- use_module(library(clpz)).');
    say('A) consult directive ALONE -> ' + (errA ? 'ERROR ' + errA : 'null'));
    say('A) all_distinct: ' + await ask('catch(all_distinct([_,_]), E, true).'));

    // B: the directive WITH a program in the same buffer -- what the runs
    // that worked did. ConsultBuffer REPLACES what the buffer defines, so a
    // buffer that is nothing but a directive may not keep its imports.
    const errB = await session.consult(
      ':- use_module(library(clpz)).\n:- use_module(library(lists)).\n'
      + 'zzz_probe(X) :- X in 1..3, indomain(X).\n');
    say('B) consult directive + program -> ' + (errB ? 'ERROR ' + errB : 'null'));
    const err = errB;

    say('AFTER, in/2:        ' + await ask('catch((X in 1..3), E, true).'));
    say('AFTER, indomain/1:  ' + await ask('catch((X in 1..3, indomain(X)), E, true).'));
    say('AFTER, clpz:fd_var: ' + await ask('catch(clpz:fd_var(_), E, true).'));
    say('AFTER, label/1:     ' + await ask('catch((X in 1..3, label([X])), E, true).'));
    // Whose in/2? clpz exports it; so does our clpfd. The module manifest
    // tells them apart without guessing.
    say('current_predicate:  ' + await ask('catch(current_predicate(in/2), E, true).'));
    say('all_distinct/1:     ' + await ask('catch(all_distinct([_,_]), E, true).'));
    say('transpose/2:        ' + await ask('catch(transpose([[1,2]], T), E, true).'));
    say('B) zzz_probe:      ' + await ask('catch(zzz_probe(X), E, true).'));

    const report = 'clpz who answers:\n' + out.join('\n') + '\n';
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'clpzwho';
    pre.textContent = report;
    document.body.appendChild(pre);
    mark('WHO DONE\n' + report);
  } catch (ex) {
    const text = `clpz who CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    mark(text);
  }
} else if (location.hash.startsWith('#clpzdiag')) {
  // #clpzdiag: why does SEND+MORE never return on the wasm tier when Tier-0
  // answers in milliseconds? Runs the goal in STAGES -- posting alone, then
  // posting plus labeling -- on each tier, each stage bounded by a cancel so
  // a hang costs seconds instead of the whole run, and dumps the tier's
  // counters (deopt and builtin-exit rankings) after each. Needs a build with
  // -p:ShumwayDiag=true.
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  try {
    emit('--- clpz diag: staged SEND+MORE, tier0 vs wasm ---\n');
    const manifest = await (await fetch('scryerlib/manifest.txt')).text();
    const files = manifest.split('\n').map(x => x.trim()).filter(Boolean);
    const collection = 'scryer_clpz';
    await libraries.remove(collection);
    await libraries.create(collection, 'scryer');
    for (const f of files)
      await libraries.write(collection, f, await (await fetch('scryerlib/' + f)).text());
    // Verify the collection took. 46 awaited writes across the JS/.NET
    // bridge came up short once and consult still reported no error, so the
    // run measured a page with no clpz on it and every stage read as a
    // few-millisecond error.
    const written = await libraries.files(collection);
    mark(`diag: collection holds ${written.length} files (wrote ${files.length})`);
    if (written.length !== files.length)
      mark(`diag: LIBRARY WRITE INCOMPLETE ${written.length}/${files.length}`);

    const cases = await (await fetch('scryerlib/cases.pl')).text();

    // Does clpz actually resolve? A consult that returns null is the success
    // signal and it has lied here: 46/46 files present, no error, and in/2
    // still not there. So the load is PROVED, not assumed.
    async function loadAndSmoke(tag) {
      const e = await session.consult(
        ':- use_module(library(clpz)).\n:- use_module(library(lists)).\n'
      + 'tl_trivial :- ( between(1,1,_), atom(a), fail ; true ).\n'
      + 'tl_neg :- ( between(1,1,_), \\+ \\+ atom(a), fail ; true ).\n'
      + 'h_flat(V) :- V = [S,E,N,D,M,O,R,Y], V ins 0..9, all_different(V), S*1000 + E*100 + N*10 + D + M*1000 + O*100 + R*10 + E #= M*10000 + O*1000 + N*100 + E*10 + Y, M #\\= 0, S #\\= 0.\n'
      + 'c_flat :- h_flat(V), label(V).\n'
      + 'h_three([S,E,N,D], [M,O,R,Y], [A,B]) :- V = [S,E,N,D,M,O,R,Y], V ins 0..9, all_different(V), S*1000 + E*100 + N*10 + D + M*1000 + O*100 + R*10 + E #= M*10000 + O*1000 + N*100 + E*10 + Y, M #\\= 0, S #\\= 0, A = 1, B = 2.\n'
      + 'c_three :- h_three(P,Q,R0), append([P,Q,R0], Vs), label(Vs).\n'
      + 'h_rep([S,E,N,D] + [M,O,R,E] = [M,O,N,E,Y]) :- V = [S,E,N,D,M,O,R,Y], V ins 0..9, all_different(V), S*1000 + E*100 + N*10 + D + M*1000 + O*100 + R*10 + E #= M*10000 + O*1000 + N*100 + E*10 + Y, M #\\= 0, S #\\= 0.\n'
      + 'c_rep :- h_rep(A+B=C), append([A,B,C], Vs), label(Vs).\n'
      + 'tl_flat :- ( between(1,1,_), \\+ \\+ c_flat, fail ; true ).\n'
      + 'tl_three :- ( between(1,1,_), \\+ \\+ c_three, fail ; true ).\n'
      + 'tl_rep :- ( between(1,1,_), \\+ \\+ c_rep, fail ; true ).\n'
      + cases);
      mark(`diag: [${tag}] consult -> ${e ? 'ERROR ' + e : 'null (no error)'}`);
      await session.start('X in 1..3, indomain(X).');
      const r = await session.next(60);
      const ok = r.tag === 's' || r.tag === 'l';
      if (r.tag === 's') await session.cancel();
      mark(`diag: [${tag}] smoke -> ${r.tag} ${r.text} => ${ok ? 'LOADED' : 'NOT LOADED'}`);
      return ok;
    }

    let loaded = await loadAndSmoke('first');
    if (!loaded) {
      // THE EXPERIMENT. LibraryCreate registers the directory on
      // _session.Engine; if the page replaced that engine afterwards the
      // FILES survive (libraries.files still counts 46) while the
      // REGISTRATION does not, and use_module then resolves nothing with
      // nothing to say. Re-creating re-registers on whatever engine is live
      // now: if that fixes it, the registration was the thing that was lost.
      mark('diag: re-registering the collection on the LIVE engine');
      const again = await libraries.create(collection, 'scryer');
      mark(`diag: re-create -> ${again ? 'ERROR ' + again : 'ok'}`);
      loaded = await loadAndSmoke('after-re-register');
      mark(loaded
        ? 'diag: VERDICT -- the registration was lost, the files were fine'
        : 'diag: VERDICT -- re-registering did NOT help, it is something else');
    }
    if (!loaded) { mark('diag: ABORTING, clpz is not loaded'); }
    mark('diag: loaded');

    // A goal, bounded: race the answer against a timer and cancel on timeout.
    // QueryCancel is observed at the engine's next safe point, so a goal that
    // is making progress stops and one that is truly wedged says so too.
    async function bounded(goal, seconds) {
      const t = performance.now();
      const e0 = await session.start(goal);
      if (e0) return { ms: 0, state: 'start-error: ' + e0 };
      let timer = null;
      const answer = session.next(60).then(r => ({ tag: r.tag }));
      const race = await Promise.race([
        answer,
        new Promise(res => { timer = setTimeout(() => res({ timeout: true }), seconds * 1000); }),
      ]);
      if (timer) clearTimeout(timer);
      if (race.timeout) {
        await session.cancel();
        // Let the cancelled query settle so the next start() is clean.
        const after = await Promise.race([
          answer,
          new Promise(res => setTimeout(() => res({ stuck: true }), 20000)),
        ]);
        return { ms: performance.now() - t,
                 state: after.stuck ? `WEDGED (>${seconds}s, cancel did not land)`
                                    : `TIMEOUT >${seconds}s (cancelled ok)` };
      }
      return { ms: performance.now() - t, state: race.tag };
    }

    // THE SEQUENCE THAT HUNG. A single check(sendmore) finishes on the tier
    // (782ms against Tier-0's 343ms), so the hang needs what runs BEFORE it:
    // in the benchmark, sendmore came after queens10ff's loop. Same order
    // here, same loop/2 shape, each bounded by a cancel.
    // ORDER IS THE EXPERIMENT. Last time the single solve ran LAST, after
    // 240s of deopting, and read 224ms -- suspiciously close to Tier-0's
    // 386ms. So: is one solve genuinely fast on a fresh tier, or had the
    // tier already given the hot predicates back to Tier-0 by then?
    // Single FIRST, twice, then the loop, then single again.
    // 1, 2, 4, 8 of the SAME loop. If the cost is linear the tier is
    // merely slow; if it is not, something is wrong beyond slowness.
    // The SAME goal shapes on BOTH tiers. Tier-0 runs the identical
    // loop -- same \+ \+ and the same fail that backtracks out of a
    // finished solve -- in ~190ms, so the question is not the loop.
    // It is whether ONE sendmore behaves the same under backtracking
    // on each tier. Whichever shape diverges is the bug.
    // Three shapes, both tiers, same run. Tier-0 runs the identical
    // control flow, so the variable under test is the TIER.
    //   first solution : no backtracking out of a finished solve
    //   once-semantics : prunes, still no backtracking out
    //   backtracked out: proves once and then FAILS back through it
    // If only the last one diverges, the bug is what the tier does when
    // control backtracks out of a solve, not the cost of running one.
    // NARROWING the >400x. Known: \+ \+ check(sendmore) alone is 979ms on
    // the tier (2.5x over Tier-0) but loop(sendmore,1) -- the same goal
    // plus a fail that backtracks out -- passes 240s.
    //   A  the pruned solve alone, control
    //   B  fail back over it, WITHOUT between/3: is between the variable?
    //   D  fail back WITHOUT the negation: full search, on both tiers,
    //      which says whether failing back is costly in itself or only
    //      costly through a negation
    // B (fail-back over the negation, no generator) is FAST on the tier:
    // 1022ms. Adding between(1,1,_) in front makes the same goal pass
    // 240s. So the variable is the GENERATOR, not the negation and not
    // failing back -- and between(1,1,_) has exactly one solution, so
    // after the fail there is nothing left to retry.
    //   E  the bad one, reconfirmed in this run
    //   F  member/2 instead: a Prolog generator rather than a
    //      backtrackable C# builtin
    //   G  between with a TRIVIAL body: is between alone enough?
    // THE CONFIRMATION, both in one run so nothing is compared across
    // runs. cases.pl defines
    //   loop(C, N) :- ( between(1, N, _), \+ \+ check(C), fail ; true ).
    // H is that body written INLINE at the top level; I calls the
    // PREDICATE, which jit_compile(all) promoted to wasm. Same control
    // flow, same promoted check/1 underneath.
    // IS IT A LOOP? "cancel works" proves only that the engine reaches
    // safe points, and an infinite loop reaches them too. If the SHAPE is
    // what is broken, the size of the work should not matter: a trivial
    // body in the same promoted failure-driven loop hangs just the same.
    // These three are consulted before jit_compile(all), so promoted.
    // THE SCALING CURVE, one knob: N constrained variables in the body of
    // a promoted failure-driven loop. Trivial bodies already showed the
    // shape alone is only 6-9x and TERMINATES, so this is not an infinite
    // loop; what grows is the multiplier (8.7x, then 68x, then >158x).
    // If the ratio keeps climbing with N the cost is superlinear in the
    // constraint work, which is a different bug from a constant tax.
    // ISOLATING THE EQUATION. The scaling curve (all_distinct + label over
    // N vars) is FLAT at 2-3x, so constraint work alone does not explode.
    // SEND+MORE has one thing that curve did not: a wide linear equation
    // over 8 variables. Same 8 vars and the same 0..9 domain in all
    // three rows, so the only variable is which constraints are posted.
    // My SEND+MORE ran in 842ms on the tier and cases.pl's explodes, so
    // they are not the same program. The difference: check/1 APPENDS the
    // puzzle's three lists and labels the 13 elements that come out, in
    // which M O N E Y each appear more than once. Mine labelled the 8
    // distinct variables. Three rows separate the two candidates:
    //   lab8     label the 8 distinct vars
    //   lab13    append/3 then label the 13 with duplicates
    //   lab13nc  the same 13 written by hand, no append/3
    // Every variant that called a predicate which POSTS the constraints
    // and hands back attributed variables exploded; the one that posted
    // them in the caller did not. So: is it returning attributed
    // variables across a promoted-predicate boundary?
    //   inside   callee posts, caller labels   (expected to explode)
    //   outside  caller posts and labels       (expected fine)
    //   two      the same as inside with 2 variables and domain 1..2,
    //            to see how small the reproduction gets
    // THE CONTROL I kept inferring across runs, now in ONE run. Identical
    // constraints in both; the only difference is whether label/1 runs in
    // the body that POSTED them or in a caller that RECEIVED the
    // variables. The third row drops all_different, to see whether the
    // equation alone is enough once it crosses.
    // A flat head (one variable) is FAST; pz/1, whose head is a nested
    // compound with M, O and E REPEATED across its three sublists,
    // explodes. Same constraints in all three rows; only the HEAD of the
    // promoted predicate changes.
    //   flat    head is one variable            (control, fast)
    //   three   structured head, NO repeats
    //   rep     structured head WITH repeats    (pz's shape)
    // Only the two that matter, so the counters belong to THEM: the
    // control that is fine and the one that explodes. The deopt reason
    // histogram after each says what the module is stepping aside on.
    const STAGES = [
      ['struct, unique (ok)', 'tl_three.', 120],
      ['struct, repeat     ', 'tl_rep.', 120],
    ];

    const lines = [];
    for (const m of ['off', 'all']) {
      const tSwitch = performance.now();
      const rep = await session.exports().JitCompileControl(m);
      await session.start('true.'); await session.next(5);
      lines.push(`=== jit_compile(${m}) in ${Math.round(performance.now() - tSwitch)}ms`);
      mark(`diag: jit_compile(${m}) :: ${rep.slice(0, 200)}`);
      for (const [label, goal, budget] of STAGES) {
        // Counters around EACH stage, so a histogram belongs to one
        // goal instead of to the whole run.
        const before = await session.exports().JitCompileControl("status");
        const r = await bounded(goal, budget);
        const after = await session.exports().JitCompileControl("status");
        mark("diag: COUNTERS BEFORE " + label + "\n"
             + before.split("\n").slice(0, 14).join("\n"));
        mark("diag: COUNTERS AFTER " + label + "\n"
             + after.split("\n").slice(0, 14).join("\n"));
        const line = `  ${label} ${String(Math.round(r.ms)).padStart(7)}ms  ${r.state}`;
        lines.push(line);
        mark('diag: ' + m + ' ' + line.trim());
      }
      // The counters, after this tier's stages.
      const status = await session.exports().JitCompileControl('status');
      const keep = status.split('\n').filter(l =>
        /chains=|deopt|builtin|modules=|compile:|switches=/.test(l)).slice(0, 24);
      lines.push('  --- counters after ' + m + ' ---');
      for (const k of keep) lines.push('  ' + k.trim());
      mark(`diag: counters after ${m}:\n` + keep.join('\n'));
    }

    const report = 'clpz diag: staged SEND+MORE\n' + lines.join('\n') + '\n';
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'clpzdiag';
    pre.textContent = report;
    document.body.appendChild(pre);
    mark('DIAG DONE\n' + report);
  } catch (ex) {
    const text = `clpz diag CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    mark(text);
  }
} else if (location.hash.startsWith('#wasmprobe')) {
  // #wasmprobe=<file>&n=..&rounds=..&trace=..: the goals probes/<file>.pl
  // declares, Tier-0 against the tier. Format and options in measure.js.
  await (await import('./measure.js')).wasmProbe(
    { session, libraries, emit, hash: location.hash });
} else if (location.hash.startsWith('#wasmclpz')) {
  // #wasmclpz, #wasmclpz=<rounds> or #wasmclpz=<rounds>:<case>,<case>...:
  // Triska's canonical CLP(Z) examples over
  // the REAL clpz.pl from the Scryer tree (served beside the page, never
  // vendored), Tier-0 against the wasm tier, ABBA within each round so drift
  // cancels. Wall-clock is legitimate here and ONLY here: the wasm tier is
  // measured in a browser, because the desktop copies the heap per crossing
  // where the browser pins it.
  //
  // The program is FETCHED, not inlined, so the browser runs byte-identical
  // source to the desktop and Scryer runs of the same benchmark.
  //
  // METHOD (the one clpz-vs-scryer-benchmark.md fixes): every measurement is
  // a WARM loop. Promotion happens at a dispatch threshold, so a cold timed
  // loop measures the promotion instead of the solve -- measured at 11x on
  // the desktop before this was fixed.
  const m = await import('./measure.js');
  const mark = m.mark;
  try {
    // &bundles_off: the tier compiles the bundles' predicates like the
    // program's own, instead of installing their baked modules.
    // &keep: the page's own storage, as a user's import has it -- the
    // collection and the bundles compiled on demand are stored, and a later
    // visit with the same profile loads what is there instead of writing
    // the collection again: the second visit.
    // &freshbake: each library compiled on demand bakes its wasm module in
    // an engine of its own, instead of the compile's shared one.
    const bundlesOff = location.hash.includes('&bundles_off');
    const keep = location.hash.includes('&keep');
    const freshBake = location.hash.includes('&freshbake');
    const spec = /^#wasmclpz(src)?=(\d+)(?::([\w,]+))?((?:&\w+)*)$/.exec(location.hash);
    const fromSource = !!(spec && spec[1]);
    const rounds = spec ? Number(spec[2]) : 1;
    const onlyCases = spec && spec[3] ? spec[3].split(',') : null;
    emit(`--- wasm clpz: Triska examples, tier0 vs tier1, x${rounds} rounds ---\n`);

    // 1. Scryer's library tree into a 'scryer' collection.
    let lib;
    if (keep && (await libraries.names()).includes('scryer_clpz')) {
      await libraries.restored();
      lib = { files: 0, bytes: 0, ms: 0 };
      mark('clpz: the stored collection and its bundles are back');
    } else {
      lib = await m.loadScryerLibrary(libraries, 'scryer_clpz');
      if (keep) mark(`clpz: collection stored: ${await libraries.persist('scryer_clpz')}`);
    }
    const files = { length: lib.files }, bytes = lib.bytes, tWrite = lib.ms;
    mark(`clpz: wrote ${lib.files} files, ${bytes} chars, ${Math.round(tWrite)}ms`);
    // #wasmclpzsrc: clpz loads from its source rather than a bundle compiled
    // on demand, the way it loaded before that existed: a compile recorded as
    // failed is not retried.
    if (fromSource) {
      await session.exports().LibraryPutDiagnostic('scryer_clpz', 'clpz',
        'failed\nloaded from source for this measurement');
      mark('clpz: loading clpz from source');
    }

    if (bundlesOff)
      mark('clpz: ' + (await session.exports().JitCompileControl('bundles_off')).trim());
    if (freshBake) {
      await session.exports().LibraryBakeShared(false);
      mark('clpz: each library bakes in an engine of its own');
    }
    // 2. clpz + the benchmark program. The load is itself a number.
    const cases = await (await fetch('scryerlib/cases.pl')).text();
    const tLoad0 = performance.now();
    const err = await session.consult(
      ':- use_module(library(clpz)).\n:- use_module(library(lists)).\n' + cases);
    const tLoad = performance.now() - tLoad0;
    if (err) { emit('consult failed: ' + err + '\n', 'error'); mark('clpz: CONSULT FAILED ' + err); }
    mark(`clpz: consulted clpz + cases in ${Math.round(tLoad)}ms`);
    // What each library compiled on demand took, as the engine said it.
    for (const line of out.textContent.split('\n'))
      if ((line.startsWith('% library(') && line.includes(' compiled in '))
          || line.startsWith('%   wasm: ')) mark('clpz: ' + line);
    if (keep) {
      const compiled = await libraries.takeCompiledOnDemand();
      for (const { name, library } of compiled) await libraries.persistLibrary(name, library);
      mark(`clpz: stored ${compiled.length} bundle(s) compiled on demand`);
    }

    const goal = (g, budget) => m.timedGoal(session, g, budget ?? 120);
    const mode = async (mo) => {
      const r = await m.setTierMode(session, mo);
      return { ms: r.ms, rep: r.reply };
    };

    // Counts are the desktop/Scryer ones divided by SCALE: browser Tier-0
    // runs about 40x slower than the desktop tier, so the desktop counts
    // would put one ABBA round in the hours. The RATIO is what this hook
    // measures, and it is unaffected; the absolute numbers are per-solve.
    const SCALE = 10;
    const CASES = [['queens10ff', 50], ['sendmore', 20], ['queens16', 20],
                   ['queens24', 20], ['sudoku', 5], ['factorial', 100]]
                  .map(([c, n]) => [c, Math.max(1, Math.round(n / SCALE))]);
    if (onlyCases) CASES.splice(0, CASES.length, ...CASES.filter(([c]) => onlyCases.includes(c)));
    const best = {}, ok = {};
    const note = (k, ms, good) => {
      if (ms >= 0 && (!(k in best) || ms < best[k])) best[k] = ms;
      ok[k] = (ok[k] ?? true) && good;
    };
    const switchMs = {};
    // Reading the counters resets them, so the report shows the tier's own
    // figures for one 'all' pass rather than Tier-0's and the tier's mixed.
    let tierStatus = null;
    for (let r = 0; r < rounds; r++) {
      for (const mo of ['off', 'all', 'all', 'off']) {
        const sw = await mode(mo);
        switchMs[mo] = Math.max(switchMs[mo] ?? 0, sw.ms);
        mark(`clpz: round ${r} jit_compile(${mo}) ${Math.round(sw.ms)}ms :: ${sw.rep}`);
        await m.readCounters(session);   // the counters restart at the mode boundary
        for (const [c, n] of CASES) {
          // Warm first (discarded), then the timed loop.
          const w = await goal(`loop(${c}, ${n}).`);
          if (!w.ok) { mark(`clpz: WARM FAILED ${c} ${mo}: ${w.text}`); }
          const res = await goal(`loop(${c}, ${n}).`);
          // The oracle, separately: a fast wrong answer must not pass.
          const orc = await goal(`\\+ \\+ check(${c}).`);
          note(`${c} ${mo}`, res.ms, res.ok && orc.ok);
          mark(`clpz: round ${r} ${mo} ${c} x${n} -> ${Math.round(res.ms)}ms `
             + `${res.ok ? 'ok' : 'BAD'} oracle=${orc.ok ? 'ok' : 'WRONG'}`);
        }
        const after = await m.readCounters(session);
        if (mo === 'all') tierStatus = after.status;
        mark(`clpz: counters after ${mo}, round ${r}: ${after.line}`);
      }
    }

    const status = tierStatus ?? (await m.readCounters(session)).status;
    const rows = CASES.map(([c, n]) => {
      const off = best[`${c} off`], all = best[`${c} all`];
      const good = ok[`${c} off`] && ok[`${c} all`];
      const sp = (off > 0 && all > 0) ? (off / all).toFixed(2) : '?';
      return `${(c + ' x' + n).padEnd(16)} tier0 ${String(Math.round(off)).padStart(7)}ms  `
           + `tier1 ${String(Math.round(all)).padStart(7)}ms  x${sp}`
           + `${good ? '' : '   ORACLE FAILED'}`;
    });
    const report =
      `wasm clpz: Triska examples on Scryer's clpz.pl (best of ${rounds} ABBA rounds)\n`
      + `library write: ${Math.round(tWrite)}ms (${files.length} files, ${bytes} chars)\n`
      + `consult clpz + cases: ${Math.round(tLoad)}ms\n`
      + `jit_compile(all): ${Math.round(switchMs['all'] ?? 0)}ms   `
      + `jit_compile(off): ${Math.round(switchMs['off'] ?? 0)}ms\n`
      + rows.join('\n') + '\n' + status + '\n';
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmclpz';
    pre.textContent = report;
    document.body.appendChild(pre);
    mark(report);
  } catch (ex) {
    const text = `wasm clpz CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    mark(text);
  }
} else if (location.hash.startsWith('#wasmwake')) {
  // #wasmwake=<lib>+<lib>...: load those libraries IN THAT ORDER, then probe
  // that freeze/when/dif wake on binding. This is the PR #128 verdict probe:
  // the page loads libraries as baked bundles, which the desktop CLI does
  // not (it consults their embedded source), so only here does the
  // clpfd-then-coroutining order exercise the bundle seed path that broke.
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  try {
    const spec = /^#wasmwake=([a-z_+]+)$/.exec(location.hash);
    const libs = (spec ? spec[1] : 'clpfd+coroutining').split('+');
    emit(`--- wasm wake probe: ${libs.join(' -> ')} ---\n`);
    for (const lib of libs)
      await session.consult(`:- use_module(library(${lib})).\n`);

    // Each goal must SUCCEED; the counter-goals must FAIL. A wake bug makes
    // the positive ones false (suspension holds, binding never fires the
    // hook), which is exactly the reproduction table in the regression note.
    const cases = [
      ['freeze wakes',   'freeze(Y, Z = w), Y = 1, Z == w.',            true],
      ['when wakes',     'when(nonvar(Y), Z = w), Y = 1, Z == w.',      true],
      ['dif survives',   'dif(X, 1), X = 2.',                           true],
      ['dif enforces',   'dif(X, 1), X = 1.',                           false],
      ['freeze holds',   'freeze(_, Z = w), Z == w.',                   false],
    ];
    let bad = 0;
    const lines = [];
    for (const [label, goal, want] of cases) {
      const err = await session.start(goal);
      let got = false;
      if (!err) {
        const { tag } = await session.next(60);
        got = tag === 's' || tag === 'l';   // session.SOLUTION / session.LAST
        if (tag === 's') await session.cancel();
      }
      const ok = got === want;
      if (!ok) bad++;
      lines.push(`${ok ? 'PASS' : 'FAIL'} ${label}: ${goal} -> ${got} (want ${want})`);
    }
    const report = `wasm wake ${libs.join('->')}: ` +
                   `${bad === 0 ? 'ALL PASS' : bad + ' FAILED'}\n` +
                   lines.join('\n') + '\n';
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmwake';
    pre.textContent = report;
    document.body.appendChild(pre);
    mark(report);
  } catch (ex) {
    const text = `wasm wake CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    mark(text);
  }
} else if (location.hash.startsWith('#wasmfd')) {
  // #wasmfd, or #wasmfd=<n>x<rounds>: finite-domain queens under
  // jit_compile(all) against jit_compile(off), with plain queens as the
  // control, ABBA within each round so drift cancels. Feeds ADR-051's
  // "measure it in a browser" step; wall-clock is legitimate here and only
  // here (CONTRIBUTING.md).
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  try {
    const spec = /^#wasmfd=(\d+)x(\d+)$/.exec(location.hash);
    const n = spec ? Number(spec[1]) : 8;
    const rounds = spec ? Number(spec[2]) : 2;
    emit(`--- wasm fd: queens(${n}) x${rounds} rounds ---\n`);
    mark(`fd: starting n=${n} rounds=${rounds}`);

    await session.consult(
      ':- use_module(library(clpfd)).\n' +
      'queens(N, Qs) :- numlist(1, N, Ns), permutation(Ns, Qs), safe(Qs).\n' +
      'safe([]).\n' +
      'safe([Q|Qs]) :- no_attack(Q, Qs, 1), safe(Qs).\n' +
      'no_attack(_, [], _).\n' +
      'no_attack(Q, [R|Rs], D) :- Q =\\= R + D, Q =\\= R - D, D1 is D + 1, no_attack(Q, Rs, D1).\n' +
      'queens_fd(N, Qs) :- length(Qs, N), Qs ins 1..N, all_different(Qs), diagonals(Qs), label(Qs).\n' +
      'diagonals([]).\n' +
      'diagonals([Q|Qs]) :- no_diag(Q, Qs, 1), diagonals(Qs).\n' +
      'no_diag(_, [], _).\n' +
      'no_diag(Q, [R|Rs], D) :- Q #\\= R + D, Q #\\= R - D, D1 is D + 1, no_diag(Q, Rs, D1).\n');

    async function run(goal) {
      const t0 = performance.now();
      const err = await session.start(
        `findall(x, ${goal}, L), length(L, C).`);
      if (err) return { ms: -1, text: 'start error: ' + err };
      const r = await session.next(3600);
      return { ms: performance.now() - t0, text: JSON.stringify(r) };
    }

    async function mode(m) {
      const rep = await session.exports().JitCompileControl(m);
      // The eviction a jit_compile(off) queues applies at the NEXT query
      // setup, so run one before measuring anything.
      await session.start('true.'); await session.next(5);
      return rep;
    }

    const best = { };
    const note = (k, ms) => {
      if (ms >= 0 && (!(k in best) || ms < best[k])) best[k] = ms;
    };
    for (let r = 0; r < rounds; r++) {
      // ABBA: off, all, all, off.
      for (const m of ['off', 'all', 'all', 'off']) {
        await mode(m);
        for (const g of [`queens_fd(${n}, _)`, `queens(${n}, _)`]) {
          const res = await run(g);
          const key = `${g.split('(')[0]} ${m}`;
          note(key, res.ms);
          mark(`fd: round ${r} ${m} ${g} -> ${Math.round(res.ms)}ms ${res.text}`);
        }
      }
    }
    const line = (p) => {
      const off = best[`${p} off`], all = best[`${p} all`];
      return `${p} n=${n}: off ${Math.round(off)}ms, all ${Math.round(all)}ms, ` +
             `speedup x${(off / all).toFixed(2)}`;
    };
    const report = `wasm fd bench (best of ${rounds} ABBA rounds)\n` +
                   line('queens_fd') + '\n' + line('queens') + '\n';
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmfd';
    pre.textContent = report;
    document.body.appendChild(pre);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }
  } catch (ex) {
    const text = `wasm fd CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    try { await fetch('/collect', { method: 'POST', body: text }); } catch { }
  }
} else if (location.hash.startsWith('#wasmgrain')) {
  // #wasmgrain, or #wasmgrain=<rounds>: the many-modules measurement --
  // the same programs batch (one module per consult), eager (the batch's
  // set, one module each), lazy (one module per promoted predicate) and
  // Tier-0, every engine booted from the stdlib bundle the way the page is;
  // module count, table rows, bytes,
  // compile and registration cost, and the per-run hop/switch/deopt tally.
  // Feeds docs/benchmarks/wasm-split-spike.md.
  const mark = (t) => { try { fetch('/collect', { method: 'POST', body: t }); } catch { } };
  try {
    // #wasmgrain=<rounds>x<queens>:<program>/<mode>: the clpfd program's
    // board size (0 skips it), then an optional cell of the matrix.
    const spec = /^#wasmgrain=(\d+)(?:x(\d+))?(?::(.*))?$/.exec(location.hash);
    const only = spec && spec[3] !== undefined ? spec[3] : '';
    const rounds = spec ? Number(spec[1]) : 5;
    const queens = spec && spec[2] !== undefined ? Number(spec[2]) : 12;
    emit(`--- wasm grain: x${rounds} rounds, queens ${queens} ---\n`);
    mark('grain: starting rounds=' + rounds + ' boot=' + Math.round(performance.now()) + 'ms');
    const report = await session.exports().WasmGrainProbe(rounds, queens, only);
    emit(report);
    const pre = document.createElement('pre');
    pre.id = 'wasmgrain';
    pre.textContent = report;
    document.body.appendChild(pre);
    try { await fetch('/collect', { method: 'POST', body: report }); } catch { }
  } catch (ex) {
    const text = `wasm grain CRASHED: ${ex && ex.stack ? ex.stack : ex}`;
    emit(text + '\n', 'error');
    try { await fetch('/collect', { method: 'POST', body: text }); } catch { }
  }
  try { window.close(); } catch { }
} else if (location.hash === '#libswitch') {
  // Leaving a library source for another file, timed, with Scryer's library
  // imported and compiled: the switch now, and what it cost when every switch
  // wrote the source back and copied the whole collection into storage.
  // `froze` is the longest the page went without running a timer, which is
  // what an unresponsive page is.
  const m = await import('./measure.js');
  const timed = async (work) => {
    let last = performance.now(), froze = 0;
    const tick = setInterval(() => {
      const now = performance.now(); froze = Math.max(froze, now - last); last = now;
    }, 10);
    const t0 = performance.now();
    await work();
    const ms = performance.now() - t0;
    clearInterval(tick);
    return { ms, froze: Math.max(froze, performance.now() - last) };
  };
  const show = (runs) => runs.map((r) => `${Math.round(r.ms)}/${Math.round(r.froze)}`).join(' ');
  try {
    const collection = 'scryer';
    const loaded = await m.loadScryerLibrary(libraries, collection);
    m.mark(`libswitch: collection holds ${(await libraries.files(collection)).length} files`
         + ` (wrote ${loaded.files})`);
    const batch = await timed(() => buildCollection(collection));
    const built = (await libraries.entries(collection)).filter((e) => e.compiled).length;
    m.mark(`libswitch: batch compiled ${built} libraries in ${Math.round(batch.ms)} ms`);

    const home = currentFile;
    const source = 'lists.pl';
    const text = await libraries.read(collection, source);
    const unedited = [], edited = [], before = [];
    for (let i = 0; i < 5; i++) {
      await openLibraryFile(collection, source);
      unedited.push(await timed(() => openWorkspaceFile(home)));
    }
    for (let i = 0; i < 3; i++) {
      await openLibraryFile(collection, source);
      await editor.setText(text + `% edit ${i}\n`);
      edited.push(await timed(() => openWorkspaceFile(home)));
    }
    await libraries.write(collection, source, text);
    for (let i = 0; i < 3; i++) {
      before.push(await timed(async () => {
        await libraries.write(collection, source, text);
        await libraries.persist(collection);
      }));
    }
    m.mark(`libswitch: ms/longest freeze in ms, per run`);
    m.mark(`libswitch: leaving an unedited source: ${show(unedited)}`);
    m.mark(`libswitch: leaving an edited source:   ${show(edited)}`);
    m.mark(`libswitch: what leaving one cost before: ${show(before)}`);
    m.mark('LIBSWITCH DONE');
  } catch (ex) {
    m.mark(`libswitch CRASHED: ${ex && ex.stack ? ex.stack : ex}`);
  }
} else if (location.hash === '#selftest') {
  try {
    // It writes, empties and deletes files, and anybody can write a link to it.
    const own = await workspace.ownFiles();
    if (own.length > 0)
      emit(`--- selftest NOT RUN: this browser holds files of yours (${own.slice(0, 3).join(', ')}`
        + `${own.length > 3 ? ', ...' : ''}). Open this address in a private window. ---\n`, 'error');
    else await (await import('./selftest.js')).run(session, emit, out, editor, workspace);
  } catch (ex) {
    // A selftest that dies silently reads as a selftest that passed.
    emit(`--- selftest CRASHED: ${ex && ex.stack ? ex.stack : ex} ---\n`, 'error');
  }
  // Hand the transcript to a headless harness the way the wasm probes do:
  // the DOM is only readable at a moment the harness cannot pick.
  try { await fetch('/collect', { method: 'POST', body: out.textContent }); } catch { }
}
