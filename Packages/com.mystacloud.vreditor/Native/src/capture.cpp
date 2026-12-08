// Screen and window capture for VR screens.
//
// Linux: the desktop's ScreenCast portal (org.freedesktop.portal.ScreenCast) shows the desktop's own picker
// and hands us a PipeWire stream. GLib/GIO and PipeWire are loaded with dlopen, so the plugin still loads on
// systems without them (capture then reports why it can't start). A restore token lets the same monitor or
// window come back later without the picker.
// Windows: GDI. Monitors with BitBlt, windows with PrintWindow(PW_RENDERFULLCONTENT); the VR side lists the
// sources itself (VRE_CaptureListSources), since there is no system picker to show.
//
// Every capture runs on its own thread and keeps its newest frame as packed BGRA rows; C# copies it into a
// Texture2D (VRE_CaptureCopyFrame). All state is per capture id; nothing here touches Unity's graphics.

#ifdef _WIN32
#include <windows.h>
#include <dwmapi.h>
#else
#include <dlfcn.h>
#include <unistd.h>
#include <pipewire/pipewire.h>
#include <spa/param/video/format-utils.h>
#include <spa/param/video/type-info.h>
#include <spa/param/buffers.h>
#include <spa/debug/types.h>
#endif

#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#ifdef _WIN32
#define VRE_EXPORT extern "C" __declspec(dllexport)
#else
#define VRE_EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace {

enum CaptureState { Waiting = 0, Streaming = 1, Ended = 2, Failed = 3 };

struct Capture
{
    int id = 0;
    std::string source;              // what was asked for
    std::atomic<int> state{Waiting};
    std::atomic<bool> stop{false};
    std::thread thread;

    std::mutex mutex;                // guards everything below
    std::vector<uint8_t> frame;      // packed BGRA, top row first
    int width = 0, height = 0;
    unsigned long long serial = 0;   // +1 per new frame
    std::string message;             // why it failed or ended
    std::string token;               // Linux: restore token for next time
    std::string title;

    void SetMessage(const char* fmt, ...)
    {
        char buf[512];
        va_list a;
        va_start(a, fmt);
        vsnprintf(buf, sizeof buf, fmt, a);
        va_end(a);
        std::lock_guard<std::mutex> l(mutex);
        message = buf;
    }

    void Fail(const char* what)
    {
        SetMessage("%s", what);
        state = Failed;
    }

    // Copies one frame in, converting to BGRA. srcStride in bytes; swapRB for RGBA/RGBx sources.
    void Store(const uint8_t* src, int w, int h, int srcStride, bool swapRB, bool forceOpaque)
    {
        std::lock_guard<std::mutex> l(mutex);
        size_t row = size_t(w) * 4;
        frame.resize(row * h);
        for (int y = 0; y < h; y++)
        {
            const uint8_t* s = src + size_t(y) * srcStride;
            uint8_t* d = frame.data() + row * y;
            if (!swapRB && !forceOpaque) { memcpy(d, s, row); continue; }
            for (int x = 0; x < w; x++, s += 4, d += 4)
            {
                d[0] = swapRB ? s[2] : s[0];
                d[1] = s[1];
                d[2] = swapRB ? s[0] : s[2];
                d[3] = forceOpaque ? 255 : s[3];
            }
        }
        width = w;
        height = h;
        serial++;
    }
};

std::mutex s_CapturesMutex;
std::map<int, std::shared_ptr<Capture>> s_Captures;
int s_NextId = 1;

std::shared_ptr<Capture> Find(int id)
{
    std::lock_guard<std::mutex> l(s_CapturesMutex);
    auto it = s_Captures.find(id);
    return it == s_Captures.end() ? nullptr : it->second;
}

int CopyString(const std::string& s, char* buf, int len)
{
    if (!buf || len <= 0) return int(s.size());
    int n = int(s.size()) < len - 1 ? int(s.size()) : len - 1;
    memcpy(buf, s.data(), size_t(n));
    buf[n] = 0;
    return int(s.size());
}

#ifndef _WIN32
// ---------------------------------------------------------------- Linux: GLib/GIO and PipeWire via dlopen

// Minimal GLib declarations (types are opaque to us; only GError's layout is read).
typedef struct _GDBusConnection GDBusConnection;
typedef struct _GVariant GVariant;
typedef struct _GVariantType GVariantType;
typedef struct _GVariantBuilder GVariantBuilder;
typedef struct _GMainContext GMainContext;
typedef struct _GUnixFDList GUnixFDList;
typedef struct _GCancellable GCancellable;
struct GErrorS { unsigned domain; int code; char* message; };
typedef void (*GDBusSignalCallback)(GDBusConnection*, const char*, const char*, const char*, const char*, GVariant*, void*);

struct GLibApi
{
    GDBusConnection* (*bus_get_sync)(int, GCancellable*, GErrorS**);
    const char* (*connection_get_unique_name)(GDBusConnection*);
    unsigned (*signal_subscribe)(GDBusConnection*, const char*, const char*, const char*, const char*, const char*, int, GDBusSignalCallback, void*, void (*)(void*));
    void (*signal_unsubscribe)(GDBusConnection*, unsigned);
    GVariant* (*call_sync)(GDBusConnection*, const char*, const char*, const char*, const char*, GVariant*, const GVariantType*, int, int, GCancellable*, GErrorS**);
    GVariant* (*call_with_unix_fd_list_sync)(GDBusConnection*, const char*, const char*, const char*, const char*, GVariant*, const GVariantType*, int, int, GUnixFDList*, GUnixFDList**, GCancellable*, GErrorS**);
    int (*fd_list_get)(GUnixFDList*, int, GErrorS**);
    GVariant* (*variant_new)(const char*, ...);
    void (*variant_get)(GVariant*, const char*, ...);
    GVariant* (*variant_ref_sink)(GVariant*);
    void (*variant_unref)(GVariant*);
    GVariant* (*variant_lookup_value)(GVariant*, const char*, const GVariantType*);
    GVariant* (*variant_get_child_value)(GVariant*, size_t);
    size_t (*variant_n_children)(GVariant*);
    const char* (*variant_get_string)(GVariant*, size_t*);
    unsigned (*variant_get_uint32)(GVariant*);
    GVariant* (*variant_new_string)(const char*);
    GVariant* (*variant_new_uint32)(unsigned);
    GVariant* (*variant_new_boolean)(int);
    GVariantBuilder* (*builder_new)(const GVariantType*);
    void (*builder_add)(GVariantBuilder*, const char*, ...);
    GVariant* (*builder_end)(GVariantBuilder*);
    void (*builder_unref)(GVariantBuilder*);
    GMainContext* (*main_context_new)();
    void (*main_context_push_thread_default)(GMainContext*);
    void (*main_context_pop_thread_default)(GMainContext*);
    int (*main_context_iteration)(GMainContext*, int);
    void (*main_context_unref)(GMainContext*);
    void (*object_unref)(void*);
    void (*error_free)(GErrorS*);
    bool ok = false;
    std::string problem;
};

struct PwApi
{
    void (*init)(int*, char***);
    pw_thread_loop* (*thread_loop_new)(const char*, const spa_dict*);
    int (*thread_loop_start)(pw_thread_loop*);
    void (*thread_loop_stop)(pw_thread_loop*);
    void (*thread_loop_destroy)(pw_thread_loop*);
    void (*thread_loop_lock)(pw_thread_loop*);
    void (*thread_loop_unlock)(pw_thread_loop*);
    pw_loop* (*thread_loop_get_loop)(pw_thread_loop*);
    pw_context* (*context_new)(pw_loop*, pw_properties*, size_t);
    void (*context_destroy)(pw_context*);
    pw_core* (*context_connect_fd)(pw_context*, int, pw_properties*, size_t);
    pw_core* (*context_connect)(pw_context*, pw_properties*, size_t);
    int (*core_disconnect)(pw_core*);
    pw_stream* (*stream_new)(pw_core*, const char*, pw_properties*);
    void (*stream_add_listener)(pw_stream*, spa_hook*, const pw_stream_events*, void*);
    int (*stream_connect)(pw_stream*, enum spa_direction, uint32_t, enum pw_stream_flags, const spa_pod**, uint32_t);
    pw_buffer* (*stream_dequeue_buffer)(pw_stream*);
    int (*stream_queue_buffer)(pw_stream*, pw_buffer*);
    int (*stream_disconnect)(pw_stream*);
    void (*stream_destroy)(pw_stream*);
    int (*stream_update_params)(pw_stream*, const spa_pod**, uint32_t);
    pw_properties* (*properties_new)(const char*, ...);
    bool ok = false;
    std::string problem;
};

GLibApi s_G;
PwApi s_Pw;
std::once_flag s_LoadOnce;

template <typename T> bool Sym(void* lib, const char* name, T& out, std::string& missing)
{
    out = reinterpret_cast<T>(dlsym(lib, name));
    if (!out && missing.empty()) missing = name;
    return out != nullptr;
}

void LoadLibraries()
{
    void* gio = dlopen("libgio-2.0.so.0", RTLD_NOW | RTLD_GLOBAL);
    void* glib = dlopen("libglib-2.0.so.0", RTLD_NOW | RTLD_GLOBAL);
    void* gobj = dlopen("libgobject-2.0.so.0", RTLD_NOW | RTLD_GLOBAL);
    if (!gio || !glib || !gobj) s_G.problem = "GLib/GIO (libgio-2.0.so.0) isn't installed";
    else
    {
        std::string m;
        Sym(gio, "g_bus_get_sync", s_G.bus_get_sync, m);
        Sym(gio, "g_dbus_connection_get_unique_name", s_G.connection_get_unique_name, m);
        Sym(gio, "g_dbus_connection_signal_subscribe", s_G.signal_subscribe, m);
        Sym(gio, "g_dbus_connection_signal_unsubscribe", s_G.signal_unsubscribe, m);
        Sym(gio, "g_dbus_connection_call_sync", s_G.call_sync, m);
        Sym(gio, "g_dbus_connection_call_with_unix_fd_list_sync", s_G.call_with_unix_fd_list_sync, m);
        Sym(gio, "g_unix_fd_list_get", s_G.fd_list_get, m);
        Sym(glib, "g_variant_new", s_G.variant_new, m);
        Sym(glib, "g_variant_get", s_G.variant_get, m);
        Sym(glib, "g_variant_ref_sink", s_G.variant_ref_sink, m);
        Sym(glib, "g_variant_unref", s_G.variant_unref, m);
        Sym(glib, "g_variant_lookup_value", s_G.variant_lookup_value, m);
        Sym(glib, "g_variant_get_child_value", s_G.variant_get_child_value, m);
        Sym(glib, "g_variant_n_children", s_G.variant_n_children, m);
        Sym(glib, "g_variant_get_string", s_G.variant_get_string, m);
        Sym(glib, "g_variant_get_uint32", s_G.variant_get_uint32, m);
        Sym(glib, "g_variant_new_string", s_G.variant_new_string, m);
        Sym(glib, "g_variant_new_uint32", s_G.variant_new_uint32, m);
        Sym(glib, "g_variant_new_boolean", s_G.variant_new_boolean, m);
        Sym(glib, "g_variant_builder_new", s_G.builder_new, m);
        Sym(glib, "g_variant_builder_add", s_G.builder_add, m);
        Sym(glib, "g_variant_builder_end", s_G.builder_end, m);
        Sym(glib, "g_variant_builder_unref", s_G.builder_unref, m);
        Sym(glib, "g_main_context_new", s_G.main_context_new, m);
        Sym(glib, "g_main_context_push_thread_default", s_G.main_context_push_thread_default, m);
        Sym(glib, "g_main_context_pop_thread_default", s_G.main_context_pop_thread_default, m);
        Sym(glib, "g_main_context_iteration", s_G.main_context_iteration, m);
        Sym(glib, "g_main_context_unref", s_G.main_context_unref, m);
        Sym(gobj, "g_object_unref", s_G.object_unref, m);
        Sym(glib, "g_error_free", s_G.error_free, m);
        s_G.ok = m.empty();
        if (!s_G.ok) s_G.problem = "GLib is missing " + m;
    }

    void* pw = dlopen("libpipewire-0.3.so.0", RTLD_NOW | RTLD_GLOBAL);
    if (!pw) s_Pw.problem = "PipeWire (libpipewire-0.3.so.0) isn't installed";
    else
    {
        std::string m;
        Sym(pw, "pw_init", s_Pw.init, m);
        Sym(pw, "pw_thread_loop_new", s_Pw.thread_loop_new, m);
        Sym(pw, "pw_thread_loop_start", s_Pw.thread_loop_start, m);
        Sym(pw, "pw_thread_loop_stop", s_Pw.thread_loop_stop, m);
        Sym(pw, "pw_thread_loop_destroy", s_Pw.thread_loop_destroy, m);
        Sym(pw, "pw_thread_loop_lock", s_Pw.thread_loop_lock, m);
        Sym(pw, "pw_thread_loop_unlock", s_Pw.thread_loop_unlock, m);
        Sym(pw, "pw_thread_loop_get_loop", s_Pw.thread_loop_get_loop, m);
        Sym(pw, "pw_context_new", s_Pw.context_new, m);
        Sym(pw, "pw_context_destroy", s_Pw.context_destroy, m);
        Sym(pw, "pw_context_connect_fd", s_Pw.context_connect_fd, m);
        Sym(pw, "pw_context_connect", s_Pw.context_connect, m);
        Sym(pw, "pw_core_disconnect", s_Pw.core_disconnect, m);
        Sym(pw, "pw_stream_new", s_Pw.stream_new, m);
        Sym(pw, "pw_stream_add_listener", s_Pw.stream_add_listener, m);
        Sym(pw, "pw_stream_connect", s_Pw.stream_connect, m);
        Sym(pw, "pw_stream_dequeue_buffer", s_Pw.stream_dequeue_buffer, m);
        Sym(pw, "pw_stream_queue_buffer", s_Pw.stream_queue_buffer, m);
        Sym(pw, "pw_stream_disconnect", s_Pw.stream_disconnect, m);
        Sym(pw, "pw_stream_destroy", s_Pw.stream_destroy, m);
        Sym(pw, "pw_stream_update_params", s_Pw.stream_update_params, m);
        Sym(pw, "pw_properties_new", s_Pw.properties_new, m);
        s_Pw.ok = m.empty();
        if (!s_Pw.ok) s_Pw.problem = "PipeWire is missing " + m;
        else s_Pw.init(nullptr, nullptr);
    }
}

#define VT(s) reinterpret_cast<const GVariantType*>(s)
const char* const kPortalBus = "org.freedesktop.portal.Desktop";
const char* const kPortalPath = "/org/freedesktop/portal/desktop";
const char* const kScreenCast = "org.freedesktop.portal.ScreenCast";

// One portal request: subscribe to its Response signal, make the call, wait for the answer.
struct PortalCall
{
    Capture& cap;
    GDBusConnection* conn;
    GMainContext* ctx;
    std::string sender; // unique name, ':' dropped and '.' -> '_'
    int counter = 0;

    bool done = false;
    unsigned response = 2;
    GVariant* results = nullptr;

    static void OnResponse(GDBusConnection*, const char*, const char*, const char*, const char*, GVariant* params, void* user)
    {
        auto* self = static_cast<PortalCall*>(user);
        GVariant* res = nullptr;
        s_G.variant_get(params, "(u@a{sv})", &self->response, &res);
        self->results = res;
        self->done = true;
    }

    // Calls method with (prefix args..., options) and waits; returns the results dict or null (message set).
    GVariant* Request(const char* method, GVariant* args, const std::string& token, const char* what)
    {
        std::string path = std::string(kPortalPath) + "/request/" + sender + "/" + token;
        done = false;
        results = nullptr;
        unsigned sub = s_G.signal_subscribe(conn, kPortalBus, "org.freedesktop.portal.Request", "Response", path.c_str(),
                                            nullptr, 0, &PortalCall::OnResponse, this, nullptr);
        GErrorS* err = nullptr;
        GVariant* reply = s_G.call_sync(conn, kPortalBus, kPortalPath, kScreenCast, method, args, VT("(o)"), 0, -1, nullptr, &err);
        if (!reply)
        {
            s_G.signal_unsubscribe(conn, sub);
            cap.Fail((std::string("The screen-sharing portal refused ") + what + ": " + (err && err->message ? err->message : "unknown error")).c_str());
            if (err) s_G.error_free(err);
            return nullptr;
        }
        s_G.variant_unref(reply);
        while (!done && !cap.stop) s_G.main_context_iteration(ctx, 0) ? void() : std::this_thread::sleep_for(std::chrono::milliseconds(15));
        s_G.signal_unsubscribe(conn, sub);
        if (!done) { cap.state = Ended; return nullptr; }
        if (response != 0)
        {
            if (results) s_G.variant_unref(results);
            if (response == 1) { cap.SetMessage("Screen sharing was cancelled"); cap.state = Ended; }
            else cap.Fail((std::string("The screen-sharing portal couldn't ") + what).c_str());
            return nullptr;
        }
        return results;
    }

    std::string Token() { return "vreditor" + std::to_string(cap.id) + "_" + std::to_string(++counter); }
};

struct PwStream
{
    Capture* cap = nullptr;
    pw_thread_loop* loop = nullptr;
    pw_context* context = nullptr;
    pw_core* core = nullptr;
    pw_stream* stream = nullptr;
    spa_hook listener{};
    spa_video_info_raw format{};
    bool haveFormat = false;
};

void OnParamChanged(void* data, uint32_t id, const spa_pod* param)
{
    auto* s = static_cast<PwStream*>(data);
    if (!param || id != SPA_PARAM_Format) return;
    uint32_t mediaType, mediaSubtype;
    if (spa_format_parse(param, &mediaType, &mediaSubtype) < 0 || mediaType != SPA_MEDIA_TYPE_video || mediaSubtype != SPA_MEDIA_SUBTYPE_raw) return;
    if (spa_format_video_raw_parse(param, &s->format) < 0) return;
    s->haveFormat = true;

    // Plain memory buffers only (no DMA-BUF): we read pixels on the CPU.
    uint8_t buf[1024];
    spa_pod_builder b = SPA_POD_BUILDER_INIT(buf, sizeof(buf));
    const spa_pod* params[1];
    params[0] = static_cast<const spa_pod*>(spa_pod_builder_add_object(&b,
        SPA_TYPE_OBJECT_ParamBuffers, SPA_PARAM_Buffers,
        SPA_PARAM_BUFFERS_dataType, SPA_POD_CHOICE_FLAGS_Int((1 << SPA_DATA_MemPtr) | (1 << SPA_DATA_MemFd))));
    s_Pw.stream_update_params(s->stream, params, 1);
}

void OnProcess(void* data)
{
    auto* s = static_cast<PwStream*>(data);
    pw_buffer* newest = nullptr;
    // Drop everything but the newest buffer.
    while (pw_buffer* b = s_Pw.stream_dequeue_buffer(s->stream))
    {
        if (newest) s_Pw.stream_queue_buffer(s->stream, newest);
        newest = b;
    }
    if (!newest) return;
    spa_buffer* sb = newest->buffer;
    if (s->haveFormat && sb->n_datas > 0 && sb->datas[0].data && sb->datas[0].chunk->size > 0)
    {
        const spa_data& d = sb->datas[0];
        int w = int(s->format.size.width), h = int(s->format.size.height);
        int stride = d.chunk->stride > 0 ? d.chunk->stride : w * 4;
        const uint8_t* px = static_cast<const uint8_t*>(d.data) + d.chunk->offset;
        uint32_t f = s->format.format;
        bool swap = f == SPA_VIDEO_FORMAT_RGBx || f == SPA_VIDEO_FORMAT_RGBA;
        bool opaque = f == SPA_VIDEO_FORMAT_RGBx || f == SPA_VIDEO_FORMAT_BGRx;
        if (size_t(stride) * size_t(h) <= d.maxsize && w > 0 && h > 0)
        {
            s->cap->Store(px, w, h, stride, swap, opaque);
            s->cap->state = Streaming;
        }
    }
    s_Pw.stream_queue_buffer(s->stream, newest);
}

void OnStateChanged(void* data, enum pw_stream_state, enum pw_stream_state state, const char* error)
{
    auto* s = static_cast<PwStream*>(data);
    if (state == PW_STREAM_STATE_ERROR) s->cap->Fail(error ? error : "The screen stream failed");
    else if (state == PW_STREAM_STATE_UNCONNECTED && s->cap->state == Streaming) { s->cap->SetMessage("The shared screen or window went away"); s->cap->state = Ended; }
}

const pw_stream_events kStreamEvents = [] {
    pw_stream_events e{};
    e.version = PW_VERSION_STREAM_EVENTS;
    e.state_changed = OnStateChanged;
    e.param_changed = OnParamChanged;
    e.process = OnProcess;
    return e;
}();

// fd: from the portal; or -1 to connect to the user's PipeWire directly and find the node by name
// (target, a test hook: "pwtarget:<node name>").
bool StartStream(Capture& cap, PwStream& s, int fd, uint32_t node, const char* target = nullptr)
{
    s.cap = &cap;
    s.loop = s_Pw.thread_loop_new("vreditor-capture", nullptr);
    if (!s.loop) { cap.Fail("PipeWire: couldn't create a thread loop"); return false; }
    s.context = s_Pw.context_new(s_Pw.thread_loop_get_loop(s.loop), nullptr, 0);
    if (!s.context) { cap.Fail("PipeWire: couldn't create a context"); return false; }
    if (s_Pw.thread_loop_start(s.loop) < 0) { cap.Fail("PipeWire: couldn't start its thread"); return false; }

    s_Pw.thread_loop_lock(s.loop);
    s.core = fd >= 0 ? s_Pw.context_connect_fd(s.context, fd, nullptr, 0) : s_Pw.context_connect(s.context, nullptr, 0);
    if (!s.core) { s_Pw.thread_loop_unlock(s.loop); cap.Fail("PipeWire: couldn't connect to the shared screen"); return false; }
    s.stream = s_Pw.stream_new(s.core, "VR Editor screen", target
        ? s_Pw.properties_new(PW_KEY_MEDIA_TYPE, "Video", PW_KEY_MEDIA_CATEGORY, "Capture", PW_KEY_MEDIA_ROLE, "Screen", PW_KEY_TARGET_OBJECT, target, nullptr)
        : s_Pw.properties_new(PW_KEY_MEDIA_TYPE, "Video", PW_KEY_MEDIA_CATEGORY, "Capture", PW_KEY_MEDIA_ROLE, "Screen", nullptr));
    s_Pw.stream_add_listener(s.stream, &s.listener, &kStreamEvents, &s);

    uint8_t buf[1024];
    spa_pod_builder b = SPA_POD_BUILDER_INIT(buf, sizeof(buf));
    spa_rectangle defSize = SPA_RECTANGLE(1920, 1080), minSize = SPA_RECTANGLE(1, 1), maxSize = SPA_RECTANGLE(8192, 8192);
    spa_fraction defRate = SPA_FRACTION(30, 1), minRate = SPA_FRACTION(0, 1), maxRate = SPA_FRACTION(60, 1);
    const spa_pod* params[1];
    params[0] = static_cast<const spa_pod*>(spa_pod_builder_add_object(&b,
        SPA_TYPE_OBJECT_Format, SPA_PARAM_EnumFormat,
        SPA_FORMAT_mediaType, SPA_POD_Id(SPA_MEDIA_TYPE_video),
        SPA_FORMAT_mediaSubtype, SPA_POD_Id(SPA_MEDIA_SUBTYPE_raw),
        SPA_FORMAT_VIDEO_format, SPA_POD_CHOICE_ENUM_Id(5, SPA_VIDEO_FORMAT_BGRx, SPA_VIDEO_FORMAT_BGRx, SPA_VIDEO_FORMAT_BGRA, SPA_VIDEO_FORMAT_RGBx, SPA_VIDEO_FORMAT_RGBA),
        SPA_FORMAT_VIDEO_size, SPA_POD_CHOICE_RANGE_Rectangle(&defSize, &minSize, &maxSize),
        SPA_FORMAT_VIDEO_framerate, SPA_POD_CHOICE_RANGE_Fraction(&defRate, &minRate, &maxRate)));
    int r = s_Pw.stream_connect(s.stream, SPA_DIRECTION_INPUT, node,
        static_cast<pw_stream_flags>(PW_STREAM_FLAG_AUTOCONNECT | PW_STREAM_FLAG_MAP_BUFFERS), params, 1);
    s_Pw.thread_loop_unlock(s.loop);
    if (r < 0) { cap.Fail("PipeWire: couldn't connect to the shared screen's stream"); return false; }
    return true;
}

void StopStream(PwStream& s)
{
    if (s.loop) s_Pw.thread_loop_stop(s.loop);
    if (s.stream) { s_Pw.stream_disconnect(s.stream); s_Pw.stream_destroy(s.stream); }
    if (s.core) s_Pw.core_disconnect(s.core);
    if (s.context) s_Pw.context_destroy(s.context);
    if (s.loop) s_Pw.thread_loop_destroy(s.loop);
    s = PwStream{};
}

GVariant* Options(std::initializer_list<std::pair<const char*, GVariant*>> entries)
{
    GVariantBuilder* b = s_G.builder_new(VT("a{sv}"));
    for (auto& e : entries) s_G.builder_add(b, "{sv}", e.first, e.second);
    GVariant* v = s_G.builder_end(b);
    s_G.builder_unref(b);
    return v;
}

void RunLinux(std::shared_ptr<Capture> capPtr)
{
    Capture& cap = *capPtr;
    std::call_once(s_LoadOnce, LoadLibraries);
    if (!s_G.ok) { cap.Fail(s_G.problem.c_str()); return; }
    if (!s_Pw.ok) { cap.Fail(s_Pw.problem.c_str()); return; }

    if (cap.source.rfind("pwtarget:", 0) == 0)
    {
        PwStream direct;
        if (StartStream(cap, direct, -1, PW_ID_ANY, cap.source.c_str() + 9))
        {
            { std::lock_guard<std::mutex> l(cap.mutex); cap.title = "Test stream"; }
            while (!cap.stop && cap.state != Failed && cap.state != Ended) std::this_thread::sleep_for(std::chrono::milliseconds(50));
        }
        StopStream(direct);
        return;
    }

    GMainContext* ctx = s_G.main_context_new();
    s_G.main_context_push_thread_default(ctx);
    GErrorS* err = nullptr;
    GDBusConnection* conn = s_G.bus_get_sync(2 /* G_BUS_TYPE_SESSION */, nullptr, &err);
    std::string session;
    PwStream stream;
    int fd = -1;

    auto finish = [&] {
        if (stream.loop) StopStream(stream);
        if (fd >= 0) close(fd);
        if (conn && !session.empty())
        {
            GVariant* r = s_G.call_sync(conn, kPortalBus, session.c_str(), "org.freedesktop.portal.Session", "Close", nullptr, nullptr, 0, 1000, nullptr, nullptr);
            if (r) s_G.variant_unref(r);
        }
        if (conn) s_G.object_unref(conn);
        s_G.main_context_pop_thread_default(ctx);
        s_G.main_context_unref(ctx);
    };

    if (!conn)
    {
        cap.Fail((std::string("No desktop session bus: ") + (err && err->message ? err->message : "unknown")).c_str());
        if (err) s_G.error_free(err);
        finish();
        return;
    }

    PortalCall call{cap, conn, ctx, {}};
    for (const char* p = s_G.connection_get_unique_name(conn) + 1; *p; p++) call.sender += *p == '.' ? '_' : *p;

    // 1. CreateSession
    std::string t = call.Token();
    GVariant* res = call.Request("CreateSession",
        s_G.variant_new("(@a{sv})", Options({{"handle_token", s_G.variant_new_string(t.c_str())},
                                             {"session_handle_token", s_G.variant_new_string(("vreditor_s" + std::to_string(cap.id)).c_str())}})),
        t, "to start a session");
    if (!res) { finish(); return; }
    if (GVariant* v = s_G.variant_lookup_value(res, "session_handle", VT("s"))) { session = s_G.variant_get_string(v, nullptr); s_G.variant_unref(v); }
    s_G.variant_unref(res);
    if (session.empty()) { cap.Fail("The screen-sharing portal didn't create a session"); finish(); return; }

    // 2. SelectSources: one monitor or window, cursor drawn in, remembered until revoked.
    t = call.Token();
    std::string restore = cap.source.rfind("token:", 0) == 0 ? cap.source.substr(6) : "";
    unsigned cursorModes = 1;
    {
        GVariant* prop = s_G.call_sync(conn, kPortalBus, kPortalPath, "org.freedesktop.DBus.Properties", "Get",
                                       s_G.variant_new("(ss)", kScreenCast, "AvailableCursorModes"), VT("(v)"), 0, 2000, nullptr, nullptr);
        if (prop)
        {
            GVariant* inner = nullptr;
            s_G.variant_get(prop, "(v)", &inner);
            if (inner) { cursorModes = s_G.variant_get_uint32(inner); s_G.variant_unref(inner); }
            s_G.variant_unref(prop);
        }
    }
    unsigned cursor = (cursorModes & 2) ? 2 : 1; // embedded, else hidden
    GVariant* opts = restore.empty()
        ? Options({{"handle_token", s_G.variant_new_string(t.c_str())}, {"types", s_G.variant_new_uint32(1 | 2)},
                   {"multiple", s_G.variant_new_boolean(0)}, {"cursor_mode", s_G.variant_new_uint32(cursor)},
                   {"persist_mode", s_G.variant_new_uint32(2)}})
        : Options({{"handle_token", s_G.variant_new_string(t.c_str())}, {"types", s_G.variant_new_uint32(1 | 2)},
                   {"multiple", s_G.variant_new_boolean(0)}, {"cursor_mode", s_G.variant_new_uint32(cursor)},
                   {"persist_mode", s_G.variant_new_uint32(2)}, {"restore_token", s_G.variant_new_string(restore.c_str())}});
    res = call.Request("SelectSources", s_G.variant_new("(o@a{sv})", session.c_str(), opts), t, "to choose sources");
    if (!res) { finish(); return; }
    s_G.variant_unref(res);

    // 3. Start: the desktop shows its picker here (unless the restore token was accepted).
    t = call.Token();
    res = call.Request("Start", s_G.variant_new("(os@a{sv})", session.c_str(), "",
                                                Options({{"handle_token", s_G.variant_new_string(t.c_str())}})), t, "to start sharing");
    if (!res) { finish(); return; }
    uint32_t node = 0;
    int srcType = 0, sw = 0, sh = 0;
    if (GVariant* v = s_G.variant_lookup_value(res, "restore_token", VT("s")))
    {
        std::lock_guard<std::mutex> l(cap.mutex);
        cap.token = s_G.variant_get_string(v, nullptr);
        s_G.variant_unref(v);
    }
    if (GVariant* streams = s_G.variant_lookup_value(res, "streams", VT("a(ua{sv})")))
    {
        if (s_G.variant_n_children(streams) > 0)
        {
            GVariant* first = s_G.variant_get_child_value(streams, 0);
            GVariant* props = nullptr;
            s_G.variant_get(first, "(u@a{sv})", &node, &props);
            if (props)
            {
                if (GVariant* st = s_G.variant_lookup_value(props, "source_type", VT("u"))) { srcType = int(s_G.variant_get_uint32(st)); s_G.variant_unref(st); }
                if (GVariant* sz = s_G.variant_lookup_value(props, "size", VT("(ii)"))) { s_G.variant_get(sz, "(ii)", &sw, &sh); s_G.variant_unref(sz); }
                s_G.variant_unref(props);
            }
            s_G.variant_unref(first);
        }
        s_G.variant_unref(streams);
    }
    s_G.variant_unref(res);
    if (node == 0) { cap.Fail("Nothing was shared"); finish(); return; }
    {
        std::lock_guard<std::mutex> l(cap.mutex);
        cap.title = srcType == 2 ? "Window" : "Screen";
        if (sw > 0 && sh > 0) cap.title += " " + std::to_string(sw) + "x" + std::to_string(sh);
    }

    // 4. OpenPipeWireRemote: the fd PipeWire connects through.
    GUnixFDList* fds = nullptr;
    err = nullptr;
    GVariant* reply = s_G.call_with_unix_fd_list_sync(conn, kPortalBus, kPortalPath, kScreenCast, "OpenPipeWireRemote",
        s_G.variant_new("(o@a{sv})", session.c_str(), Options({})), VT("(h)"), 0, -1, nullptr, &fds, nullptr, &err);
    if (!reply || !fds)
    {
        cap.Fail((std::string("Couldn't open the shared screen: ") + (err && err->message ? err->message : "no stream")).c_str());
        if (err) s_G.error_free(err);
        if (reply) s_G.variant_unref(reply);
        finish();
        return;
    }
    int handle = 0;
    s_G.variant_get(reply, "(h)", &handle);
    s_G.variant_unref(reply);
    fd = s_G.fd_list_get(fds, handle, nullptr);
    s_G.object_unref(fds);
    if (fd < 0) { cap.Fail("Couldn't open the shared screen's stream"); finish(); return; }

    if (!StartStream(cap, stream, fd, node)) { finish(); return; }
    fd = -1; // PipeWire owns it now

    // Keep the portal session (and its D-Bus connection) alive until stopped; notice if it's closed.
    bool closed = false;
    unsigned sub = s_G.signal_subscribe(conn, kPortalBus, "org.freedesktop.portal.Session", "Closed", session.c_str(), nullptr, 0,
        [](GDBusConnection*, const char*, const char*, const char*, const char*, GVariant*, void* user) { *static_cast<bool*>(user) = true; },
        &closed, nullptr);
    while (!cap.stop && !closed && cap.state != Failed && cap.state != Ended)
    {
        if (!s_G.main_context_iteration(ctx, 0)) std::this_thread::sleep_for(std::chrono::milliseconds(50));
    }
    s_G.signal_unsubscribe(conn, sub);
    if (closed) { cap.SetMessage("Screen sharing was stopped from the desktop"); cap.state = Ended; session.clear(); }
    finish();
}

#else
// ---------------------------------------------------------------- Windows: GDI

struct GdiTarget { bool monitor; RECT rect; HWND hwnd; };

BOOL CALLBACK CollectMonitor(HMONITOR m, HDC, LPRECT, LPARAM p)
{
    MONITORINFOEXW info{};
    info.cbSize = sizeof(info);
    if (GetMonitorInfoW(m, &info)) reinterpret_cast<std::vector<MONITORINFOEXW>*>(p)->push_back(info);
    return TRUE;
}

std::vector<MONITORINFOEXW> Monitors()
{
    std::vector<MONITORINFOEXW> list;
    EnumDisplayMonitors(nullptr, nullptr, CollectMonitor, reinterpret_cast<LPARAM>(&list));
    return list;
}

std::string Utf8(const wchar_t* w)
{
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr);
    std::string s(n > 0 ? n - 1 : 0, '\0');
    if (n > 1) WideCharToMultiByte(CP_UTF8, 0, w, -1, &s[0], n, nullptr, nullptr);
    return s;
}

bool Shareable(HWND w)
{
    if (!IsWindowVisible(w) || GetWindow(w, GW_OWNER) || IsIconic(w)) return false;
    if (GetWindowLongW(w, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) return false;
    if (GetWindowTextLengthW(w) == 0) return false;
    int cloaked = 0;
    if (SUCCEEDED(DwmGetWindowAttribute(w, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked) return false;
    RECT r;
    return GetClientRect(w, &r) && r.right - r.left >= 64 && r.bottom - r.top >= 64;
}

void RunWindows(std::shared_ptr<Capture> capPtr)
{
    Capture& cap = *capPtr;
    GdiTarget target{};
    if (cap.source.rfind("monitor:", 0) == 0)
    {
        auto list = Monitors();
        size_t i = size_t(atoi(cap.source.c_str() + 8));
        if (i >= list.size()) { cap.Fail("That display isn't connected any more"); return; }
        target.monitor = true;
        target.rect = list[i].rcMonitor;
        std::lock_guard<std::mutex> l(cap.mutex);
        cap.title = "Display " + std::to_string(i + 1);
    }
    else if (cap.source.rfind("window:", 0) == 0)
    {
        target.hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(strtoull(cap.source.c_str() + 7, nullptr, 10)));
        if (!IsWindow(target.hwnd)) { cap.Fail("That window was closed"); return; }
        wchar_t title[256];
        GetWindowTextW(target.hwnd, title, 256);
        std::lock_guard<std::mutex> l(cap.mutex);
        cap.title = Utf8(title);
    }
    else { cap.Fail("Unknown screen source"); return; }

    HDC screen = GetDC(nullptr);
    HDC mem = CreateCompatibleDC(screen);
    HBITMAP bmp = nullptr;
    void* bits = nullptr;
    int bw = 0, bh = 0;
    auto next = std::chrono::steady_clock::now();
    while (!cap.stop)
    {
        int w, h;
        if (target.monitor) { w = target.rect.right - target.rect.left; h = target.rect.bottom - target.rect.top; }
        else
        {
            if (!IsWindow(target.hwnd)) { cap.SetMessage("The window was closed"); cap.state = Ended; break; }
            RECT r;
            GetClientRect(target.hwnd, &r);
            w = r.right - r.left;
            h = r.bottom - r.top;
        }
        if (w > 0 && h > 0)
        {
            if (w != bw || h != bh)
            {
                if (bmp) DeleteObject(bmp);
                BITMAPINFO bi{};
                bi.bmiHeader.biSize = sizeof(bi.bmiHeader);
                bi.bmiHeader.biWidth = w;
                bi.bmiHeader.biHeight = -h; // top-down
                bi.bmiHeader.biPlanes = 1;
                bi.bmiHeader.biBitCount = 32;
                bi.bmiHeader.biCompression = BI_RGB;
                bmp = CreateDIBSection(screen, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
                SelectObject(mem, bmp);
                bw = w;
                bh = h;
            }
            bool ok = target.monitor
                ? BitBlt(mem, 0, 0, w, h, screen, target.rect.left, target.rect.top, SRCCOPY)
                : PrintWindow(target.hwnd, mem, 3 /* PW_CLIENTONLY | PW_RENDERFULLCONTENT */);
            if (ok && bits)
            {
                GdiFlush();
                cap.Store(static_cast<const uint8_t*>(bits), w, h, w * 4, false, true);
                cap.state = Streaming;
            }
        }
        next += std::chrono::milliseconds(33);
        auto now = std::chrono::steady_clock::now();
        if (next < now) next = now;
        std::this_thread::sleep_until(next);
    }
    if (bmp) DeleteObject(bmp);
    DeleteDC(mem);
    ReleaseDC(nullptr, screen);
}

BOOL CALLBACK CollectWindow(HWND w, LPARAM p)
{
    if (Shareable(w)) reinterpret_cast<std::vector<HWND>*>(p)->push_back(w);
    return TRUE;
}
#endif

} // namespace

// Lines of "id<TAB>title" for sources the VR side can offer itself (Windows). Empty on Linux, where the
// desktop's own picker is used. Returns the full length needed.
VRE_EXPORT int VRE_CaptureListSources(char* buf, int len)
{
    std::string out;
#ifdef _WIN32
    auto monitors = Monitors();
    for (size_t i = 0; i < monitors.size(); i++)
    {
        const RECT& r = monitors[i].rcMonitor;
        out += "monitor:" + std::to_string(i) + "\tDisplay " + std::to_string(i + 1) + " (" +
               std::to_string(r.right - r.left) + "x" + std::to_string(r.bottom - r.top) +
               ((monitors[i].dwFlags & MONITORINFOF_PRIMARY) ? ", main" : "") + ")\n";
    }
    std::vector<HWND> windows;
    EnumWindows(CollectWindow, reinterpret_cast<LPARAM>(&windows));
    DWORD self = GetCurrentProcessId();
    for (HWND w : windows)
    {
        DWORD pid = 0;
        GetWindowThreadProcessId(w, &pid);
        if (pid == self) continue; // Unity itself
        wchar_t title[256];
        GetWindowTextW(w, title, 256);
        std::string t = Utf8(title);
        for (char& c : t) if (c == '\t' || c == '\n') c = ' ';
        out += "window:" + std::to_string(reinterpret_cast<uintptr_t>(w)) + "\t" + t + "\n";
    }
#endif
    return CopyString(out, buf, len);
}

// source: Linux "" (ask with the desktop's picker) or "token:<restore token>"; Windows "monitor:N" or "window:HWND".
VRE_EXPORT int VRE_CaptureStart(const char* source)
{
    auto cap = std::make_shared<Capture>();
    cap->source = source ? source : "";
    {
        std::lock_guard<std::mutex> l(s_CapturesMutex);
        cap->id = s_NextId++;
        s_Captures[cap->id] = cap;
    }
#ifdef _WIN32
    cap->thread = std::thread(RunWindows, cap);
#else
    cap->thread = std::thread(RunLinux, cap);
#endif
    return cap->id;
}

// State (0 waiting for the user, 1 streaming, 2 ended, 3 failed, -1 unknown id) and the newest frame's size/serial.
VRE_EXPORT int VRE_CaptureInfo(int id, int* width, int* height, unsigned long long* serial)
{
    auto cap = Find(id);
    if (!cap) return -1;
    std::lock_guard<std::mutex> l(cap->mutex);
    if (width) *width = cap->width;
    if (height) *height = cap->height;
    if (serial) *serial = cap->serial;
    return cap->state.load();
}

// Copies the newest frame (BGRA) into dst, which holds width*height*4 bytes. flipRows: bottom row first
// (Unity's texture order). Returns the serial copied, or 0 if nothing fit.
VRE_EXPORT unsigned long long VRE_CaptureCopyFrame(int id, void* dst, int dstBytes, int width, int height, int flipRows)
{
    auto cap = Find(id);
    if (!cap || !dst) return 0;
    std::lock_guard<std::mutex> l(cap->mutex);
    if (cap->width != width || cap->height != height || size_t(dstBytes) < cap->frame.size() || cap->frame.empty()) return 0;
    size_t row = size_t(width) * 4;
    auto* d = static_cast<uint8_t*>(dst);
    if (!flipRows) memcpy(d, cap->frame.data(), cap->frame.size());
    else
        for (int y = 0; y < height; y++)
            memcpy(d + row * size_t(height - 1 - y), cap->frame.data() + row * size_t(y), row);
    return cap->serial;
}

// what: 0 message, 1 restore token, 2 title. Returns the full length.
VRE_EXPORT int VRE_CaptureText(int id, int what, char* buf, int len)
{
    auto cap = Find(id);
    if (!cap) return CopyString("", buf, len);
    std::lock_guard<std::mutex> l(cap->mutex);
    return CopyString(what == 1 ? cap->token : what == 2 ? cap->title : cap->message, buf, len);
}

VRE_EXPORT void VRE_CaptureStop(int id)
{
    std::shared_ptr<Capture> cap;
    {
        std::lock_guard<std::mutex> l(s_CapturesMutex);
        auto it = s_Captures.find(id);
        if (it == s_Captures.end()) return;
        cap = it->second;
        s_Captures.erase(it);
    }
    cap->stop = true;
    // The thread may be waiting on the desktop's picker: let it finish on its own.
    if (cap->thread.joinable()) cap->thread.detach();
}
