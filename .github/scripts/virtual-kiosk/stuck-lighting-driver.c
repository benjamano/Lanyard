// A pretend FTD2XX.DLL, the driver the kiosk app talks to a USB lighting adapter through. Asking
// it which adapters are plugged in never comes back, which is how a faulty adapter left the real
// one at a venue. LightingScenario puts it where the kiosk app finds it.
#include <windows.h>

__declspec(dllexport) unsigned long __stdcall FT_CreateDeviceInfoList(unsigned long *count)
{
    (void)count;
    Sleep(INFINITE);
    return 0;
}
