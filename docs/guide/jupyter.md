# Jupyter notebooks

Shumway runs Prolog in Jupyter notebooks, in the browser. The notebook site
is built with [JupyterLite](https://jupyterlite.readthedocs.io/) on top of
the [WebShumway](webshumway.md) runtime. The engine runs inside the page as
WebAssembly, so there is nothing to install and your code is not sent to
any server. The kernel is called **Prolog (Shumway)**.

The site is at
[gusbro.github.io/Shumway/jupyter/](https://gusbro.github.io/Shumway/jupyter/).
The demo also links to it from its header (**Jupyter notebooks**).

## Opening a notebook

The site opens on the file browser, which comes with a few example
notebooks:

| Notebook | What it shows |
|---|---|
| `first-steps.ipynb` | Queries, answers and `%%user` |
| `grammars.ipynb` | DCGs, and a table of what a grammar parses |
| `constraints.ipynb` | `library(clpfd)`: domains, labeling, puzzles |
| `tables-and-pictures.ipynb` | Tables, and pictures drawn by a program |
| `graphs.ipynb` | Terms as trees, transition graphs |
| `plots.ipynb` | One plot of each kind |

**File → New → Notebook** creates a new notebook that uses the Prolog
(Shumway) kernel. A notebook that was saved with a different Prolog kernel
also opens with this one, without asking you to pick a kernel.

The engine runs on threads, and browsers only allow threads on pages that
are cross-origin isolated. Some hosts, GitHub Pages among them, cannot send
the HTTP headers that isolation needs, so the site sets it up itself with a
service worker. That is why the page may reload once on your first visit.
The site works in Chromium-based browsers, Firefox and Safari. For a known
issue in Safari, see
[If the runtime stops answering](#if-the-runtime-stops-answering).

## Queries and answers

A cell contains one or more queries, each ending with a period. Answers are
printed the way the Prolog top level prints them:

```prolog
X = 1, Y = f(X).
```
```
X = 1,
Y = f(1).
```

If a query fails, the answer is `false.` If it raises an error, the error
is printed and the cell is marked as an error. Anything a query prints
appears before its answer. When a cell has several queries, they are
answered in order:

```prolog
write(hello), nl, X = 1.
Y = 2.
```
```
hello
X = 1.
Y = 2.
```

Variables whose names start with an underscore are not shown in the
answer:

```prolog
_Half = 5, X is _Half * 2.
```
```
X = 10.
```

**More solutions.** When an answer ends with ` ;`, the query may have more
solutions. When it ends with a period, that was the last one:

```prolog
member(X, [a, b, c]).
```
```
X = a ;
```

Below an answer that ends with ` ;` there are four buttons:

| Button | What it does |
|---|---|
| **Next** | Shows the next solution under the same cell. Pressing `;` in command mode does the same |
| **5** | Shows solutions up to the next multiple of five: four more after the first one, five more after the fifth |
| **All** | Shows all the remaining solutions |
| **Stop** | Ends the query. No more solutions are computed, and the answer ends with a period |

After you press a button, the cell below becomes the active cell, as it
does after you run a cell, so you can carry on from there. The `;` key
always applies to the most recent query that still has solutions, no
matter which cell is selected. So you can run a cell, press `;` once for
each extra solution you want, and keep going.

While **5** or **All** is running, the only button you can press is
**Stop**. It takes effect once the solution being computed arrives. A query
is never cut off halfway, so the session keeps everything it had. If a
solution never arrives, use **Interrupt**, which restarts the session.

If several queries still have solutions, only the buttons of the most
recent one are enabled. The buttons of an earlier query are enabled again
once the later ones run out of solutions or are stopped. Running a cell
again ends the query that its previous run left open. The solutions you
asked for are saved with the notebook. Answers from a session that has
ended have no buttons.

You can also type `retry.` in a cell. It asks the most recent query for its
next solution and shows it below the `retry.` cell:

```prolog
retry.
```
```
X = b ;
```

**Earlier values.** In a query, `$X` refers to the value that `X` had in an
earlier query:

```prolog
X = 3.
```
```prolog
Y is $X * 2.
```
```
Y = 6,
X = 3.
```

**Constraints.** If an answer leaves constraints on a variable, they are
shown in place of a binding:

```prolog
use_module(library(clpfd)).
```
```prolog
X in 1..5, X #> 3.
```
```
X in 4..5.
```

`$X` also keeps the constraints on `X`. Variables from the same earlier
answer stay linked, so here setting `S` to 2 also sets both elements of
`L` to 1:

```prolog
L = [A, B], L ins 0..1, sum(L, #=, S).
```
```prolog
T = $L, $S #= 2.
```
```
T = [1, 1],
L = [1, 1],
S = 2.
```

**Input.** When a goal reads input, for example `read(X)`, a text box
appears below the cell for you to type a line.

## Defining predicates

To define predicates, start a cell with the line `%%user` and write the
clauses after it. The clauses are saved to a file that belongs to the
notebook (`NAME.user.pl` for `NAME.ipynb`), and the file is loaded.

```prolog
%%user
parent(tom, bob).
parent(bob, ann).
grandparent(X, Z) :- parent(X, Y), parent(Y, Z).
```
```prolog
grandparent(tom, Who).
```
```
Who = ann.
```

If you type a clause in a cell without `%%user`, it is not run. You get
this message:

```
A clause is not a query. To define predicates, start the cell with %%user.
```

`%%user+` appends the cell to the same file and loads it again.
`%%file NAME` saves the cell to a file with the name you give. The next
section lists all the magics.

## Magics

A cell magic goes on the first line of a cell and applies to the rest of
it. A line magic is a cell with only that line.

| Cell magic | What it does |
|---|---|
| `%%user` | Saves the rest of the cell to `NAME.user.pl` (`user.pl` in a console) and loads it |
| `%%user+` | Appends the rest of the cell to that file and loads it |
| `%%file FILE` | Saves the rest of the cell to FILE and loads it |
| `%%file+ FILE` | Appends the rest of the cell to FILE and loads it |
| `%%load FILE` | The same as `%%file FILE` |
| `%%save FILE` | Saves the rest of the cell to FILE without loading it |
| `%%table` | Shows the solutions of each query in the cell as a table |
| `%%csv FILE` | Like `%%table`, and also saves the table to FILE as comma-separated values |
| `%%tsv FILE` | Like `%%csv FILE`, with tab-separated values |
| `%%highlight` | Shows the cell as code without running it |
| `%%tree` | Draws each term in the cell as a tree, like `show_term/1` |
| `%%data` | Draws the plot described by the goal in the cell, like `show_data/1` |

| Line magic | What it does |
|---|---|
| `%bindings` | Prints the latest value of each variable from earlier queries |
| `%queries` | Prints the queries that had a solution |
| `%pwd` | Prints the session's working directory |
| `%help` | Prints a description of each predicate in the `jupyter` module |
| `%versions` | Prints the versions of the engine and the notebook server |
| `%flags` | Shows a table of the Prolog flags and their values |
| `%magic` | Prints this list |

## The `jupyter` predicates

The `jupyter` module has predicates for working with the notebook.
`jupyter:help.` describes all of them. In JupyterLab, pressing
**Shift+Tab** with the cursor on a predicate shows its description. Some
of them can also be called without the module prefix: `print_table/1`,
`print_and_save_table/3`, `print_queries`, `show_term/1`, `show_graph/2`,
`show_data/1`, `retry` and `halt`.

| Predicate | What it does |
|---|---|
| `print_table(Goal)` | Shows a table with one row for each solution of Goal and one column for each of its variables |
| `print_table(Rows, Names)` | Shows a list of rows as a table, with Names as the column headers |
| `print_and_save_table(Goal, Format, File)` | Like `print_table/1`, and also saves the table to File. Format is `csv` or `tsv` |
| `display(Mime, Data)` | Shows Data as `image/svg+xml`, `text/html`, `text/markdown` or JSON |
| `trace(Goal)` | Prints every call, exit, retry and failure while Goal runs |
| `show_term(Term)` | Draws Term as a tree |
| `print_transition_graph(Pred, From, To, Label)` | Draws a graph with one edge for each solution of Pred |
| `show_graph(Nodes, Edges)` | Draws a graph that takes its nodes from one predicate and its edges from another |
| `show_data(Goal)` | Draws the plot that Goal describes |
| `import_library(Spec)` | Imports a collection of libraries (see [Libraries](#libraries)) |
| `print_queries`, `print_query_time`, `print_variable_bindings` | Print the queries that ran, the time the latest one took, and the values that `$Var` refers to |
| `pwd`, `cd(Dir)` | Print and change the session's working directory |
| `versions`, `version(Ma, Mi, Pa, Status)` | The versions of the engine and the notebook server |
| `update_completion_data` | Updates the names that **Tab** completes. Call it after loading code |
| `halt` | Ends the session. The next cell you run starts a new one |

**Tab** completes the names of the predicates defined in the notebook.

## Tables, graphs and plots

**Tables.** `print_table/1` and `%%table` show the solutions of a query as
a table. The table is stored as markdown, so it is still readable when the
saved notebook is opened somewhere else:

```prolog
jupyter:print_table(parent(P, C)).
```

| P | C |
|---|---|
| tom | bob |
| bob | ann |

`%%csv FILE` and `print_and_save_table/3` also save the table to a file.

**Rich output.** A query can build SVG, HTML, markdown or JSON as text and
show it with `jupyter:display(Mime, Data)`:

```prolog
jupyter:display('text/markdown', '**bold** text').
```

**Graphs.** `show_term(f(a, g(1, b)))` draws a term as a tree, with its
arguments from left to right. `%%tree` does the same for every term in a
cell. `print_transition_graph/3,4` draws one edge for each solution of a
predicate. `show_graph/2` takes two predicates, one for the nodes and one
for the edges, and each node and edge can have its own label, shape and
colour:

```prolog
%%user
step(idle, coin, ready).
step(ready, push, idle).
step(ready, coin, ready).
```
```prolog
jupyter:print_transition_graph(step/3, 1, 3, 2).
```

The graph is drawn as SVG in the page. The output also stores the graph's
DOT source next to the picture. `graphs.ipynb` has an example of each kind.

**Plots.** `show_data(Goal)` and `%%data` draw a plot. The goal must bind
`Data` (or `_Data`) to a list of `Key-Value` pairs. The `type` key selects
the kind of plot, and the other keys are the options of the matplotlib
function with that name.

```prolog
%%data
Data = [type-bar, title-'Fruit sold', x-[apples, pears, plums],
        height-[12, 7, 9], color-[orangered, gold, purple]]
```

The supported kinds are plot, scatter, step, stem, ecdf, bar, barh, hist,
pie, stackplot, errorbar, boxplot, eventplot, loglog, semilogx and
semilogy. If the notebook cannot draw one of the options you gave, it
names the option below the plot, for example `% Not drawn here: hatch.`
`plots.ipynb` has one plot of each kind.

A saved notebook stores every output in a format that can be displayed
without a kernel: tables as markdown, graphs as SVG together with their
DOT source, and plots as Vega-Lite specifications. A viewer that cannot
draw Vega-Lite shows a short description of the plot, such as
`bar plot: Fruit sold`.

## Files

The engine sees the files of the file browser under `/drive`. Each
notebook's session starts in the folder that contains the notebook. If you
save or edit a file in the file browser, the next cell can load it with
`consult/1`. If a query writes a file, it shows up in the file browser.

```prolog
%%file colours.pl
colour(red).
colour(blue).
```
```prolog
findall(C, colour(C), L).
```
```
L = [red, blue].
```
```prolog
open('out.txt', write, _S), write(_S, hello), close(_S).
```

`jupyter:pwd` prints the session's working directory and `jupyter:cd(Dir)`
changes it.

## Libraries

`use_module(library(Name))` loads the engine's own libraries, the same as
outside a notebook: `clpfd`, `lists` and the others listed in the
[predicate reference](predicates.md).

You can also import the library collections of other Prolog systems with
`jupyter:import_library/1`:

- `jupyter:import_library(scryer)`, `swi` or `trealla` imports that
  system's library from the location WebShumway suggests for it.
- `jupyter:import_library(Dialect:Location)` or
  `jupyter:import_library(Location)` imports from a GitHub directory, a
  Prolog file, or a `.zip` or `.tar.gz` archive. The location is a URL or
  a file in the file browser. If a site does not allow other sites to read
  its files, the error message says so.

Once a collection is imported, `use_module(library(Name))` loads its
libraries. The browser stores the imported collections and shares them
between all the notebooks and [WebShumway](webshumway.md#libraries). A
collection you import in the demo is available in your notebooks too.

## Where your work is kept

Your notebooks and files are stored by the browser, in the site's storage.
They are still there the next time you visit with the same browser, and
they are deleted if you clear the site's data. To keep a copy outside the
browser, use **File → Download**. To bring a file in, upload it from the
file browser.

Once you change and save one of the example notebooks, the browser keeps
showing your copy. If the site later publishes a newer version of that
example, you will not see it, and nothing tells you that it exists. To get
the new version, rename or duplicate your copy and then delete the
example. The site's version comes back. If you delete the example without
keeping a copy, your changes are lost.

## Sessions

Each notebook has its own session: a separate engine with everything the
notebook has defined and loaded, working in the notebook's folder. A page
can run up to ten sessions at the same time. If you open one more, the
notebook tells you how to free one up. A session keeps running after you
close its notebook's tab. To end it, shut it down in the **Running
Terminals and Kernels** panel.

**Restart** (in the **Kernel** menu) starts a new session, and everything
the old one defined is gone. Your `%%user` files are still in the file
browser, and running a `%%user` cell loads its file again.

**Interrupt** stops the running query and ends the session. The next cell
you run starts a new session, and its output tells you so. The session is
not kept because it would also keep whatever the stopped query had already
done, for example an `assert` whose matching `retract` never ran, and you
would have no way to see it. A new session has nothing left half done. If
the interrupt arrives before the cell's query has started, nothing runs
and the session is kept.

**The tracer.** `jupyter:trace(Goal)` prints each port of Goal as it runs:

```prolog
jupyter:trace(append([1], [2], L)).
```
```
   Call: (1) append([1], [2], _G122751)
   Exit: (1) append([1], [2], [1, 2])
L = [1, 2].
```

A notebook cannot stop and wait for you at a breakpoint, so the tracer
prints every port and never pauses. If you run `trace`, `trace/1`,
`trace/2` or `leash/1` in a cell, the cell tells you to call
`jupyter:trace(Goal)`.

### If the runtime stops answering

In Safari and other browsers built on WebKit, the thread that runs the
engine sometimes misses a call from the page. This is not specific to
Shumway: a .NET app that does not use Shumway does the same. The page
notices when a call is late and wakes the runtime's threads, so the cell
answers a few seconds later than usual. If the runtime still does not
answer, or does not start, the cell that was waiting shows this message,
and so does every cell you run after it:

```
The page's runtime stopped answering, and only reloading the page starts it again. Save the notebook first: its files stay, and the sessions start again with nothing loaded.
```

You can still save the notebook at that point, and reloading the page
starts the runtime again. A query can take as long as it needs: the
notebook can tell a busy runtime from one that has stopped.

## Compatibility

The kernel uses the same protocol as Hercutalk, the Jupyter kernel of
Logtalk, and its magics and `jupyter` predicates behave the same way. This
is tested against a set of sessions recorded from Hercutalk. Hercutalk's
widgets are not supported yet. Shumway adds `jupyter:display/2`,
`jupyter:import_library/1`, and answers that show the constraints left on
their variables. Notebooks saved with the hhu-stups Prolog kernel open
with this kernel.

## A site of your own

The kernel is available as a Python package,
`jupyterlite-shumway-prolog-kernel`. Install it together with JupyterLite,
and the site you build includes the kernel:

```bash
python -m pip install jupyterlite-core jupyter-server jupyterlite-shumway-prolog-kernel
jupyter lite build
```

The build copies the engine into the site and makes its pages cross-origin
isolated, so the site works on hosts that cannot send the isolation
headers. [`jupyterlite/PACKAGE.md`](../../jupyterlite/PACKAGE.md) explains
what the build adds, how to make Prolog the default kernel, what to do on
a host that does send the headers, and the kernel's settings, such as the
number of sessions in a page and how long to wait for the runtime.

[`jupyterlite/README.md`](../../jupyterlite/README.md) explains how the
wheel and this site are built and tested.
