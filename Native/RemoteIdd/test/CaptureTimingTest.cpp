// Portable cadence tests; no clock, capture device or Windows runtime needed.
#include "../CaptureTiming.h"
#ifdef NDEBUG
#error "RemoteIdd contract tests require assertions"
#endif
#include <cassert>
#include <cstdio>
#include <limits>

using namespace osms::ridd;

int main()
{
    CaptureInterval cadence;
    assert(cadence.Due(0));
    assert(!cadence.Due(0));
    assert(!cadence.Due(kCaptureHealthIntervalMs - 1));
    assert(cadence.Due(kCaptureHealthIntervalMs));
    // A rejected tick must not slide the next deadline forward.
    assert(!cadence.Due(kCaptureHealthIntervalMs + 1));
    assert(cadence.Due(2 * kCaptureHealthIntervalMs));
    // A long pause yields one due tick, not a burst of missed ticks.
    assert(cadence.Due(10000));
    assert(!cadence.Due(10000));
    assert(!cadence.Due(10249));
    assert(cadence.Due(10250));
    // Reset forces the next tick even at the same timestamp.
    cadence.Reset();
    assert(cadence.Due(10250));
    assert(!cadence.Due(10250));
    // A clock discontinuity establishes a new cadence without underflow.
    assert(cadence.Due(2));
    assert(!cadence.Due(251));
    assert(cadence.Due(252));
    // Explicit intervals, including zero, and unsigned wraparound.
    cadence.Reset();
    assert(cadence.Due(0, 10));
    assert(!cadence.Due(9, 10));
    assert(cadence.Due(10, 10));
    assert(cadence.Due(10, 0));
    const auto max = std::numeric_limits<uint64_t>::max();
    assert(cadence.Due(max - 1));
    assert(!cadence.Due(max));
    assert(cadence.Due(0));
    assert(!cadence.Due(1));
    assert(cadence.Due(kCaptureHealthIntervalMs));
    std::puts("PASS: capture cadence boundaries, reset, clock discontinuity and wraparound.");
}
