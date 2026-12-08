// A virtual Xbox 360 controller for Play Mode (Linux): the VR controllers' buttons and sticks are sent through
// /dev/uinput, so the game sees an ordinary gamepad whichever input system it uses (Input Manager, Input
// System, Rewired...). It identifies as the wired Xbox 360 pad (045e:028e) with the kernel xpad driver's
// layout, which SDL and Unity map out of the box. Windows has no equivalent without a driver: there the
// C# side feeds the Input System instead, and these calls report "unsupported".

#include <cstdint>
#include <cstring>

#ifdef _WIN32
#define VRE_EXPORT extern "C" __declspec(dllexport)
#else
#define VRE_EXPORT extern "C" __attribute__((visibility("default")))
#include <cerrno>
#include <fcntl.h>
#include <linux/uinput.h>
#include <sys/ioctl.h>
#include <unistd.h>
#endif

// Matches VRGamepadState in C#.
struct VREPadState
{
    int16_t lx, ly, rx, ry;   // -32768..32767, +y = up
    uint8_t lt, rt;           // 0..255
    int8_t dpadX, dpadY;      // -1, 0, 1 (+y = up)
    uint32_t buttons;         // see kButtons
};

#ifndef _WIN32
namespace {

// Bit order of VREPadState.buttons: A B X Y LB RB Back Start Guide LS RS.
const int kButtons[] = { BTN_A, BTN_B, BTN_X, BTN_Y, BTN_TL, BTN_TR, BTN_SELECT, BTN_START, BTN_MODE, BTN_THUMBL, BTN_THUMBR };
const int kButtonCount = sizeof(kButtons) / sizeof(kButtons[0]);

int s_Fd = -1;
VREPadState s_Last{};
int s_Error = 0;

bool Emit(int type, int code, int value)
{
    input_event e{};
    e.type = static_cast<unsigned short>(type);
    e.code = static_cast<unsigned short>(code);
    e.value = value;
    return write(s_Fd, &e, sizeof(e)) == static_cast<ssize_t>(sizeof(e));
}

bool Abs(int code, int min, int max, int fuzz, int flat)
{
    uinput_abs_setup a{};
    a.code = static_cast<unsigned short>(code);
    a.absinfo.minimum = min;
    a.absinfo.maximum = max;
    a.absinfo.fuzz = fuzz;
    a.absinfo.flat = flat;
    return ioctl(s_Fd, UI_SET_ABSBIT, code) >= 0 && ioctl(s_Fd, UI_ABS_SETUP, &a) >= 0;
}

} // namespace
#endif

// 1 = created (or already there), 0 = not supported on this platform, <0 = -errno (e.g. -13: no permission
// for /dev/uinput).
VRE_EXPORT int VRE_PadCreate()
{
#ifdef _WIN32
    return 0;
#else
    if (s_Fd >= 0) return 1;
    s_Fd = open("/dev/uinput", O_WRONLY | O_NONBLOCK | O_CLOEXEC);
    if (s_Fd < 0) { s_Error = errno; return -s_Error; }

    bool ok = ioctl(s_Fd, UI_SET_EVBIT, EV_KEY) >= 0 && ioctl(s_Fd, UI_SET_EVBIT, EV_ABS) >= 0;
    for (int i = 0; ok && i < kButtonCount; i++) ok = ioctl(s_Fd, UI_SET_KEYBIT, kButtons[i]) >= 0;
    ok = ok && Abs(ABS_X, -32768, 32767, 16, 128) && Abs(ABS_Y, -32768, 32767, 16, 128)
            && Abs(ABS_RX, -32768, 32767, 16, 128) && Abs(ABS_RY, -32768, 32767, 16, 128)
            && Abs(ABS_Z, 0, 255, 0, 0) && Abs(ABS_RZ, 0, 255, 0, 0)
            && Abs(ABS_HAT0X, -1, 1, 0, 0) && Abs(ABS_HAT0Y, -1, 1, 0, 0);

    uinput_setup setup{};
    setup.id.bustype = BUS_USB;
    setup.id.vendor = 0x045e;
    setup.id.product = 0x028e;
    setup.id.version = 0x0110;
    strncpy(setup.name, "Microsoft X-Box 360 pad", UINPUT_MAX_NAME_SIZE - 1);
    ok = ok && ioctl(s_Fd, UI_DEV_SETUP, &setup) >= 0 && ioctl(s_Fd, UI_DEV_CREATE) >= 0;
    if (!ok)
    {
        s_Error = errno ? errno : EIO;
        close(s_Fd);
        s_Fd = -1;
        return -s_Error;
    }
    s_Last = VREPadState{};
    return 1;
#endif
}

// Sends what changed since the last call. Returns 1 if sent, 0 if there's no virtual pad.
VRE_EXPORT int VRE_PadSet(const VREPadState* s)
{
#ifdef _WIN32
    return 0;
#else
    if (s_Fd < 0 || !s) return 0;
    bool any = false;
    auto axis = [&](int code, int now, int before) { if (now != before) { Emit(EV_ABS, code, now); any = true; } };
    // evdev sticks are +y = down.
    axis(ABS_X, s->lx, s_Last.lx);
    axis(ABS_Y, s->ly == -32768 ? 32767 : -s->ly, s_Last.ly == -32768 ? 32767 : -s_Last.ly);
    axis(ABS_RX, s->rx, s_Last.rx);
    axis(ABS_RY, s->ry == -32768 ? 32767 : -s->ry, s_Last.ry == -32768 ? 32767 : -s_Last.ry);
    axis(ABS_Z, s->lt, s_Last.lt);
    axis(ABS_RZ, s->rt, s_Last.rt);
    axis(ABS_HAT0X, s->dpadX, s_Last.dpadX);
    axis(ABS_HAT0Y, -s->dpadY, -s_Last.dpadY);
    for (int i = 0; i < kButtonCount; i++)
    {
        bool now = (s->buttons >> i) & 1, before = (s_Last.buttons >> i) & 1;
        if (now != before) { Emit(EV_KEY, kButtons[i], now ? 1 : 0); any = true; }
    }
    if (any) Emit(EV_SYN, SYN_REPORT, 0);
    s_Last = *s;
    return 1;
#endif
}

VRE_EXPORT void VRE_PadDestroy()
{
#ifndef _WIN32
    if (s_Fd < 0) return;
    VREPadState zero{};
    VRE_PadSet(&zero); // release everything first
    ioctl(s_Fd, UI_DEV_DESTROY);
    close(s_Fd);
    s_Fd = -1;
#endif
}
