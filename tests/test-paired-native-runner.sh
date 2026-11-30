#!/usr/bin/env bash
# Inert fixture for the paired runner's orchestration and result reporting.
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/local/tests" "$work/apollo source/tests/remoteidd" "$work/bin"
cp "$root/tests/run-paired-native-contracts.sh" "$root/tests/verify-apollo-test-inventory.cjs" \
  "$root/tests/verify-native-test-inventory.cjs" "$work/local/tests/"
export PAIR_LOG="$work/events"
export PATH="$work/bin:$PATH"
cat > "$work/local/tests/verify-remoteidd-contracts.cjs" <<'JS'
const fs = require('node:fs');
fs.appendFileSync(process.env.PAIR_LOG, 'parity\n');
if (process.env.PAIR_FAIL === '1') process.exitCode = 3;
JS
cat > "$work/local/tests/run-native-contracts.sh" <<'SH'
#!/usr/bin/env bash
printf 'openstreamms\n' >> "$PAIR_LOG"
SH
cat > "$work/bin/cmake" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
case $1 in
  -S)
    [[ $2 == *'/apollo source/tests/remoteidd' && $3 == -B ]]
    config=${4##*/}
    printf 'configure %s\n' "$config" >> "$PAIR_LOG"
    if [[ ${PAIR_FAIL:-0} == 1 && $config == Debug ]]; then exit 7; fi
    ;;
  --build)
    printf 'build %s\n' "${2##*/}" >> "$PAIR_LOG"
    ;;
  *) exit 2 ;;
esac
SH
cat > "$work/bin/ctest" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
[[ $1 == --test-dir && $3 == -C ]]
if [[ $5 == --show-only=json-v1 ]]; then
  printf 'inventory %s\n' "$4" >> "$PAIR_LOG"
  if [[ ${PAIR_FAIL:-0} == 2 && $4 == Debug ]]; then
    printf '%s\n' '{"kind":"ctestInfo","version":{"major":1},"tests":[]}'
  else
    printf '%s\n' '{"kind":"ctestInfo","version":{"major":1},"tests":[{"name":"NamedFrameContractTest","command":["fixture"],"properties":[]},{"name":"DisplayBindingTest","command":["fixture"],"properties":[]}]}'
  fi
  exit 0
fi
[[ $5 == --output-on-failure && $6 == --no-tests=error ]]
[[ $UBSAN_OPTIONS == halt_on_error=1 ]]
printf 'test %s\n' "$4" >> "$PAIR_LOG"
if [[ ${PAIR_FAIL:-0} == 1 ]]; then exit 8; fi
SH
chmod +x "$work/bin/cmake" "$work/bin/ctest"
runner="$work/local/tests/run-paired-native-contracts.sh"
: > "$PAIR_LOG"
PAIR_FAIL=0 bash "$runner" "$work/apollo source" > "$work/pass" 2>&1
grep -Fx 'Paired qualification: 4 stages passed, 0 failed' "$work/pass"
expected=$'parity\nopenstreamms\nconfigure Debug\nbuild Debug\ninventory Debug\ntest Debug\nconfigure Release\nbuild Release\ninventory Release\ntest Release'
[[ $(cat "$PAIR_LOG") == "$expected" ]]
: > "$PAIR_LOG"
if PAIR_FAIL=1 bash "$runner" "$work/apollo source" > "$work/fail" 2>&1; then
  echo 'Expected failed paired qualification' >&2; exit 1
fi
grep -Fx 'FAIL: Shared source parity (exit 3)' "$work/fail"
grep -Fx 'FAIL: Apollo Debug contracts (exit 7)' "$work/fail"
grep -Fx 'FAIL: Apollo Release contracts (exit 8)' "$work/fail"
grep -Fx 'Paired qualification: 1 stages passed, 3 failed' "$work/fail"
expected=$'parity\nopenstreamms\nconfigure Debug\nconfigure Release\nbuild Release\ninventory Release\ntest Release'
[[ $(cat "$PAIR_LOG") == "$expected" ]]
# A missing required registration fails that stage without executing its tests.
: > "$PAIR_LOG"
if PAIR_FAIL=2 bash "$runner" "$work/apollo source" > "$work/inventory-fail" 2>&1; then
  echo 'Expected failed inventory qualification' >&2; exit 1
fi
grep -Fx 'FAIL: Apollo Debug contracts (exit 1)' "$work/inventory-fail"
grep -Fx 'Paired qualification: 3 stages passed, 1 failed' "$work/inventory-fail"
expected=$'parity\nopenstreamms\nconfigure Debug\nbuild Debug\ninventory Debug\nconfigure Release\nbuild Release\ninventory Release\ntest Release'
[[ $(cat "$PAIR_LOG") == "$expected" ]]
if bash "$runner" "$work/missing" > "$work/usage" 2>&1; then exit 1; fi
grep -F 'Usage:' "$work/usage"
echo 'PASS: paired runner aggregates independent stages and skips dependent steps on failure.'
