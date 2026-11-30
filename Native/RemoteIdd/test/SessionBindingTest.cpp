// Portable test: c++ -std=c++17 -pthread test/SessionBindingTest.cpp -o session-binding-test
#include "../SessionBinding.h"
#include <cstdio>
#include <thread>

using osms::ridd::SessionBinding;
using Result = SessionBinding::Result;

int main()
{
    SessionBinding binding;
    if (binding.Get() != 0 || binding.TryBind(0) != Result::Rejected ||
        binding.TryBind(42) != Result::Bound || binding.TryBind(42) != Result::AlreadyBound ||
        binding.TryBind(43) != Result::Rejected || binding.Get() != 42)
        return 1;

    // Two devices in one host must maintain independent bindings.
    SessionBinding other;
    if (other.TryBind(43) != Result::Bound || other.Get() != 43 || binding.Get() != 42 ||
        other.TryBind(42) != Result::Rejected || binding.TryBind(43) != Result::Rejected)
        return 3;

    for (int i = 0; i < 200; ++i)
    {
        SessionBinding raced;
        Result a = Result::Rejected, b = Result::Rejected;
        std::thread first([&] { a = raced.TryBind(1); });
        std::thread second([&] { b = raced.TryBind(2); });
        first.join();
        second.join();
        if (!((a == Result::Bound && b == Result::Rejected && raced.Get() == 1) ||
              (b == Result::Bound && a == Result::Rejected && raced.Get() == 2)))
            return 2;
    }
    std::puts("PASS: session binding rejects zero, confirms the original session, rejects rebinding and resolves concurrent binding.");
    return 0;
}
