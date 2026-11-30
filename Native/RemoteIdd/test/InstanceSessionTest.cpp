// Portable test of PnP instance identity parsing; no Windows API required.
#include "../InstanceSession.h"
#include <cstdio>

using namespace osms::ridd;

int main()
{
    struct Case { const wchar_t* Id; InstanceSessionResult Result; uint32_t Session; };
    constexpr auto missing = InstanceSessionResult::Missing;
    constexpr auto valid = InstanceSessionResult::Valid;
    constexpr auto invalid = InstanceSessionResult::Invalid;
    const Case cases[] = {
        { L"SWD\\RemoteDisplayEnum\\OsmsRemoteIdd_IndirectDisplay&SessionId_0008", valid, 8 },
        { L"SWD\\REMOTEDISPLAYENUM\\OSMSREMOTEIDD_INDIRECTDISPLAY&SESSIONID_0025", valid, 25 },
        { L"&sessionid_4294967295", valid, UINT32_MAX },
        { L"&SessionId_4294967296", invalid, 0 },
        { L"&SessionId_9999999999999999999999999", invalid, 0 },
        { L"&SessionId_0000", invalid, 0 },
        { L"&SessionId_", invalid, 0 },
        { L"&SessionId_1&SessionId_2", invalid, 0 },
        { L"&SessionId_12x", invalid, 0 },
        { L"&SessionId_+1", invalid, 0 },
        { L"&SessionId_-1", invalid, 0 },
        { L"&SessionId_ 1", invalid, 0 },
        { L"&SessionId_0x10", invalid, 0 },
        { L"&SessionId_12\\", invalid, 0 },
        { L"SWD\\RemoteDisplayEnum\\OsmsRemoteIdd_IndirectDisplay", missing, 0 },
        { L"", missing, 0 }
    };
    for (const auto& c : cases)
    {
        uint32_t session = 123;
        if (ParseInstanceSession(c.Id, session) != c.Result || session != c.Session)
            return 1;
    }
    std::puts("PASS: 16 instance-session parsing cases.");
    return 0;
}
