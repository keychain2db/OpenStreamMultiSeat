// Synthetic GPU transport qualification; no driver installation or elevated access.
#define NOMINMAX
#include "../NamedFramePublisher.h"
#include "../NamedFrameConsumer.h"
#include <dxgi1_2.h>
#include <bcrypt.h>
#include <vector>
#include <cstdio>
#include <string>
#include <initializer_list>

using Microsoft::WRL::ComPtr;
using namespace osms::ridd;
namespace {
constexpr const wchar_t* kNs = L"Local\\";

LONGLONG Qpc()
{
    LARGE_INTEGER t;
    QueryPerformanceCounter(&t);
    return t.QuadPart;
}


bool CreateDevice(ComPtr<ID3D11Device>& dev, ComPtr<ID3D11DeviceContext>& ctx)
{
    // Adaptador 0, el mismo para los dos procesos (en el driver sería RenderAdapterLuid).
    ComPtr<IDXGIFactory1> factory;
    ComPtr<IDXGIAdapter1> adapter;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))) || FAILED(factory->EnumAdapters1(0, &adapter)))
        return false;
    return SUCCEEDED(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
                                       D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0,
                                       D3D11_SDK_VERSION, &dev, nullptr, &ctx));
}

// FrameId <-> color (B8G8R8A8_UNORM: n/255 vuelve exacto como el byte n).
void ColorFor(UINT64 id, float rgba[4])
{
    rgba[0] = static_cast<float>(id & 0xFF) / 255.0f;
    rgba[1] = static_cast<float>((id >> 8) & 0xFF) / 255.0f;
    rgba[2] = static_cast<float>((id >> 16) & 0xFF) / 255.0f;
    rgba[3] = 1.0f;
}

UINT64 IdFromBgra(const BYTE* px) { return px[2] | (px[1] << 8) | (px[0] << 16); }


int g_fail = 0;
void Check(bool ok, const char* what, const char* detail)
{
    std::printf("  [%s] %s (%s)\n", ok ? "PASS" : "FAIL", what, detail);
    if (!ok) g_fail = 1;
}


UINT64 ReadId(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* tex)
{
    D3D11_TEXTURE2D_DESC desc;
    tex->GetDesc(&desc);
    desc.Usage = D3D11_USAGE_STAGING;
    desc.BindFlags = 0;
    desc.MiscFlags = 0;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Texture2D> staging;
    if (FAILED(dev->CreateTexture2D(&desc, nullptr, &staging))) return 0;
    ctx->CopyResource(staging.Get(), tex);
    D3D11_MAPPED_SUBRESOURCE map;
    if (FAILED(ctx->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &map))) return 0;
    UINT64 id = IdFromBgra(static_cast<const BYTE*>(map.pData));
    ctx->Unmap(staging.Get(), 0);
    return id;
}


// Construct an isolated synthetic grant from this test process's actual logon.
// No service endpoint or real device is involved.
bool MakeTestGrant(HANDLE token, CaptureAdmission& grant)
{
    DWORD session = 0, size = 0;
    TOKEN_STATISTICS statistics{};
    if (!GetTokenInformation(token, TokenSessionId, &session, sizeof(session), &size) ||
        !session || !GetTokenInformation(token, TokenStatistics, &statistics, sizeof(statistics), &size))
        return false;
    size = 0;
    if (GetTokenInformation(token, TokenLogonSid, nullptr, 0, &size) ||
        GetLastError() != ERROR_INSUFFICIENT_BUFFER || size < sizeof(TOKEN_GROUPS) || size > 65536)
        return false;
    std::vector<BYTE> buffer(size);
    if (!GetTokenInformation(token, TokenLogonSid, buffer.data(), size, &size)) return false;
    const auto* groups = reinterpret_cast<const TOKEN_GROUPS*>(buffer.data());
    if (groups->GroupCount != 1) return false;
    const auto& group = groups->Groups[0];
    if ((group.Attributes & SE_GROUP_LOGON_ID) != SE_GROUP_LOGON_ID ||
        !(group.Attributes & SE_GROUP_ENABLED) || (group.Attributes & SE_GROUP_USE_FOR_DENY_ONLY) ||
        !group.Sid || !IsValidSid(group.Sid)) return false;
    const SID_IDENTIFIER_AUTHORITY nt = SECURITY_NT_AUTHORITY;
    const auto* authority = GetSidIdentifierAuthority(group.Sid);
    for (size_t i = 0; i < sizeof(nt.Value); ++i)
        if (authority->Value[i] != nt.Value[i]) return false;
    if (*GetSidSubAuthorityCount(group.Sid) != 3 ||
        *GetSidSubAuthority(group.Sid, 0) != SECURITY_LOGON_IDS_RID) return false;
    CaptureAdmission candidate{};
    candidate.Version = kAdmissionVersion;
    candidate.SessionId = session;
    candidate.MonitorCount = 1;
    candidate.AuthenticationId = (static_cast<uint64_t>(static_cast<uint32_t>(statistics.AuthenticationId.HighPart)) << 32) |
        statistics.AuthenticationId.LowPart;
    candidate.LogonSidHigh = *GetSidSubAuthority(group.Sid, 1);
    candidate.LogonSidLow = *GetSidSubAuthority(group.Sid, 2);
    TextureNonce nonce{};
    if (BCryptGenRandom(nullptr, nonce.data(), static_cast<ULONG>(nonce.size()), BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0)
        return false;
    constexpr char hex[] = "0123456789abcdef";
    for (size_t i = 0; i < nonce.size(); ++i)
    {
        candidate.Channel[2 * i] = hex[nonce[i] >> 4];
        candidate.Channel[2 * i + 1] = hex[nonce[i] & 15];
    }
    if (!ValidAdmission(candidate, session, 1)) return false;
    grant = candidate;
    return true;
}

// Validate that a readable slot cannot identify a non-primary connector.
void RunPrimarySlotIdentity()
{
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    HANDLE token = nullptr;
    CaptureAdmission grant{};
    if (!CreateDevice(device, context) || !OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
    { Check(false, "primary slot setup", "device or token"); return; }
    const bool granted = MakeTestGrant(token, grant);
    CloseHandle(token);
    if (!granted) { Check(false, "primary slot setup", "grant"); return; }
    const std::string id(grant.Channel, sizeof(grant.Channel));
    const auto slotName = ChannelObjectName(kNs, id, false);
    const auto readyName = ChannelObjectName(kNs, id, true);
    SetLastError(ERROR_SUCCESS);
    HANDLE map = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(NamedFrameSlot), slotName.c_str());
    const bool newMap = map && GetLastError() != ERROR_ALREADY_EXISTS;
    SetLastError(ERROR_SUCCESS);
    HANDLE ready = newMap ? CreateEventW(nullptr, FALSE, FALSE, readyName.c_str()) : nullptr;
    const bool newEvent = ready && GetLastError() != ERROR_ALREADY_EXISTS;
    auto* slot = newEvent ? static_cast<NamedFrameSlot*>(MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, sizeof(NamedFrameSlot))) : nullptr;
    bool ok = false;
    if (slot)
    {
        slot->SessionId = grant.SessionId;
        slot->MonitorIndex = kPrimaryCaptureConnector;
        slot->Version = kNamedFrameVersion;
        NamedFrameConsumer reader(device, grant.SessionId, id, kNs);
        const bool opened = reader.Open();
        slot->MonitorIndex = 1;
        MemoryBarrier();
        NamedFrameConsumer invalid(device, grant.SessionId, id, kNs);
        ok = opened && reader.WaitFrame(0) == NamedFrameConsumer::Wait::Error && !invalid.Open();
        UnmapViewOfFile(slot);
    }
    if (ready) CloseHandle(ready);
    if (map) CloseHandle(map);
    Check(ok, "primary slot connector identity", "reject non-primary header");
}

// Single-logon laboratory handoff; separate from real SYSTEM-to-driver admission.
void RunNamedFrameChannel()
{
    std::printf("\n== experimental v3 frame channel\n");
    ComPtr<ID3D11Device> producer, consumer;
    ComPtr<ID3D11DeviceContext> pc, cc;
    HANDLE token = nullptr;
    if (!CreateDevice(producer, pc) || !CreateDevice(consumer, cc) ||
        !OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
    { Check(false, "v3 setup", "device or token"); return; }
    CaptureAdmission grant{};
    NamedFramePublisher publisher;
    bool ok = MakeTestGrant(token, grant) && publisher.OpenProvisioned(grant, kNs);
    auto invalidGrant = grant;
    invalidGrant.Version = 0;
    NamedFramePublisher invalidPublisher;
    NamedFrameConsumer reader(consumer, grant.SessionId, publisher.ChannelId(), kNs);
    NamedFrameConsumer wrong(consumer, grant.SessionId ^ 0x80000000u, publisher.ChannelId(), kNs);
    NamedFrameConsumer wrongNamespace(consumer, grant.SessionId, publisher.ChannelId(), L"Global\\");
    ok = ok && !invalidPublisher.OpenProvisioned(invalidGrant, kNs) && !wrong.Open() && !wrongNamespace.Open() && reader.Open() &&
        reader.WaitFrame(0) == NamedFrameConsumer::Wait::Timeout &&
        reader.WaitFrame(32) == NamedFrameConsumer::Wait::Timeout;
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = desc.Height = 64; desc.MipLevels = desc.ArraySize = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM; desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT; desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
    for (UINT64 id : {0x41ull, 0x52ull})
    {
        ComPtr<ID3D11Texture2D> source, captured;
        ComPtr<ID3D11RenderTargetView> view;
        ComPtr<IDXGIKeyedMutex> mutex;
        NamedFrameInfo info{};
        if (!ok || FAILED(producer->CreateTexture2D(&desc, nullptr, &source)) ||
            FAILED(producer->CreateRenderTargetView(source.Get(), nullptr, &view)) ||
            FAILED(source.As(&mutex)) || !publisher.SetProvisionedTexture(source.Get()) ||
            mutex->AcquireSync(0, 1000) != S_OK) { ok = false; break; }
        float color[4]; ColorFor(id, color); pc->ClearRenderTargetView(view.Get(), color);
        const bool published = publisher.Publish(static_cast<uint64_t>(Qpc()), 60, 1);
        const HRESULT released = mutex->ReleaseSync(0);
        // The first descriptor is available even without a ready-event wakeup.
        // The second tests the ordinary signal path and a duplicate wakeup.
        if (!published || FAILED(released) || (id != 0x41 && !publisher.SignalReady()) ||
            reader.WaitFrame(0) != NamedFrameConsumer::Wait::Frame || !reader.Acquire(1000, &captured, &info, false))
        { ok = false; break; }
        // A second consumer must time out, not consume or invalidate the
        // frame, while the first holds the keyed mutex. It can then open
        // the same idle frame without any new producer notification.
        ComPtr<ID3D11Device> startupDevice;
        ComPtr<ID3D11DeviceContext> startupContext;
        const bool startupCreated = CreateDevice(startupDevice, startupContext);
        NamedFrameConsumer startup(startupDevice, grant.SessionId, publisher.ChannelId(), kNs);
        ComPtr<ID3D11Texture2D> initial;
        NamedFrameInfo initialInfo{};
        const bool contended = startupCreated && startup.Open() && !startup.AcquireInitial(32, &initial, &initialInfo) &&
            !initial && !initialInfo.FrameId;
        ok = ReadId(consumer.Get(), cc.Get(), captured.Get()) == id && info.FrameId == (id == 0x41 ? 1u : 2u);
        ok = reader.Release() && ok; captured.Reset();
        ok = ok && contended && startup.AcquireInitial(1000, &initial, &initialInfo) &&
            initialInfo.FrameId == info.FrameId && ReadId(startupDevice.Get(), startupContext.Get(), initial.Get()) == id;
        ok = startup.Release() && ok; initial.Reset();
        ok = ok && reader.WaitFrame(0) == NamedFrameConsumer::Wait::Frame && reader.Acquire(1000, &captured, &info);
        ok = reader.Release() && ok; captured.Reset();
        ok = ok && reader.WaitFrame(0) == NamedFrameConsumer::Wait::Timeout && !reader.Acquire(0, &captured, &info);
        if (id == 0x52 && ok)
        {
            // A failed descriptor publication after a GPU update must not
            // expose new pixels under the previous valid frame ID. A fresh
            // consumer has no remembered sequence that could mask this bug.
            NamedFrameConsumer late(consumer, grant.SessionId, publisher.ChannelId(), kNs);
            ok = late.Open() && late.Acquire(1000, &captured, &info, false);
            ok = late.Release() && ok; captured.Reset();
            if (ok && mutex->AcquireSync(0, 1000) == S_OK)
            {
                ColorFor(0x63, color); pc->ClearRenderTargetView(view.Get(), color);
                const bool rejected = !publisher.Publish(0, 60, 1);
                const HRESULT releasedBad = mutex->ReleaseSync(0);
                ok = rejected && SUCCEEDED(releasedBad) && !late.Acquire(0, &captured, &info, false);
                ok = late.Release() && ok; captured.Reset();
            }
            else ok = false;
            if (ok && mutex->AcquireSync(0, 1000) == S_OK)
            {
                const bool repaired = publisher.Publish(static_cast<uint64_t>(Qpc()), 60, 1);
                const HRESULT releasedGood = mutex->ReleaseSync(0);
                ok = repaired && SUCCEEDED(releasedGood) && publisher.SignalReady() &&
                    late.Acquire(1000, &captured, &info, false) && info.FrameId == 3 &&
                    ReadId(consumer.Get(), cc.Get(), captured.Get()) == 0x63;
                ok = late.Release() && ok; captured.Reset();
            }
            else ok = false;
        }
    }
    // A waiter that has observed a descriptor but never acquired the texture
    // must also detect the subsequent clear, not return an initial timeout.
    NamedFrameConsumer waitingOnly(consumer, grant.SessionId, publisher.ChannelId(), kNs);
    ok = ok && waitingOnly.Open() && waitingOnly.WaitFrame(0) == NamedFrameConsumer::Wait::Frame;
    // Consume the invalidation signal with another reader before checking
    // the original reader. The stable invalid slot must still be an error.
    const auto readyName = ChannelObjectName(kNs, publisher.ChannelId(), true);
    HANDLE ready = OpenEventW(SYNCHRONIZE, FALSE, readyName.c_str());
    publisher.Close();
    if (!ready) ok = false;
    else { ok = ok && WaitForSingleObject(ready, 1000) == WAIT_OBJECT_0; CloseHandle(ready); }
    Check(ok && reader.WaitFrame(0) == NamedFrameConsumer::Wait::Error &&
          waitingOnly.WaitFrame(0) == NamedFrameConsumer::Wait::Error,
          "v3 session binding, frame generations and channel invalidation", "named GPU resource");
    CloseHandle(token);
}

// Verify channel ownership across independently provisioned synthetic devices.
// Replacing one primary channel must not affect another grant or its frame IDs.
void RunNamedIndependentChannels()
{
    std::printf("\n== v3 independent grant replacement\n");
    ComPtr<ID3D11Device> producer, consumer;
    ComPtr<ID3D11DeviceContext> pc, cc;
    HANDLE token = nullptr;
    if (!CreateDevice(producer, pc) || !CreateDevice(consumer, cc) ||
        !OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
    { Check(false, "v3 independent setup", "device or token"); return; }
    CaptureAdmission firstGrant{}, otherGrant{}, replacementGrant{};
    NamedFramePublisher primary, other, replacement;
    struct Surface
    {
        ComPtr<ID3D11Texture2D> Texture;
        ComPtr<ID3D11RenderTargetView> View;
        ComPtr<IDXGIKeyedMutex> Mutex;
    } first, second, third;
    auto create = [&](NamedFramePublisher& publisher, Surface& surface, CaptureAdmission& grant)
    {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = desc.Height = 64; desc.MipLevels = desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM; desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
        return MakeTestGrant(token, grant) && publisher.OpenProvisioned(grant, kNs) &&
            SUCCEEDED(producer->CreateTexture2D(&desc, nullptr, &surface.Texture)) &&
            SUCCEEDED(producer->CreateRenderTargetView(surface.Texture.Get(), nullptr, &surface.View)) &&
            SUCCEEDED(surface.Texture.As(&surface.Mutex)) && publisher.SetProvisionedTexture(surface.Texture.Get());
    };
    auto publish = [&](NamedFramePublisher& publisher, Surface& surface, UINT64 colorId)
    {
        if (surface.Mutex->AcquireSync(0, 1000) != S_OK) return false;
        float color[4]; ColorFor(colorId, color);
        pc->ClearRenderTargetView(surface.View.Get(), color);
        const bool published = publisher.Publish(static_cast<uint64_t>(Qpc()), 60, 1);
        const HRESULT released = surface.Mutex->ReleaseSync(0);
        return published && SUCCEEDED(released) && publisher.SignalReady();
    };
    auto read = [&](NamedFrameConsumer& reader, UINT64 colorId, UINT64 frameId)
    {
        ComPtr<ID3D11Texture2D> texture;
        NamedFrameInfo info{};
        if (reader.WaitFrame(1000) != NamedFrameConsumer::Wait::Frame ||
            !reader.Acquire(1000, &texture, &info)) return false;
        const bool valid = info.FrameId == frameId && ReadId(consumer.Get(), cc.Get(), texture.Get()) == colorId;
        return reader.Release() && valid;
    };
    bool ok = create(primary, first, firstGrant) && create(other, second, otherGrant);
    NamedFrameConsumer primaryReader(consumer, firstGrant.SessionId, primary.ChannelId(), kNs);
    NamedFrameConsumer otherReader(consumer, otherGrant.SessionId, other.ChannelId(), kNs);
    ok = ok && primary.ChannelId() != other.ChannelId() && primaryReader.Open() && otherReader.Open() &&
        publish(primary, first, 0x41) && publish(other, second, 0x52);
    // Hold primary's mutex while the other grant advances independently.
    ComPtr<ID3D11Texture2D> held;
    NamedFrameInfo info{};
    if (ok) ok = primaryReader.Acquire(1000, &held, &info) && info.FrameId == 1 &&
        read(otherReader, 0x52, 1) && publish(other, second, 0x53) && read(otherReader, 0x53, 2);
    ok = primaryReader.Release() && ok; held.Reset();
    const auto oldId = primary.ChannelId();
    primary.Close();
    // Leave the old reader open, including its stale mapping and texture.
    // The fresh channel must not depend on that reader releasing its objects.
    ok = ok && primaryReader.WaitFrame(1000) == NamedFrameConsumer::Wait::Error &&
        !primaryReader.Acquire(0, &held, &info) && create(replacement, third, replacementGrant) &&
        replacement.ChannelId() != oldId && replacement.ChannelId() != other.ChannelId();
    NamedFrameConsumer replacementReader(consumer, replacementGrant.SessionId, replacement.ChannelId(), kNs);
    ok = ok && replacementReader.Open() && publish(replacement, third, 0x61) && read(replacementReader, 0x61, 1) &&
        publish(other, second, 0x54) && read(otherReader, 0x54, 3) &&
        !primaryReader.Acquire(0, &held, &info);
    Check(ok, "v3 independent grants survive channel replacement", "pixels, frame IDs and old channel invalidation");
    CloseHandle(token);
}

} // namespace

int wmain()
{
    RunPrimarySlotIdentity();
    RunNamedFrameChannel();
    RunNamedIndependentChannels();
    std::printf("\nRESULTADO: %s\n", g_fail ? "FALLO" : "OK");
    return g_fail;
}
