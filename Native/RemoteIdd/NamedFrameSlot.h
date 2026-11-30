// Windows shared slot, single writer and read-only consumers. The connector identity is always the primary display.
#pragma once
#include <windows.h>
#include "NamedFrameContract.h"

namespace osms::ridd
{
    struct alignas(8) NamedFrameSlot
    {
        uint32_t Version = 0, SessionId = 0, MonitorIndex = 0, Reserved = 0;
        volatile LONG64 Seq = 0;
        NamedFrameInfo Frame;
    };
    static_assert(sizeof(NamedFrameSlot) == 128, "Named slot ABI changed");

    inline void PublishNamedFrame(NamedFrameSlot* slot, const NamedFrameInfo& frame)
    {
        InterlockedIncrement64(&slot->Seq);
        slot->Frame = frame;
        InterlockedIncrement64(&slot->Seq);
    }

    inline bool ReadNamedFrame(const NamedFrameSlot* slot, NamedFrameInfo& frame)
    {
        for (int i = 0; i < 1000; ++i)
        {
            const LONG64 before = slot->Seq;
            MemoryBarrier();
            if (before & 1) { YieldProcessor(); continue; }
            frame = slot->Frame;
            MemoryBarrier();
            if (slot->Seq == before) return true;
        }
        return false;
    }
}
