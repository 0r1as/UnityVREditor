// libvreditor: native half of the VR Editor (Phase 1).
//
// Responsibilities (kept deliberately small; logic lives in C#):
//  1. At startup (preloaded plugin), hook Unity's Vulkan instance/device creation and
//     add the extensions SteamVR's compositor needs.
//  2. On the render thread, transition the two eye RenderTextures to TRANSFER_SRC and
//     hand them to IVRCompositor::Submit.
//
// OpenVR itself is initialised/shut down from C# (openvr_api.cs). Both sides load the
// same libopenvr_api.so, so VR_GetGenericInterface here sees C#'s VR_Init.

#include <vulkan/vulkan.h>

#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsVulkan.h"
#include "IUnityLog.h"

#include "openvr.h"

#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#define VRE_EXPORT extern "C" __attribute__((visibility("default")))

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
    "VK_KHR_external_memory_fd",
    "VK_KHR_external_semaphore",
    "VK_KHR_external_semaphore_fd",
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

struct EyeImage
{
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
};
static VREStats s_Stats{};
static std::mutex s_StatsMutex;

static void UNITY_INTERFACE_API OnGraphicsDeviceEvent(UnityGfxDeviceEventType type)
{
    if (type == kUnityGfxDeviceEventInitialize)
    {
        UnityGfxRenderer r = s_Graphics->GetRenderer();
        if (r != kUnityGfxRendererVulkan)
        {
            Logf(Lvl::Error, "Graphics API is not Vulkan (renderer id %d); VR Editor will not work", (int)r);
            return;
        }
        if (!s_InterceptCalled)
            Logf(Lvl::Error, "Vulkan device initialised but our init intercept never ran: OpenVR extensions are missing "
                             "(is libvreditor.so marked 'Load on startup' in its .meta?)");

        s_EventBase = s_Graphics->ReserveEventIDRange(kEventCount);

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
        s_DeviceReady = true;
        Logf(Lvl::Info, "Vulkan device ready; render events %d..%d", s_EventBase, s_EventBase + kEventCount - 1);
    }
    else if (type == kUnityGfxDeviceEventShutdown)
    {
        s_Enabled = false;
        s_DeviceReady = false;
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
    for (int eye = 0; eye < 2; ++eye)
    {
        s_Eye[eye].valid = false;
        if (!s_EyeTex[eye]) continue;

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

    UnityVulkanInstance vk = VkInst();
    std::lock_guard<std::mutex> lock(s_TexMutex);
    if (!s_Eye[0].valid || !s_Eye[1].valid) return;

    vr::VRTextureBounds_t bounds;
    bounds.uMin = 0.0f; bounds.uMax = 1.0f;
    bounds.vMin = s_FlipY ? 1.0f : 0.0f;
    bounds.vMax = s_FlipY ? 0.0f : 1.0f;

    vr::EVRCompositorError worst = vr::VRCompositorError_None;
    for (int eye = 0; eye < 2; ++eye)
    {
        vr::VRVulkanTextureData_t data{};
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

        vr::VRTextureWithPose_t tex{};
        tex.handle = &data;
        tex.eType = vr::TextureType_Vulkan;
        tex.eColorSpace = vr::ColorSpace_Auto;
        tex.mDeviceToAbsoluteTracking = pose;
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
    vr::EVRCompositorError waitErr = comp->WaitGetPoses(nullptr, 0, nullptr, 0);
    float waitMs = std::chrono::duration<float, std::milli>(std::chrono::steady_clock::now() - t0).count();


    std::lock_guard<std::mutex> sl(s_StatsMutex);
    if (waitMs > s_Stats.maxWaitMs) s_Stats.maxWaitMs = waitMs;
    if (waitErr != vr::VRCompositorError_None)
    {
        s_Stats.waitErrors++;
        s_Stats.lastWaitError = (int32_t)waitErr;
    }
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
    else
        Logf(Lvl::Error, "IUnityGraphicsVulkan interface not available; VR Editor needs the Vulkan graphics API");

    if ((s_VulkanV2 || s_VulkanV1) && !s_InterceptRegistered)
        Logf(Lvl::Error, "Could not register Vulkan init intercept (too late?). libvreditor.so must be preloaded "
                         "('Load on startup' in the plugin import settings); OpenVR extensions will be missing");
    else if (s_InterceptRegistered)
        Logf(Lvl::Info, "Vulkan init intercept registered (%s)", s_VulkanV2 ? "IUnityGraphicsVulkanV2" : "IUnityGraphicsVulkan");

    if (s_Graphics)
    {
        s_Graphics->RegisterDeviceEventCallback(OnGraphicsDeviceEvent);
        // If the plugin was not preloaded, the device may already exist.
        if (s_Graphics->GetRenderer() == kUnityGfxRendererVulkan) OnGraphicsDeviceEvent(kUnityGfxDeviceEventInitialize);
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
    VRE_ErrNoVulkan = 1,        // Unity device not Vulkan / not ready
    VRE_ErrNoCompositor = 2,    // VR_GetGenericInterface(IVRCompositor) failed
    VRE_ErrNoIntercept = 3,     // extensions were never added (warning-level; init continues)
};

VRE_EXPORT int VRE_Init()
{
    if (!s_DeviceReady)
    {
        Logf(Lvl::Error, "VRE_Init: Unity Vulkan device not ready");
        return VRE_ErrNoVulkan;
    }
    UnityVulkanInstance vk = VkInst();
    if (!vk.device || !vk.graphicsQueue)
    {
        Logf(Lvl::Error, "VRE_Init: Unity did not expose a Vulkan device/queue");
        return VRE_ErrNoVulkan;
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
    }
    {
        std::lock_guard<std::mutex> pl(s_PoseMutex);
        s_PoseQueue.clear();
    }

    s_Compositor = comp;
    s_Enabled = true;
    Logf(Lvl::Info, "Native init OK (queue family %u)", vk.queueFamilyIndex);
    return s_InterceptCalled ? VRE_OK : VRE_ErrNoIntercept;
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

VRE_EXPORT UnityRenderingEvent VRE_GetRenderEventFunc() { return OnRenderEvent; }

VRE_EXPORT void VRE_GetStats(VREStats* out)
{
    if (!out) return;
    std::lock_guard<std::mutex> sl(s_StatsMutex);
    *out = s_Stats;
    s_Stats.maxWaitMs = 0.0f;
}

// Disables submission and waits (bounded) for any in-flight render-thread event to finish,
// so C# can safely call OpenVR.Shutdown and destroy the eye textures afterwards.
VRE_EXPORT void VRE_Shutdown()
{
    s_Enabled = false;
    auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(1);
    while (s_RenderBusy.load() > 0 && std::chrono::steady_clock::now() < deadline)
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    if (s_RenderBusy.load() > 0)
        Logf(Lvl::Warn, "VRE_Shutdown: render thread still busy after 1s; continuing");

    {
        std::lock_guard<std::mutex> pl(s_PoseMutex);
        s_PoseQueue.clear();
    }
    std::lock_guard<std::mutex> lock(s_TexMutex);
    s_Compositor = nullptr;
    s_EyeTex[0] = s_EyeTex[1] = nullptr;
    s_Eye[0] = s_Eye[1] = EyeImage{};
}
