#!/usr/bin/env bash
# Local paired-source qualification: no driver, service, GPU or network required.
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
if [[ $# != 1 || ! -d $1 ]]; then
  echo 'Usage: bash tests/run-paired-native-contracts.sh <Apollo source root>' >&2
  exit 1
fi
apollo=$(cd -- "$1" && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
export CXX=${CXX:-c++}
export UBSAN_OPTIONS=halt_on_error=1
passed=0
failed=0

stage() {
  local label=$1
  shift
  echo "== $label =="
  if "$@"; then
    echo "PASS: $label"
    passed=$((passed + 1))
  else
    local status=$?
    echo "FAIL: $label (exit $status)" >&2
    failed=$((failed + 1))
  fi
}

apollo_contracts() {
  local config=$1 build="$work/$1"
  cmake -S "$apollo/tests/remoteidd" -B "$build" \
    -DCMAKE_BUILD_TYPE="$config" \
    '-DCMAKE_CXX_FLAGS=-Wall -Wextra -Werror -fsanitize=address,undefined -fno-omit-frame-pointer' \
    -DCMAKE_EXE_LINKER_FLAGS=-no-pie &&
  cmake --build "$build" --config "$config" &&
  ctest --test-dir "$build" -C "$config" --show-only=json-v1 |
    node "$root/tests/verify-apollo-test-inventory.cjs" &&
  ctest --test-dir "$build" -C "$config" --output-on-failure --no-tests=error
}

stage 'Shared source parity' node "$root/tests/verify-remoteidd-contracts.cjs" "$apollo"
stage 'OpenStreamMS native contracts' bash "$root/tests/run-native-contracts.sh"
stage 'Apollo Debug contracts' apollo_contracts Debug
stage 'Apollo Release contracts' apollo_contracts Release
printf 'Paired qualification: %s stages passed, %s failed\n' "$passed" "$failed"
((failed == 0))
