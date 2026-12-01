#include "../NamedFrameContract.h"
#ifdef NDEBUG
#error "RemoteIdd contract tests require assertions"
#endif
#include <cassert>
#include <algorithm>
#include <cstring>
#include <iostream>

using namespace osms::ridd;
int main()
{
    const std::string id = "0123456789abcdef0123456789abcdef";
    assert(ValidChannelId(id));
    assert(!ValidChannelId(std::string(32, '0')));
    assert(!ValidChannelId(std::string(32, 'A')));
    assert(!ValidChannelId(id + "x"));
    assert(!ValidChannelId(std::string(31, 'a') + '\0'));
    assert(ChannelObjectName(L"Global\\", id, false) != ChannelObjectName(L"Global\\", id, true));
    assert(ChannelObjectName(L"Global\\", id, true) != ChannelObjectName(L"Local\\", id, true));
    assert(ChannelObjectName(L"Other\\", id, false).empty());
    NamedFrameInfo frame{};
    frame.FrameId = frame.QpcPresent = 1;
    frame.Width = 1920; frame.Height = 1080; frame.RefreshNumer = 60; frame.RefreshDenom = 1; frame.DxgiFormat = 87;
    const auto name = MakeTextureName(L"Global\\", TextureNonce{});
    std::transform(name.begin(), name.end(), frame.TextureName, [](wchar_t c) { return static_cast<char>(c); });
    assert(ValidNamedFrame(frame, L"Global\\"));
    assert(IsNewNamedFrame(frame, 0));
    assert(!IsNewNamedFrame(frame, 1));
    assert(!IsNewNamedFrame(frame, 2));
    auto next = frame; next.FrameId = 2;
    assert(IsNewNamedFrame(next, 1));
    next.FrameId = UINT64_MAX;
    assert(IsNewNamedFrame(next, UINT64_MAX - 1));
    assert(!IsNewNamedFrame(next, UINT64_MAX));
    assert(FrameTextureName(frame, L"Global\\") == name);
    auto hidden = frame; hidden.TextureName[name.size() + 1] = 'x';
    assert(!ValidNamedFrame(hidden, L"Global\\"));
    assert(!ValidNamedFrame(frame, L"Local\\"));
    auto copy = frame;
    assert(SameNamedTexture(frame, copy, L"Global\\"));
    copy.TextureName[name.size() - 1] = '1';
    assert(!SameNamedTexture(frame, copy, L"Global\\"));
    copy = frame; copy.Reserved = 1; assert(!ValidNamedFrame(copy, L"Global\\"));
    copy = frame; copy.FrameId = 0; assert(!ValidNamedFrame(copy, L"Global\\"));
    copy = frame; copy.DxgiFormat = 0; assert(!ValidNamedFrame(copy, L"Global\\"));
    copy = frame; copy.Width = UINT32_MAX; assert(!ValidNamedFrame(copy, L"Global\\"));
    copy = frame; copy.RefreshDenom = 0; assert(!ValidNamedFrame(copy, L"Global\\"));
    copy = frame; copy.RefreshNumer = UINT32_MAX; assert(!ValidNamedFrame(copy, L"Global\\"));
    copy = frame; std::memset(copy.TextureName, 'a', sizeof(copy.TextureName)); assert(!ValidNamedFrame(copy, L"Global\\"));
    assert(ClassifyNamedFrame(frame, {}, 0, L"Global\\") == NamedFrameAvailability::Fresh);
    assert(ClassifyNamedFrame(frame, frame, 0, L"Global\\") == NamedFrameAvailability::Fresh); // non-consuming probe
    assert(ClassifyNamedFrame(frame, frame, 1, L"Global\\") == NamedFrameAvailability::Idle);
    assert(ClassifyNamedFrame({}, frame, 1, L"Global\\") == NamedFrameAvailability::Invalid);
    assert(ClassifyNamedFrame(frame, next, 0, L"Global\\") == NamedFrameAvailability::Invalid);
    auto reused = frame; reused.Width++;
    assert(!NamedFrameFollows(reused, frame, L"Global\\"));
    reused = frame; reused.QpcPresent++;
    assert(!NamedFrameFollows(reused, frame, L"Global\\"));
    reused = frame; reused.TextureName[name.size() - 1] = '1';
    assert(!NamedFrameFollows(reused, frame, L"Global\\"));
    reused.FrameId++;
    assert(NamedFrameFollows(reused, frame, L"Global\\"));
    // The wait/read path must remember a frame even if no texture is ever
    // acquired. A cleared slot or rewritten identity is no longer startup.
    NamedFrameInfo observed{};
    assert(ObserveNamedFrame(frame, observed, 0, L"Global\\") == NamedFrameAvailability::Fresh);
    assert(observed.FrameId == frame.FrameId);
    assert(ObserveNamedFrame({}, observed, 0, L"Global\\") == NamedFrameAvailability::Invalid);
    auto changed = frame; changed.Width++;
    assert(ObserveNamedFrame(changed, observed, 0, L"Global\\") == NamedFrameAvailability::Invalid);
    assert(observed.Width == frame.Width);
    assert(ObserveNamedFrame(frame, observed, 1, L"Global\\") == NamedFrameAvailability::Idle);
    assert(EmptyNamedFrame({}));
    assert(!EmptyNamedFrame(frame));
    NamedFrameInfo malformed{}; malformed.TextureName[63] = 'x';
    assert(!EmptyNamedFrame(malformed));
    malformed = {}; malformed.Width = 1;
    assert(!EmptyNamedFrame(malformed));
    assert(NamedFrameWaitSlice(100, 100, 0) == 0);
    assert(NamedFrameWaitSlice(100, 100, 1000) == 16);
    assert(NamedFrameWaitSlice(100, 1095, 1000) == 5);
    assert(NamedFrameWaitSlice(100, 1100, 1000) == 0);
    assert(NamedFrameWaitSlice(100, 99, 1000) == 0);
    assert(NamedFrameWaitSlice(UINT64_MAX - 10, UINT64_MAX, 16) == 6);
    NamedTextureOpenRetry retry;
    const auto resource = FrameTextureNameView(frame, L"Global\\");
    const auto replacement = FrameTextureNameView(reused, L"Global\\");
    assert(retry.Due(resource, 0));
    retry.Failed(resource, 100);
    assert(!retry.Due(resource, 100));
    assert(!retry.Due(resource, 349));
    assert(retry.Due(resource, 350));
    assert(retry.Due(replacement, 101));
    assert(retry.Due(resource, 99));
    retry.Failed(resource, UINT64_MAX - 10);
    assert(!retry.Due(resource, UINT64_MAX));
    retry.Reset();
    assert(retry.Due(resource, 100));
    std::cout << "Named frame contract passed\n";
}
