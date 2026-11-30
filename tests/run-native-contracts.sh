#!/usr/bin/env bash
# Linux portable contracts only: no driver, service, GPU or network required.
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
compiler=${CXX:-c++}
passed=0
failed=0

for test in SessionBindingTest InstanceSessionTest MonitorLayoutTest LoopbackAddressTest NamedTextureNameTest NamedFrameContractTest CaptureAdmissionTest CaptureTimingTest CommittedCaptureModeTest; do
  echo "$compiler $test"
  if ! "$compiler" -std=c++17 -Wall -Wextra -Werror -pthread -UNDEBUG \
    -fsanitize=address,undefined -fno-omit-frame-pointer -no-pie \
    "$root/Native/RemoteIdd/test/$test.cpp" -o "$work/$test"; then
    echo "FAIL: $test (compilation)" >&2
    failed=$((failed + 1))
    continue
  fi
  if UBSAN_OPTIONS=halt_on_error=1 timeout --kill-after=5s 30s "$work/$test"; then
    passed=$((passed + 1))
  else
    status=$?
    echo "FAIL: $test (execution exit $status)" >&2
    failed=$((failed + 1))
  fi
done
printf 'Native contracts: %s passed, %s failed\n' "$passed" "$failed"
((failed == 0))
