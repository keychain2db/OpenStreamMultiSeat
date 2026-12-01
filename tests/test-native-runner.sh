#!/usr/bin/env bash
# Test the runner's control flow without compiling product code.
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir "$work/bin"
export RUNNER_FIXTURE_LOG="$work/events"
export PATH="$work/bin:$PATH"

# The fixture compiler produces a harmless executable, or fails one compile.
cat > "$work/bin/fixture-cxx" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
out=${!#}
name=${out##*/}
printf 'compile %s\n' "$name" >> "$RUNNER_FIXTURE_LOG"
if [[ ${RUNNER_FIXTURE_FAIL:-0} == 1 && $name == InstanceSessionTest ]]; then exit 23; fi
printf '#!/usr/bin/env bash\nexit 0\n' > "$out"
chmod +x "$out"
SH
# Verify the timeout arguments and UBSan policy on every attempted execution.
cat > "$work/bin/timeout" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
[[ $# == 3 && $1 == --kill-after=5s && $2 == 30s && $UBSAN_OPTIONS == halt_on_error=1 ]]
name=${3##*/}
printf 'run %s\n' "$name" >> "$RUNNER_FIXTURE_LOG"
if [[ ${RUNNER_FIXTURE_FAIL:-0} == 1 && $name == MonitorLayoutTest ]]; then exit 124; fi
exec "$3"
SH
chmod +x "$work/bin/fixture-cxx" "$work/bin/timeout"

export CXX=fixture-cxx
: > "$RUNNER_FIXTURE_LOG"
RUNNER_FIXTURE_FAIL=0 bash "$root/tests/run-native-contracts.sh" > "$work/pass" 2>&1
# Use the actual compilation list count, but require an execution for each.
compiled=$(grep -c '^compile ' "$RUNNER_FIXTURE_LOG")
[[ $compiled -gt 2 && $(grep -c '^run ' "$RUNNER_FIXTURE_LOG") == "$compiled" ]]
grep -Fx "Native contracts: $compiled passed, 0 failed" "$work/pass"

: > "$RUNNER_FIXTURE_LOG"
if RUNNER_FIXTURE_FAIL=1 bash "$root/tests/run-native-contracts.sh" > "$work/fail" 2>&1; then
    echo 'Expected the runner to report a failed suite' >&2
    exit 1
fi
[[ $(grep -c '^compile ' "$RUNNER_FIXTURE_LOG") == "$compiled" ]]
[[ $(grep -c '^run ' "$RUNNER_FIXTURE_LOG") == $((compiled - 1)) ]]
if grep -Fx 'run InstanceSessionTest' "$RUNNER_FIXTURE_LOG"; then
    echo 'A failed compilation must not be executed' >&2
    exit 1
fi
grep -Fx 'FAIL: InstanceSessionTest (compilation)' "$work/fail"
grep -Fx 'FAIL: MonitorLayoutTest (execution exit 124)' "$work/fail"
grep -Fx "Native contracts: $((compiled - 2)) passed, 2 failed" "$work/fail"
echo 'PASS: native runner aggregates failures, continues independent tests, and configures hard deadlines.'
