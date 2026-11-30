// SessionBinding.h — a RemoteIdd device must never switch its Windows session.
#pragma once
#include <atomic>
#include <cstdint>

namespace osms::ridd
{
    class SessionBinding
    {
    public:
        enum class Result { Bound, AlreadyBound, Rejected };

        Result TryBind(uint32_t session) noexcept
        {
            if (!session) return Result::Rejected;
            uint32_t expected = 0;
            if (m_session.compare_exchange_strong(expected, session)) return Result::Bound;
            return expected == session ? Result::AlreadyBound : Result::Rejected;
        }

        uint32_t Get() const noexcept { return m_session.load(); }

    private:
        std::atomic<uint32_t> m_session{ 0 };
    };
}
