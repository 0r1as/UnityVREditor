// libvreditor: native half of the VR Editor.
//
// Responsibilities (kept deliberately small; logic lives in C#):
//  1. Vulkan only: at startup (preloaded plugin), hook Unity's Vulkan instance/device creation
//     and add the extensions SteamVR's compositor needs.
//  2. On the render thread, hand the two eye RenderTextures to IVRCompositor::Submit with the
//     texture type of whatever graphics API Unity runs on (Vulkan: transition to TRANSFER_SRC
//     first; OpenGL: the texture name as is).
//
// OpenVR itself is initialised/shut down from C# (openvr_api.cs). Both sides load the
// same libopenvr_api.so, so VR_GetGenericInterface here sees C#'s VR_Init.

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3d12.h>
#endif

#include <vulkan/vulkan.h>

#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsVulkan.h"
#include "IUnityLog.h"
#ifdef _WIN32
#include "IUnityGraphicsD3D11.h"
#include "IUnityGraphicsD3D12.h"
#endif

#include "openvr.h"

#include <atomic>
#include <condition_variable>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#ifndef _WIN32
#include <dlfcn.h>
#include <dirent.h>
#include <fcntl.h>
#include <unistd.h>
#endif

#ifdef _WIN32
#define VRE_EXPORT extern "C" __declspec(dllexport)
#else
#define VRE_EXPORT extern "C" __attribute__((visibility("default")))
#endif

// ---------------------------------------------------------------------------
// Logging
// ---------------------------------------------------------------------------
static IUnityInterfaces*        s_Interfaces = nullptr;
static IUnityLog*               s_Log        = nullptr;
static IUnityGraphics*          s_Graphics   = nullptr;
static IUnityGraphicsVulkanV2*  s_VulkanV2   = nullptr;
static IUnityGraphicsVulkan*    s_VulkanV1   = nullptr;

enum class Lvl { Info, Warn, Error };

static void Logf(Lvl lvl, const char* fmt, ...) __attribute__((format(printf, 2, 3)));
static void Logf(Lvl lvl, const char* fmt, ...)
{
    char body[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(body, sizeof(body), fmt, ap);
    va_end(ap);

    char msg[1100];
    snprintf(msg, sizeof(msg), "[VREditor] %s", body);

    if (s_Log)
    {
        UnityLogType t = lvl == Lvl::Error ? kUnityLogTypeError
                       : lvl == Lvl::Warn  ? kUnityLogTypeWarning
                                           : kUnityLogTypeLog;
        s_Log->Log(t, msg, __FILE__, __LINE__);
    }
    else
    {
        fprintf(stderr, "%s\n", msg);
        fflush(stderr);
    }
}

// ---------------------------------------------------------------------------
// Vulkan interception: add the extensions OpenVR needs
// ---------------------------------------------------------------------------
static PFN_vkGetInstanceProcAddr s_RealGIPA     = nullptr;
static VkInstance                s_HookInstance = VK_NULL_HANDLE;
static bool                      s_InterceptRegistered = false;
static bool                      s_InterceptCalled     = false;

static const char* const kFallbackInstanceExts[] = {
    "VK_KHR_get_physical_device_properties2",
    "VK_KHR_external_memory_capabilities",
    "VK_KHR_external_semaphore_capabilities",
};
static const char* const kFallbackDeviceExts[] = {
    "VK_KHR_external_memory",
    "VK_KHR_external_semaphore",
#ifdef _WIN32
    "VK_KHR_external_memory_win32",
    "VK_KHR_external_semaphore_win32",
    "VK_KHR_win32_keyed_mutex",
#else
    "VK_KHR_external_memory_fd",
    "VK_KHR_external_semaphore_fd",
#endif
    "VK_KHR_dedicated_allocation",
    "VK_KHR_get_memory_requirements2",
};

static std::vector<std::string> SplitSpaces(const char* s)
{
    std::vector<std::string> out;
    std::string cur;
    for (; s && *s; ++s)
    {
        if (*s == ' ') { if (!cur.empty()) out.push_back(cur); cur.clear(); }
        else cur += *s;
    }
    if (!cur.empty()) out.push_back(cur);
    return out;
}

// Ask SteamVR for its required extensions. Uses a short-lived Background session so we
// never launch SteamVR from Unity startup; if SteamVR isn't running this fails fast and the
// caller uses the fallback list. physicalDevice == null -> instance extensions.
static bool QueryOpenVRExtensions(VkPhysicalDevice physicalDevice, std::vector<std::string>& out)
{
    if (!vr::VR_IsRuntimeInstalled())
    {
        Logf(Lvl::Warn, "OpenVR runtime not installed; using fallback Vulkan extension list");
        return false;
    }
    vr::EVRInitError err = vr::VRInitError_None;
    vr::VR_Init(&err, vr::VRApplication_Background);
    if (err != vr::VRInitError_None)
    {
        Logf(Lvl::Info, "OpenVR not available during Vulkan init (%s); using fallback %s extension list",
             vr::VR_GetVRInitErrorAsEnglishDescription(err), physicalDevice ? "device" : "instance");
        return false;
    }

    bool ok = false;
    vr::IVRCompositor* comp = (vr::IVRCompositor*)vr::VR_GetGenericInterface(vr::IVRCompositor_Version, &err);
    if (comp && err == vr::VRInitError_None)
    {
        char buf[4096] = {};
        uint32_t n = physicalDevice
            ? comp->GetVulkanDeviceExtensionsRequired((VkPhysicalDevice_T*)physicalDevice, buf, sizeof(buf))
            : comp->GetVulkanInstanceExtensionsRequired(buf, sizeof(buf));
        if (n > 0 && n <= sizeof(buf))
        {
            out = SplitSpaces(buf);
            ok = true;
        }
        else
        {
            Logf(Lvl::Warn, "IVRCompositor returned no %s extension list (size %u); using fallback",
                 physicalDevice ? "device" : "instance", n);
        }
    }
    else
    {
        Logf(Lvl::Warn, "IVRCompositor unavailable during Vulkan init (%s); using fallback",
             vr::VR_GetVRInitErrorAsEnglishDescription(err));
    }
    vr::VR_Shutdown();
    return ok;
}

// Build the final extension list: Unity's own + required ones the driver supports.
static std::vector<const char*> MergeExtensions(const char* what,
                                                uint32_t existingCount, const char* const* existing,
                                                const std::vector<std::string>& wanted, const char* source,
                                                const std::vector<VkExtensionProperties>& available,
                                                std::vector<std::string>& storage)
{
    std::vector<const char*> result(existing, existing + existingCount);
    storage.clear();
    storage.reserve(wanted.size());

    for (const std::string& name : wanted)
    {
        bool already = false;
        for (const char* e : result) if (name == e) { already = true; break; }
        if (already) { Logf(Lvl::Info, "Vulkan %s extension %s already enabled by Unity", what, name.c_str()); continue; }

        bool supported = false;
        for (const VkExtensionProperties& p : available) if (name == p.extensionName) { supported = true; break; }
        if (!supported)
        {
            Logf(Lvl::Warn, "Vulkan %s extension %s (from %s list) NOT supported by driver; skipped", what, name.c_str(), source);
            continue;
        }
        storage.push_back(name);
    }
    for (const std::string& s : storage)
    {
        result.push_back(s.c_str());
        Logf(Lvl::Info, "Added Vulkan %s extension %s (from %s list)", what, s.c_str(), source);
    }
    return result;
}

static VKAPI_ATTR VkResult VKAPI_CALL Hook_vkCreateInstance(const VkInstanceCreateInfo* ci,
                                                           const VkAllocationCallbacks* alloc, VkInstance* out)
{
    auto realCreate = (PFN_vkCreateInstance)s_RealGIPA(VK_NULL_HANDLE, "vkCreateInstance");
    auto enumExt = (PFN_vkEnumerateInstanceExtensionProperties)s_RealGIPA(VK_NULL_HANDLE, "vkEnumerateInstanceExtensionProperties");

    std::vector<std::string> wanted;
    const char* source = "openvr";
    if (!QueryOpenVRExtensions(VK_NULL_HANDLE, wanted))
    {
        wanted.assign(std::begin(kFallbackInstanceExts), std::end(kFallbackInstanceExts));
        source = "fallback";
    }

    std::vector<VkExtensionProperties> avail;
    uint32_t n = 0;
    if (enumExt && enumExt(nullptr, &n, nullptr) == VK_SUCCESS)
    {
        avail.resize(n);
        enumExt(nullptr, &n, avail.data());
    }

    std::vector<std::string> storage;
    std::vector<const char*> exts = MergeExtensions("instance", ci->enabledExtensionCount, ci->ppEnabledExtensionNames,
                                                    wanted, source, avail, storage);
    VkInstanceCreateInfo patched = *ci;
    patched.enabledExtensionCount   = (uint32_t)exts.size();
    patched.ppEnabledExtensionNames = exts.data();

    VkResult r = realCreate(&patched, alloc, out);
    if (r == VK_SUCCESS) s_HookInstance = *out;
    else Logf(Lvl::Error, "vkCreateInstance failed with our extensions added (VkResult %d)", (int)r);
    return r;
}

static VKAPI_ATTR VkResult VKAPI_CALL Hook_vkCreateDevice(VkPhysicalDevice phys, const VkDeviceCreateInfo* ci,
                                                         const VkAllocationCallbacks* alloc, VkDevice* out)
{
    auto realCreate = (PFN_vkCreateDevice)s_RealGIPA(s_HookInstance, "vkCreateDevice");
    auto enumExt = (PFN_vkEnumerateDeviceExtensionProperties)s_RealGIPA(s_HookInstance, "vkEnumerateDeviceExtensionProperties");
    auto getProps = (PFN_vkGetPhysicalDeviceProperties)s_RealGIPA(s_HookInstance, "vkGetPhysicalDeviceProperties");

    if (getProps)
    {
        VkPhysicalDeviceProperties props{};
        getProps(phys, &props);
        Logf(Lvl::Info, "Unity creating Vulkan device on '%s' (API %u.%u.%u)", props.deviceName,
             VK_API_VERSION_MAJOR(props.apiVersion), VK_API_VERSION_MINOR(props.apiVersion), VK_API_VERSION_PATCH(props.apiVersion));
    }

    std::vector<std::string> wanted;
    const char* source = "openvr";
    if (!QueryOpenVRExtensions(phys, wanted))
    {
        wanted.assign(std::begin(kFallbackDeviceExts), std::end(kFallbackDeviceExts));
        source = "fallback";
    }

    std::vector<VkExtensionProperties> avail;
    uint32_t n = 0;
    if (enumExt && enumExt(phys, nullptr, &n, nullptr) == VK_SUCCESS)
    {
        avail.resize(n);
        enumExt(phys, nullptr, &n, avail.data());
    }

    std::vector<std::string> storage;
    std::vector<const char*> exts = MergeExtensions("device", ci->enabledExtensionCount, ci->ppEnabledExtensionNames,
                                                    wanted, source, avail, storage);
    VkDeviceCreateInfo patched = *ci;
    patched.enabledExtensionCount   = (uint32_t)exts.size();
    patched.ppEnabledExtensionNames = exts.data();

    VkResult r = realCreate(phys, &patched, alloc, out);
    if (r != VK_SUCCESS) Logf(Lvl::Error, "vkCreateDevice failed with our extensions added (VkResult %d)", (int)r);
    return r;
}

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL Hook_vkGetInstanceProcAddr(VkInstance instance, const char* name)
{
    if (!strcmp(name, "vkCreateInstance"))      return (PFN_vkVoidFunction)&Hook_vkCreateInstance;
    if (!strcmp(name, "vkCreateDevice"))        return (PFN_vkVoidFunction)&Hook_vkCreateDevice;
    if (!strcmp(name, "vkGetInstanceProcAddr")) return (PFN_vkVoidFunction)&Hook_vkGetInstanceProcAddr;
    return s_RealGIPA(instance, name);
}

static PFN_vkGetInstanceProcAddr UNITY_INTERFACE_API InterceptVulkanInit(PFN_vkGetInstanceProcAddr gipa, void*)
{
    s_InterceptCalled = true;
    s_RealGIPA = gipa;
    Logf(Lvl::Info, "Vulkan init intercepted; will add OpenVR instance/device extensions");
    return &Hook_vkGetInstanceProcAddr;
}

// ---------------------------------------------------------------------------
// Runtime state
// ---------------------------------------------------------------------------
enum : int { kEventPrepare = 0, kEventSubmit = 1, kEventCount = 2 };

enum class Api { None, Vulkan, OpenGL, D3D11, D3D12 };
static std::atomic<Api> s_Api{Api::None};

struct EyeImage
{
    uint32_t glName = 0;           // OpenGL
    void*    d3d    = nullptr;     // D3D11: ID3D11Texture2D*, D3D12: ID3D12Resource*
    VkImage  image  = VK_NULL_HANDLE;
    uint32_t width  = 0, height = 0;
    VkFormat format = VK_FORMAT_UNDEFINED;
    uint32_t samples = 1;
    bool     valid  = false;
};

static int                     s_EventBase = 1000;
static std::atomic<bool>       s_DeviceReady{false};
static std::atomic<bool>       s_Enabled{false};
static std::atomic<int>        s_RenderBusy{0};
static std::mutex              s_TexMutex;
static void*                   s_EyeTex[2] = {nullptr, nullptr};
static bool                    s_FlipY = true;
static EyeImage                s_Eye[2];
static vr::IVRCompositor*      s_Compositor = nullptr;

// Head pose each queued frame was rendered with, in submit order. C# pushes one entry per
// frame (VRE_QueueFramePose) right before issuing that frame's PREPARE/SUBMIT events; DoSubmit
// pops one. Passing it with Submit_TextureWithPose makes SteamVR reproject from the pose we
// actually rendered with, instead of the one from its own WaitGetPoses.
static std::mutex                    s_PoseMutex;
static std::deque<vr::HmdMatrix34_t> s_PoseQueue;
static const size_t                  kMaxQueuedPoses = 8;

// Stats read by C# (main thread) to report errors without spamming.
struct VREStats
{
    int32_t framesSubmitted;
    int32_t prepareFailures;     // AccessTexture failed / null image
    int32_t submitErrors;        // Submit returned != None
    int32_t lastSubmitError;     // last vr::EVRCompositorError
    int32_t lastPrepareFailEye;
    int32_t loggedImageInfo;
    int32_t waitErrors;          // WaitGetPoses returned != None
    int32_t lastWaitError;
    float   maxWaitMs;           // longest WaitGetPoses block since last VRE_GetStats
    // Timing since last VRE_GetStats (reset there): sums over submitTimings frames.
    float   submitMsSum;         // the two IVRCompositor::Submit calls (incl. glFlush on OpenGL)
    float   waitMsSum;           // WaitGetPoses
    int32_t submitTimings;
    int32_t eventsOnMainThread;  // -1 unknown, 1 render events run on the thread that called VRE_Init, 0 a render thread
};
static std::thread::id s_MainThread;
static VREStats s_Stats{};
static std::mutex s_StatsMutex;

static void InitVulkanEvents()
{
    if (!s_VulkanV2 && !s_VulkanV1)
    {
        Logf(Lvl::Error, "Unity runs on Vulkan but its IUnityGraphicsVulkan interface is unavailable");
        return;
    }
    if (!s_InterceptCalled)
        Logf(Lvl::Warn, "Vulkan device was created before our init intercept ran (plugin not preloaded yet): "
                        "SteamVR's Vulkan extensions may be missing until Unity is restarted");

    UnityVulkanPluginEventConfig prep{};
    prep.renderPassPrecondition = kUnityVulkanRenderPass_EnsureOutside;
    prep.graphicsQueueAccess    = kUnityVulkanGraphicsQueueAccess_DontCare;
    prep.flags = kUnityVulkanEventConfigFlag_EnsurePreviousFrameSubmission;

    UnityVulkanPluginEventConfig sub{};
    sub.renderPassPrecondition = kUnityVulkanRenderPass_EnsureOutside;
    sub.graphicsQueueAccess    = kUnityVulkanGraphicsQueueAccess_Allow;
    sub.flags = kUnityVulkanEventConfigFlag_EnsurePreviousFrameSubmission | kUnityVulkanEventConfigFlag_FlushCommandBuffers;

    if (s_VulkanV2)
    {
        s_VulkanV2->ConfigureEvent(s_EventBase + kEventPrepare, &prep);
        s_VulkanV2->ConfigureEvent(s_EventBase + kEventSubmit, &sub);
    }
    else
    {
        s_VulkanV1->ConfigureEvent(s_EventBase + kEventPrepare, &prep);
        s_VulkanV1->ConfigureEvent(s_EventBase + kEventSubmit, &sub);
    }
    s_Api = Api::Vulkan;
    s_DeviceReady = true;
    Logf(Lvl::Info, "Vulkan device ready; render events %d..%d", s_EventBase, s_EventBase + kEventCount - 1);
}

// OpenGL: plugin events run on Unity's render thread with its GL context current; nothing to set up.
typedef void (*PFN_glFlush)(void);
static PFN_glFlush s_glFlush = nullptr;

static void InitOpenGLEvents()
{
#ifdef _WIN32
    if (HMODULE gl = GetModuleHandleA("opengl32.dll")) s_glFlush = (PFN_glFlush)(void*)GetProcAddress(gl, "glFlush");
#else
    s_glFlush = (PFN_glFlush)dlsym(RTLD_DEFAULT, "glFlush");
#endif
    s_Api = Api::OpenGL;
    s_DeviceReady = true;
    Logf(Lvl::Info, "OpenGL device ready; render events %d..%d", s_EventBase, s_EventBase + kEventCount - 1);
}

#ifdef _WIN32
// D3D11: plugin events run on Unity's render thread; SteamVR takes the ID3D11Texture2D as is.
static void InitD3D11Events()
{
    s_Api = Api::D3D11;
    s_DeviceReady = true;
    Logf(Lvl::Info, "D3D11 device ready; render events %d..%d", s_EventBase, s_EventBase + kEventCount - 1);
}
#endif

#ifdef _WIN32
// D3D12: SteamVR reads the eye textures on Unity's command queue and needs them in
// PIXEL_SHADER_RESOURCE state. Unity tracks resource states itself, so instead of recording our
// own barriers we hand it an empty command list that declares that state (PREPARE event): Unity
// inserts the transitions and remembers the new state. The SUBMIT event flushes Unity's command
// buffers first, so the transitions are on the queue before SteamVR's work.
static IUnityGraphicsD3D12v6* s_D3D12 = nullptr;

struct EmptyList
{
    ID3D12CommandAllocator*    alloc = nullptr;
    ID3D12GraphicsCommandList* list  = nullptr;
    UINT64                     fence = 0;      // Unity's frame fence value for its last execution
};
static std::vector<EmptyList> s_EmptyLists;

static void ReleaseD3D12()
{
    for (auto& e : s_EmptyLists)
    {
        if (e.list) e.list->Release();
        if (e.alloc) e.alloc->Release();
    }
    s_EmptyLists.clear();
}

// A closed, empty command list not still in flight (a list must not be executed again before its
// previous execution finished). Usually two or three exist; grows only if the GPU falls behind.
static EmptyList* FreeEmptyList()
{
    ID3D12Fence* fence = s_D3D12->GetFrameFence();
    UINT64 done = fence ? fence->GetCompletedValue() : 0;
    for (auto& e : s_EmptyLists)
        if (e.fence <= done) return &e;
    if (s_EmptyLists.size() >= 16) return nullptr;

    ID3D12Device* dev = s_D3D12->GetDevice();
    EmptyList e;
    if (FAILED(dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, __uuidof(ID3D12CommandAllocator), (void**)&e.alloc)))
        return nullptr;
    if (FAILED(dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, e.alloc, nullptr, __uuidof(ID3D12GraphicsCommandList), (void**)&e.list)))
    {
        e.alloc->Release();
        return nullptr;
    }
    e.list->Close();
    s_EmptyLists.push_back(e);
    return &s_EmptyLists.back();
}

static void InitD3D12Events()
{
    s_D3D12 = s_Interfaces->Get<IUnityGraphicsD3D12v6>();
    if (!s_D3D12)
    {
        Logf(Lvl::Error, "Unity runs on D3D12 but its IUnityGraphicsD3D12v6 interface is unavailable");
        return;
    }
    UnityD3D12PluginEventConfig prep{};
    prep.graphicsQueueAccess = kUnityD3D12GraphicsQueueAccess_DontCare;
    prep.flags = kUnityD3D12EventConfigFlag_SyncWorkerThreads;
    prep.ensureActiveRenderTextureIsBound = false;

    UnityD3D12PluginEventConfig sub{};
    sub.graphicsQueueAccess = kUnityD3D12GraphicsQueueAccess_Allow;
    sub.flags = kUnityD3D12EventConfigFlag_SyncWorkerThreads | kUnityD3D12EventConfigFlag_FlushCommandBuffers;
    sub.ensureActiveRenderTextureIsBound = false;

    s_D3D12->ConfigureEvent(s_EventBase + kEventPrepare, &prep);
    s_D3D12->ConfigureEvent(s_EventBase + kEventSubmit, &sub);
    s_Api = Api::D3D12;
    s_DeviceReady = true;
    Logf(Lvl::Info, "D3D12 device ready; render events %d..%d", s_EventBase, s_EventBase + kEventCount - 1);
}

// Render thread, PREPARE event: both eyes to PIXEL_SHADER_RESOURCE through Unity's state tracking.
static void PrepareD3D12()
{
    UnityGraphicsD3D12ResourceState states[2];
    int n = 0;
    for (int eye = 0; eye < 2; ++eye)
    {
        s_Eye[eye].d3d = s_EyeTex[eye];
        s_Eye[eye].valid = s_EyeTex[eye] != nullptr;
        if (!s_Eye[eye].valid) continue;
        states[n].resource = (ID3D12Resource*)s_EyeTex[eye];
        states[n].expected = D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
        states[n].current  = D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
        ++n;
    }
    if (n == 0) return;
    EmptyList* e = FreeEmptyList();
    if (!e)
    {
        s_Eye[0].valid = s_Eye[1].valid = false;
        std::lock_guard<std::mutex> sl(s_StatsMutex);
        s_Stats.prepareFailures++;
        return;
    }
    e->fence = s_D3D12->ExecuteCommandList(e->list, n, states);
}
#endif

static void UNITY_INTERFACE_API OnGraphicsDeviceEvent(UnityGfxDeviceEventType type)
{
    if (type == kUnityGfxDeviceEventInitialize)
    {
        if (s_DeviceReady) return;
        UnityGfxRenderer r = s_Graphics->GetRenderer();
        s_EventBase = s_Graphics->ReserveEventIDRange(kEventCount);
        switch (r)
        {
            case kUnityGfxRendererVulkan:     InitVulkanEvents(); break;
            case kUnityGfxRendererOpenGLCore: InitOpenGLEvents(); break;
#ifdef _WIN32
            case kUnityGfxRendererD3D11:      InitD3D11Events(); break;
            case kUnityGfxRendererD3D12:      InitD3D12Events(); break;
#endif
            default:
                Logf(Lvl::Error, "Graphics API (Unity renderer id %d) isn't supported by the VR Editor yet", (int)r);
                break;
        }
    }
    else if (type == kUnityGfxDeviceEventShutdown)
    {
        s_Enabled = false;
        s_DeviceReady = false;
        s_Api = Api::None;
#ifdef _WIN32
        ReleaseD3D12();
#endif
    }
}

static UnityVulkanInstance VkInst()
{
    return s_VulkanV2 ? s_VulkanV2->Instance() : s_VulkanV1->Instance();
}

static bool AccessEye(void* tex, UnityVulkanImage* out)
{
    const VkImageLayout layout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    const VkPipelineStageFlags stage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    const VkAccessFlags access = VK_ACCESS_TRANSFER_READ_BIT;
    return s_VulkanV2
        ? s_VulkanV2->AccessTexture(tex, UnityVulkanWholeImage, layout, stage, access, kUnityVulkanResourceAccess_PipelineBarrier, out)
        : s_VulkanV1->AccessTexture(tex, UnityVulkanWholeImage, layout, stage, access, kUnityVulkanResourceAccess_PipelineBarrier, out);
}

// Render thread, outside render pass, normal command recording: transition both eyes.
static void DoPrepare()
{
    std::lock_guard<std::mutex> lock(s_TexMutex);
#ifdef _WIN32
    if (s_Api == Api::D3D12)
    {
        PrepareD3D12();
        return;
    }
#endif
    for (int eye = 0; eye < 2; ++eye)
    {
        s_Eye[eye].valid = false;
        if (!s_EyeTex[eye]) continue;

        if (s_Api == Api::OpenGL)
        {
            // GetNativeTexturePtr on OpenGL is the texture name.
            s_Eye[eye].glName = (uint32_t)(uintptr_t)s_EyeTex[eye];
            s_Eye[eye].valid = s_Eye[eye].glName != 0;
            continue;
        }
        if (s_Api == Api::D3D11)
        {
            // GetNativeTexturePtr on D3D11 is the ID3D11Texture2D.
            s_Eye[eye].d3d = s_EyeTex[eye];
            s_Eye[eye].valid = true;
            continue;
        }

        UnityVulkanImage img{};
        if (!AccessEye(s_EyeTex[eye], &img) || img.image == VK_NULL_HANDLE)
        {
            std::lock_guard<std::mutex> sl(s_StatsMutex);
            s_Stats.prepareFailures++;
            s_Stats.lastPrepareFailEye = eye;
            continue;
        }
        s_Eye[eye].image   = img.image;
        s_Eye[eye].width   = img.extent.width;
        s_Eye[eye].height  = img.extent.height;
        s_Eye[eye].format  = img.format;
        s_Eye[eye].samples = (uint32_t)img.samples;
        s_Eye[eye].valid   = true;

        std::lock_guard<std::mutex> sl(s_StatsMutex);
        if (!(s_Stats.loggedImageInfo & (1 << eye)))
        {
            s_Stats.loggedImageInfo |= (1 << eye);
            Logf(Lvl::Info, "Eye %d image: %ux%u format %d samples %d usage 0x%x (TRANSFER_SRC %s)",
                 eye, img.extent.width, img.extent.height, (int)img.format, (int)img.samples, (unsigned)img.usage,
                 (img.usage & VK_IMAGE_USAGE_TRANSFER_SRC_BIT) ? "yes" : "NO - submit will fail");
        }
    }
}

// ---------------------------------------------------------------------------
// OpenGL editor vsync (Linux/GLX). Unity's OpenGL editor swaps its windows on the main thread with
// vsync on, so the whole editor loop, and with it VR, runs at the desktop monitor's refresh rate
// (60 Hz monitor: 60 fps in a 72-120 Hz headset). While VR runs we set the swap interval of every
// editor drawable we see current to 0, and restore the original values when VR stops.
// ---------------------------------------------------------------------------
#ifndef _WIN32
typedef void*         (*PFN_glXGetCurrentDisplay)();
typedef unsigned long (*PFN_glXGetCurrentDrawable)();
typedef void          (*PFN_glXSwapIntervalEXT)(void* dpy, unsigned long drawable, int interval);
typedef void          (*PFN_glXQueryDrawable)(void* dpy, unsigned long drawable, int attribute, unsigned int* value);
typedef int           (*PFN_XErrorHandler)(void* dpy, void* event);
typedef PFN_XErrorHandler (*PFN_XSetErrorHandler)(PFN_XErrorHandler);
typedef int           (*PFN_XSync)(void* dpy, int discard);
static const int kGLX_SWAP_INTERVAL_EXT = 0x20F1;

struct GlxFns
{
    bool tried = false, ok = false;
    PFN_glXGetCurrentDisplay  getDisplay = nullptr;
    PFN_glXGetCurrentDrawable getDrawable = nullptr;
    PFN_glXSwapIntervalEXT    swapInterval = nullptr;
    PFN_glXQueryDrawable      query = nullptr;
    PFN_XSetErrorHandler      setErrorHandler = nullptr;
    PFN_XSync                 sync = nullptr;
};
static GlxFns s_Glx;
struct VsyncDrawable { void* dpy; unsigned long drawable; unsigned int interval; };
static std::vector<VsyncDrawable> s_VsyncOff;   // render (= main) thread only

static bool LoadGlx()
{
    if (s_Glx.tried) return s_Glx.ok;
    s_Glx.tried = true;
    s_Glx.getDisplay      = (PFN_glXGetCurrentDisplay)dlsym(RTLD_DEFAULT, "glXGetCurrentDisplay");
    s_Glx.getDrawable     = (PFN_glXGetCurrentDrawable)dlsym(RTLD_DEFAULT, "glXGetCurrentDrawable");
    s_Glx.swapInterval    = (PFN_glXSwapIntervalEXT)dlsym(RTLD_DEFAULT, "glXSwapIntervalEXT");
    s_Glx.query           = (PFN_glXQueryDrawable)dlsym(RTLD_DEFAULT, "glXQueryDrawable");
    s_Glx.setErrorHandler = (PFN_XSetErrorHandler)dlsym(RTLD_DEFAULT, "XSetErrorHandler");
    s_Glx.sync            = (PFN_XSync)dlsym(RTLD_DEFAULT, "XSync");
    s_Glx.ok = s_Glx.getDisplay && s_Glx.getDrawable && s_Glx.swapInterval && s_Glx.query && s_Glx.setErrorHandler && s_Glx.sync;
    if (!s_Glx.ok) Logf(Lvl::Info, "GLX swap control not available; the editor stays vsynced to the monitor on OpenGL");
    return s_Glx.ok;
}

static int IgnoreXError(void*, void*) { return 0; }

// Main thread, inside a render event (Unity's GL context is current).
static void VsyncOffForCurrentDrawable()
{
    if (!LoadGlx()) return;
    void* dpy = s_Glx.getDisplay();
    unsigned long drawable = s_Glx.getDrawable();
    if (!dpy || !drawable) return;
    for (const auto& v : s_VsyncOff)
        if (v.drawable == drawable && v.dpy == dpy) return;

    PFN_XErrorHandler old = s_Glx.setErrorHandler(IgnoreXError);
    unsigned int interval = 1;
    s_Glx.query(dpy, drawable, kGLX_SWAP_INTERVAL_EXT, &interval);
    if (interval != 0) s_Glx.swapInterval(dpy, drawable, 0);
    s_Glx.sync(dpy, 0);
    s_Glx.setErrorHandler(old);
    s_VsyncOff.push_back({dpy, drawable, interval});
    Logf(Lvl::Info, "OpenGL: editor window vsync off while VR runs (drawable 0x%lx, was interval %u)", drawable, interval);
}

// Main thread (VRE_Shutdown). Drawables may be gone by now: X errors are ignored meanwhile.
static void RestoreVsync()
{
    if (s_VsyncOff.empty() || !s_Glx.ok) { s_VsyncOff.clear(); return; }
    PFN_XErrorHandler old = s_Glx.setErrorHandler(IgnoreXError);
    for (const auto& v : s_VsyncOff)
    {
        if (v.interval != 0) s_Glx.swapInterval(v.dpy, v.drawable, (int)v.interval);
        s_Glx.sync(v.dpy, 0);
    }
    s_Glx.setErrorHandler(old);
    s_VsyncOff.clear();
}
#endif

// ---------------------------------------------------------------------------
// WaitGetPoses helper thread (APIs whose render events run on Unity's main thread, i.e. OpenGL
// in the editor). There WaitGetPoses would block the editor's main thread for most of a frame,
// so DoSubmit hands it to this thread instead; C# skips its next VR render until the wait has
// returned (VRE_FrameReady), which keeps rendering paced to the headset without blocking.
// ---------------------------------------------------------------------------
static std::thread             s_Waiter;
static std::mutex              s_WaiterMutex;
static std::condition_variable s_WaiterCv;
static bool                    s_WaiterRequest = false;
static bool                    s_WaiterStop = false;
static std::atomic<bool>       s_WaitPending{false};

static void RecordWait(float waitMs, vr::EVRCompositorError err)
{
    std::lock_guard<std::mutex> sl(s_StatsMutex);
    if (waitMs > s_Stats.maxWaitMs) s_Stats.maxWaitMs = waitMs;
    s_Stats.waitMsSum += waitMs;
    if (err != vr::VRCompositorError_None)
    {
        s_Stats.waitErrors++;
        s_Stats.lastWaitError = (int32_t)err;
    }
}

static void WaiterLoop()
{
    for (;;)
    {
        {
            std::unique_lock<std::mutex> lk(s_WaiterMutex);
            s_WaiterCv.wait(lk, [] { return s_WaiterRequest || s_WaiterStop; });
            if (s_WaiterStop) break;
            s_WaiterRequest = false;
        }
        vr::IVRCompositor* comp = s_Compositor;
        if (comp)
        {
            auto t0 = std::chrono::steady_clock::now();
            vr::EVRCompositorError err = comp->WaitGetPoses(nullptr, 0, nullptr, 0);
            RecordWait(std::chrono::duration<float, std::milli>(std::chrono::steady_clock::now() - t0).count(), err);
        }
        s_WaitPending = false;
    }
    s_WaitPending = false;
}

static void StartWaiter()
{
    if (s_Waiter.joinable()) return;
    {
        std::lock_guard<std::mutex> lk(s_WaiterMutex);
        s_WaiterStop = false;
        s_WaiterRequest = false;
    }
    s_WaitPending = false;
    s_Waiter = std::thread(WaiterLoop);
}

static void StopWaiter()
{
    if (!s_Waiter.joinable()) return;
    {
        std::lock_guard<std::mutex> lk(s_WaiterMutex);
        s_WaiterStop = true;
    }
    s_WaiterCv.notify_one();
    s_Waiter.join(); // a pending WaitGetPoses returns within about a frame
}

static void RequestWait()
{
    StartWaiter();
    s_WaitPending = true;
    {
        std::lock_guard<std::mutex> lk(s_WaiterMutex);
        s_WaiterRequest = true;
    }
    s_WaiterCv.notify_one();
}

// Render thread, with graphics queue access (Unity's command buffers already flushed).
static void DoSubmit()
{
    // Pop first, even if we end up not submitting, so poses stay matched to frames.
    bool havePose = false;
    vr::HmdMatrix34_t pose{};
    {
        std::lock_guard<std::mutex> pl(s_PoseMutex);
        if (!s_PoseQueue.empty())
        {
            pose = s_PoseQueue.front();
            s_PoseQueue.pop_front();
            havePose = true;
        }
    }

    vr::IVRCompositor* comp = s_Compositor;
    if (!comp) return;

    const Api api = s_Api;
    auto tSubmit = std::chrono::steady_clock::now();
    UnityVulkanInstance vk{};
    if (api == Api::Vulkan) vk = VkInst();
    if (api == Api::OpenGL)
    {
#ifndef _WIN32
        if (std::this_thread::get_id() == s_MainThread) VsyncOffForCurrentDrawable();
#endif
        if (s_glFlush) s_glFlush(); // make sure the eye renders reach the GPU first
    }
    std::lock_guard<std::mutex> lock(s_TexMutex);
    if (!s_Eye[0].valid || !s_Eye[1].valid) return;

    vr::VRTextureBounds_t bounds;
    bounds.uMin = 0.0f; bounds.uMax = 1.0f;
    bounds.vMin = s_FlipY ? 1.0f : 0.0f;
    bounds.vMax = s_FlipY ? 0.0f : 1.0f;

    vr::EVRCompositorError worst = vr::VRCompositorError_None;
    for (int eye = 0; eye < 2; ++eye)
    {
        vr::VRTextureWithPose_t tex{};
        tex.eColorSpace = vr::ColorSpace_Auto;
        tex.mDeviceToAbsoluteTracking = pose;

        vr::VRVulkanTextureData_t data{};
#ifdef _WIN32
        vr::D3D12TextureData_t d3d12{};
#endif
        if (api == Api::OpenGL)
        {
            tex.handle = (void*)(uintptr_t)s_Eye[eye].glName;
            tex.eType = vr::TextureType_OpenGL;
        }
        else if (api == Api::D3D11)
        {
            tex.handle = s_Eye[eye].d3d;
            tex.eType = vr::TextureType_DirectX;
            // Unity creates sRGB render textures as TYPELESS on D3D, so say what the bytes are.
            tex.eColorSpace = vr::ColorSpace_Gamma;
        }
#ifdef _WIN32
        else if (api == Api::D3D12)
        {
            d3d12.m_pResource     = (ID3D12Resource*)s_Eye[eye].d3d;
            d3d12.m_pCommandQueue = s_D3D12->GetCommandQueue();
            d3d12.m_nNodeMask     = 0;
            tex.handle = &d3d12;
            tex.eType = vr::TextureType_DirectX12;
            tex.eColorSpace = vr::ColorSpace_Gamma; // TYPELESS, as on D3D11
        }
#endif
        else
        {
        data.m_nImage            = (uint64_t)s_Eye[eye].image;
        data.m_pDevice           = (VkDevice_T*)vk.device;
        data.m_pPhysicalDevice   = (VkPhysicalDevice_T*)vk.physicalDevice;
        data.m_pInstance         = (VkInstance_T*)vk.instance;
        data.m_pQueue            = (VkQueue_T*)vk.graphicsQueue;
        data.m_nQueueFamilyIndex = vk.queueFamilyIndex;
        data.m_nWidth            = s_Eye[eye].width;
        data.m_nHeight           = s_Eye[eye].height;
        data.m_nFormat           = (uint32_t)s_Eye[eye].format;
        data.m_nSampleCount      = s_Eye[eye].samples;
        tex.handle = &data;
        tex.eType = vr::TextureType_Vulkan;
        }
        vr::EVRSubmitFlags flags = havePose ? vr::Submit_TextureWithPose : vr::Submit_Default;
        vr::EVRCompositorError e = comp->Submit(eye == 0 ? vr::Eye_Left : vr::Eye_Right, &tex, &bounds, flags);
        if (e != vr::VRCompositorError_None) worst = e;
    }
    // The compositor only gives scene focus (and accepts our frames) to an app that calls
    // WaitGetPoses. We call it here on the render thread, after submitting, as hellovr does at the
    // top of its loop. It blocks this thread until shortly before the next vsync (< 1 frame); the
    // main thread only waits on that if it gets a whole frame ahead. Poses come from the main
    // thread via GetDeviceToAbsoluteTrackingPose, so none are requested here.
    auto t0 = std::chrono::steady_clock::now();
    float submitMs = std::chrono::duration<float, std::milli>(t0 - tSubmit).count();
    const bool onMain = std::this_thread::get_id() == s_MainThread;
    if (onMain)
    {
        RequestWait();
    }
    else
    {
        vr::EVRCompositorError waitErr = comp->WaitGetPoses(nullptr, 0, nullptr, 0);
        RecordWait(std::chrono::duration<float, std::milli>(std::chrono::steady_clock::now() - t0).count(), waitErr);
    }

    std::lock_guard<std::mutex> sl(s_StatsMutex);
    s_Stats.submitMsSum += submitMs;
    s_Stats.submitTimings++;
    if (s_Stats.eventsOnMainThread < 0) s_Stats.eventsOnMainThread = onMain ? 1 : 0;
    if (worst != vr::VRCompositorError_None)
    {
        s_Stats.submitErrors++;
        s_Stats.lastSubmitError = (int32_t)worst;
    }
    else
    {
        s_Stats.framesSubmitted++;
    }
}

static void UNITY_INTERFACE_API OnRenderEvent(int eventId)
{
    if (!s_DeviceReady) return;
    s_RenderBusy++;
    if (s_Enabled)
    {
        if (eventId == s_EventBase + kEventPrepare) DoPrepare();
        else if (eventId == s_EventBase + kEventSubmit) DoSubmit();
    }
    s_RenderBusy--;
}

// ---------------------------------------------------------------------------
// Unity plugin entry points
// ---------------------------------------------------------------------------
extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* interfaces)
{
    s_Interfaces = interfaces;
    s_Log      = interfaces->Get<IUnityLog>();
    s_Graphics = interfaces->Get<IUnityGraphics>();
    s_VulkanV2 = interfaces->Get<IUnityGraphicsVulkanV2>();
    if (!s_VulkanV2) s_VulkanV1 = interfaces->Get<IUnityGraphicsVulkan>();

    Logf(Lvl::Info, "libvreditor loaded (OpenVR %s)", vr::IVRCompositor_Version);

    if (s_VulkanV2)
        s_InterceptRegistered = s_VulkanV2->AddInterceptInitialization(InterceptVulkanInit, nullptr, 0);
    else if (s_VulkanV1)
        s_InterceptRegistered = s_VulkanV1->InterceptInitialization(InterceptVulkanInit, nullptr);

    if ((s_VulkanV2 || s_VulkanV1) && !s_InterceptRegistered)
        Logf(Lvl::Error, "Could not register Vulkan init intercept (too late?). libvreditor.so must be preloaded "
                         "('Load on startup' in the plugin import settings); OpenVR extensions will be missing");
    else if (s_InterceptRegistered)
        Logf(Lvl::Info, "Vulkan init intercept registered (%s)", s_VulkanV2 ? "IUnityGraphicsVulkanV2" : "IUnityGraphicsVulkan");

    if (s_Graphics)
    {
        s_Graphics->RegisterDeviceEventCallback(OnGraphicsDeviceEvent);
        // If the plugin was not preloaded, the device already exists.
        if (s_Graphics->GetRenderer() != kUnityGfxRendererNull) OnGraphicsDeviceEvent(kUnityGfxDeviceEventInitialize);
    }
}

extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginUnload()
{
    s_Enabled = false;
    if (s_Graphics) s_Graphics->UnregisterDeviceEventCallback(OnGraphicsDeviceEvent);
}

// ---------------------------------------------------------------------------
// C API used from C#
// ---------------------------------------------------------------------------
enum VREResult : int
{
    VRE_OK = 0,
    VRE_ErrNoDevice = 1,        // Unity's device not ready, or its graphics API isn't supported
    VRE_ErrNoCompositor = 2,    // VR_GetGenericInterface(IVRCompositor) failed
    VRE_ErrNoIntercept = 3,     // extensions were never added (warning-level; init continues)
};

VRE_EXPORT int VRE_Init()
{
    if (!s_DeviceReady)
    {
        Logf(Lvl::Error, "VRE_Init: Unity's graphics device isn't ready, or its graphics API isn't supported");
        return VRE_ErrNoDevice;
    }
    UnityVulkanInstance vk{};
    if (s_Api == Api::Vulkan)
    {
        vk = VkInst();
        if (!vk.device || !vk.graphicsQueue)
        {
            Logf(Lvl::Error, "VRE_Init: Unity did not expose a Vulkan device/queue");
            return VRE_ErrNoDevice;
        }
    }

    vr::EVRInitError err = vr::VRInitError_None;
    auto* comp = (vr::IVRCompositor*)vr::VR_GetGenericInterface(vr::IVRCompositor_Version, &err);
    if (!comp || err != vr::VRInitError_None)
    {
        Logf(Lvl::Error, "VRE_Init: IVRCompositor (%s) unavailable: %s", vr::IVRCompositor_Version,
             vr::VR_GetVRInitErrorAsEnglishDescription(err));
        return VRE_ErrNoCompositor;
    }

    // WaitGetPoses is called from DoSubmit on the render thread, never on the main thread.

    {
        std::lock_guard<std::mutex> lock(s_TexMutex);
        s_EyeTex[0] = s_EyeTex[1] = nullptr;
        s_Eye[0] = s_Eye[1] = EyeImage{};
    }
    {
        std::lock_guard<std::mutex> sl(s_StatsMutex);
        s_Stats = VREStats{};
        s_Stats.eventsOnMainThread = -1;
        s_MainThread = std::this_thread::get_id();
    }
    {
        std::lock_guard<std::mutex> pl(s_PoseMutex);
        s_PoseQueue.clear();
    }

    s_Compositor = comp;
    s_Enabled = true;
    if (s_Api == Api::Vulkan)
    {
        Logf(Lvl::Info, "Native init OK (Vulkan, queue family %u)", vk.queueFamilyIndex);
        return s_InterceptCalled ? VRE_OK : VRE_ErrNoIntercept;
    }
    const Api api = s_Api;
    Logf(Lvl::Info, "Native init OK (%s)", api == Api::D3D11 ? "D3D11" : api == Api::D3D12 ? "D3D12" : "OpenGL");
    return VRE_OK;
}

VRE_EXPORT void VRE_SetEyeTextures(void* left, void* right, int flipY)
{
    std::lock_guard<std::mutex> lock(s_TexMutex);
    s_EyeTex[0] = left;
    s_EyeTex[1] = right;
    s_FlipY = flipY != 0;
    s_Eye[0].valid = s_Eye[1].valid = false;
}

VRE_EXPORT void VRE_QueueFramePose(const vr::HmdMatrix34_t* pose)
{
    if (!pose) return;
    std::lock_guard<std::mutex> pl(s_PoseMutex);
    if (s_PoseQueue.size() >= kMaxQueuedPoses) s_PoseQueue.pop_front(); // render thread stalled; keep newest
    s_PoseQueue.push_back(*pose);
}

VRE_EXPORT int VRE_GetEventBase() { return s_EventBase; }

// The C# side checks this before starting, so an editor still running an older copy of this
// library (Unity never reloads native plugins) gets "restart Unity" instead of missing-function
// errors. Bump it together with VREditorNative.ApiVersion whenever the exported functions change.
VRE_EXPORT int VRE_GetApiVersion() { return 3; }

VRE_EXPORT UnityRenderingEvent VRE_GetRenderEventFunc() { return OnRenderEvent; }

VRE_EXPORT void VRE_GetStats(VREStats* out)
{
    if (!out) return;
    std::lock_guard<std::mutex> sl(s_StatsMutex);
    *out = s_Stats;
    s_Stats.maxWaitMs = 0.0f;
    s_Stats.submitMsSum = s_Stats.waitMsSum = 0.0f;
    s_Stats.submitTimings = 0;
}

// Disables submission and waits (bounded) for any in-flight render-thread event to finish,
// so C# can safely call OpenVR.Shutdown and destroy the eye textures afterwards.
// ---------------------------------------------------------------------------
// Child process hygiene (Linux). VR_Init may start SteamVR, which then inherits every file
// descriptor Unity has open that lacks FD_CLOEXEC, including the project's Temp/UnityLockfile.
// SteamVR outlives Unity, keeps the lock, and Unity then refuses to reopen the project
// ("already open in another instance"). C# brackets VR_Init with these two calls: Begin marks all
// descriptors close-on-exec, End restores the flags it changed.
// ---------------------------------------------------------------------------
#ifndef _WIN32
static std::vector<int> s_ClearedCloexec;
#endif

VRE_EXPORT void VRE_BeginChildLaunch()
{
#ifndef _WIN32
    s_ClearedCloexec.clear();
    DIR* d = opendir("/proc/self/fd");
    if (!d) return;
    const int self = dirfd(d);
    while (dirent* e = readdir(d))
    {
        if (e->d_name[0] < '0' || e->d_name[0] > '9') continue;
        int fd = atoi(e->d_name);
        if (fd <= 2 || fd == self) continue;
        int flags = fcntl(fd, F_GETFD);
        if (flags < 0 || (flags & FD_CLOEXEC)) continue;
        if (fcntl(fd, F_SETFD, flags | FD_CLOEXEC) == 0) s_ClearedCloexec.push_back(fd);
    }
    closedir(d);
#endif
}

VRE_EXPORT void VRE_EndChildLaunch()
{
#ifndef _WIN32
    for (int fd : s_ClearedCloexec)
    {
        int flags = fcntl(fd, F_GETFD);
        if (flags >= 0) fcntl(fd, F_SETFD, flags & ~FD_CLOEXEC);
    }
    s_ClearedCloexec.clear();
#endif
}

// False while the helper thread's WaitGetPoses for the last submitted frame hasn't returned yet
// (OpenGL); C# then skips rendering this editor update. Always true with a render thread.
VRE_EXPORT int VRE_FrameReady()
{
    return s_WaitPending.load() ? 0 : 1;
}

VRE_EXPORT void VRE_Shutdown()
{
    s_Enabled = false;
    auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(1);
    while (s_RenderBusy.load() > 0 && std::chrono::steady_clock::now() < deadline)
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    if (s_RenderBusy.load() > 0)
        Logf(Lvl::Warn, "VRE_Shutdown: render thread still busy after 1s; continuing");
    StopWaiter();
#ifndef _WIN32
    RestoreVsync();
#endif

    {
        std::lock_guard<std::mutex> pl(s_PoseMutex);
        s_PoseQueue.clear();
    }
    std::lock_guard<std::mutex> lock(s_TexMutex);
    s_Compositor = nullptr;
    s_EyeTex[0] = s_EyeTex[1] = nullptr;
    s_Eye[0] = s_Eye[1] = EyeImage{};
}
