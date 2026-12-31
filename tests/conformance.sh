#!/usr/bin/env bash
# The two conformance suites written outside this project, run on the built
# top level and compared with what the repository expects of them:
#
#   tests/schimpf      the ISO test patterns: tests/schimpf/expected.txt has
#                      the summary and the numbers of the tests that fail or
#                      are skipped. Any difference is an error, a test that
#                      now passes included: the file is then to be updated.
#   tests/conformity   the ISO conformity suites: tests/conformity/expected.txt
#                      has, for each suite, the least number of rows it must
#                      have and the rows that may fail. A new failing row is
#                      an error, and so is a suite with fewer rows than that,
#                      which means its rows were not extracted.
#
#   bash tests/conformance.sh                 # run what is on disk
#   bash tests/conformance.sh --fetch         # download what is missing first
#   bash tests/conformance.sh --skip-missing  # a suite with no data is no failure
#   bash tests/conformance.sh --write-expected  # record this run as expected
#
# The data of both suites is not in the repository (tests/schimpf/suite and
# tests/conformity/artifacts are ignored by git). Without --fetch a suite
# whose data is missing is reported as skipped and the script fails: a run
# that checked nothing is not a pass. The gate runs it with --skip-missing,
# so a clone without the data still passes, and says what it skipped.
#
# SHUMWAY names the top level to run; by default the one `dotnet build -c
# Release` collects in dist/Release.

set -u
root="$(cd "$(dirname "$0")/.." && pwd)"
fetch=0
write=0
missing=1
for arg in "$@"; do
    case "$arg" in
        --fetch) fetch=1 ;;
        --write-expected) write=1 ;;
        --skip-missing) missing=0 ;;
        *) echo "unknown argument: $arg" >&2; exit 2 ;;
    esac
done

if [ -n "${SHUMWAY:-}" ]; then
    top=("$SHUMWAY")
elif [ -x "$root/dist/Release/shumway.exe" ]; then
    top=("$root/dist/Release/shumway.exe")
elif [ -x "$root/dist/Release/shumway" ]; then
    top=("$root/dist/Release/shumway")
elif [ -f "$root/dist/Release/shumway.dll" ]; then
    top=(dotnet "$root/dist/Release/shumway.dll")
else
    echo "no top level in dist/Release: run 'dotnet build -c Release' first" >&2
    exit 2
fi

out="$root/tests/conformance-out"
mkdir -p "$out"
export SHUMWAY_HISTORY="$out/history"
status=0

# ----- the ISO test patterns -----

patterns() {
    local dir="$root/tests/schimpf"
    if [ ! -f "$dir/suite/iso.tst" ]; then
        if [ "$fetch" = 0 ]; then
            echo "RESULT: SKIPPED test patterns, tests/schimpf/suite is missing (see tests/schimpf/README.md, or --fetch)"
            return "$missing"
        fi
        mkdir -p "$dir/suite"
        curl -sSL -o "$out/iso_test_js.tgz" https://eclipseclp.org/wiki/uploads/Prolog/iso_test_js.tgz \
            && tar xzf "$out/iso_test_js.tgz" --strip-components=1 -C "$dir/suite" \
            || { echo "Failed! test patterns: could not download the suite"; return 1; }
    fi
    ( cd "$dir/suite" && echo "run_iso." | "${top[@]}" harness.pl ../auxiliaries_shumway.pl ../driver.pl ) \
        > "$out/patterns.txt" 2>&1
    {
        grep '^summary(' "$out/patterns.txt"
        grep '^Test [0-9]*: ' "$out/patterns.txt" | grep -v ': OK' | tr -d '\r' | awk '
            { n = $2; sub(":", "", n)
              kind = ($3 == "skipped") ? "skipped" : ($3 == "BROKEN") ? "broken" : "failed"
              ids[kind] = ids[kind] " " n }
            END { for (k in ids) print k ids[k] }' | sort
    } | tr -d '\r' > "$out/patterns.found"
    if [ ! -s "$out/patterns.found" ] || ! grep -q '^summary(' "$out/patterns.found"; then
        echo "Failed! test patterns: the run printed no summary (output in tests/conformance-out/patterns.txt)"
        return 1
    fi
    if [ "$write" = 1 ]; then
        cp "$out/patterns.found" "$dir/expected.txt"
        echo "test patterns: recorded in tests/schimpf/expected.txt"
        return 0
    fi
    if diff <(tr -d '\r' < "$dir/expected.txt") "$out/patterns.found" > "$out/patterns.diff"; then
        echo "Passed! test patterns: as expected, $(grep '^summary(' "$out/patterns.found")"
        return 0
    fi
    echo "Failed! test patterns: different from tests/schimpf/expected.txt (expected <, found >):"
    sed 's/^/    /' "$out/patterns.diff"
    return 1
}

# ----- the ISO conformity suites -----

conformity() {
    local dir="$root/tests/conformity"
    mkdir -p "$dir/artifacts"
    if [ "$fetch" = 0 ] && [ ! -f "$dir/artifacts/conformity.html" ]; then
        echo "RESULT: SKIPPED conformity suites, tests/conformity/artifacts has no pages (run with --fetch)"
        return "$missing"
    fi
    rm -f "$dir/artifacts/results.txt"
    ( cd "$dir" && "${top[@]}" run_shumway.pl < /dev/null ) > "$out/conformity.txt" 2>&1
    if [ ! -f "$dir/artifacts/results.txt" ]; then
        echo "Failed! conformity suites: the run wrote no results (output in tests/conformance-out/conformity.txt)"
        return 1
    fi
    # One line for each suite: name, rows that pass, rows, rows that fail.
    tr -d '\r' < "$dir/artifacts/results.txt" | awk '
        /^[a-z_]+: +[0-9]+\/[0-9]+/ {
            if (name != "") print name, pass, rows, failing
            name = $1; sub(":", "", name); split($2, c, "/"); pass = c[1]; rows = c[2]; failing = "-" }
        /^ +failing \([0-9]+\): / { failing = $0; sub(/^.*: \[/, "", failing); sub(/\].*$/, "", failing); gsub(/ /, "", failing) }
        END { if (name != "") print name, pass, rows, failing }' > "$out/conformity.found"
    if [ "$write" = 1 ]; then
        {
            echo "# suite, the least number of rows it has, the rows that may fail (- for none)"
            awk '{ print $1, $3, $4 }' "$out/conformity.found"
        } > "$dir/expected.txt"
        echo "conformity suites: recorded in tests/conformity/expected.txt"
        return 0
    fi
    local bad=0
    while read -r name least may; do
        case "$name" in ''|\#*) continue ;; esac
        local line
        line="$(grep "^$name " "$out/conformity.found")"
        if [ -z "$line" ]; then
            echo "Failed! conformity suites: $name did not run"
            bad=1
            continue
        fi
        set -- $line
        local pass="$2" rows="$3" failing="$4"
        if [ "$rows" -lt "$least" ]; then
            echo "Failed! conformity suites: $name has $rows rows, fewer than the $least expected"
            bad=1
        fi
        if [ "$failing" != "$may" ]; then
            echo "Failed! conformity suites: $name fails rows [$failing], expected [$may] ($pass/$rows pass)"
            bad=1
        fi
    done < <(tr -d '\r' < "$dir/expected.txt")
    if [ "$bad" = 0 ]; then
        echo "Passed! conformity suites: as expected, $(awk '{ printf "%s %s/%s  ", $1, $2, $3 }' "$out/conformity.found")"
    fi
    return "$bad"
}

patterns || status=1
conformity || status=1
exit "$status"
