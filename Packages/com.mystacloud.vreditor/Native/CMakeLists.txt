cmake_minimum_required(VERSION 3.20)
project(vreditor LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE Release)
endif()

set(UNITY_PLUGINAPI_DIR "$ENV{HOME}/Unity/Hub/Editor/6000.6.10f1/Editor/Data/PluginAPI"
    CACHE PATH "Unity Editor/Data/PluginAPI directory")
if(NOT EXISTS "${UNITY_PLUGINAPI_DIR}/IUnityGraphicsVulkan.h")
  message(FATAL_ERROR "[VREditor] Unity PluginAPI headers not found in ${UNITY_PLUGINAPI_DIR}; pass -DUNITY_PLUGINAPI_DIR=...")
endif()

# Headers only: Unity owns the Vulkan loader; we get entry points through vkGetInstanceProcAddr.
find_path(VULKAN_INCLUDE_DIR vulkan/vulkan.h REQUIRED)

# Plugins/Linux/x86_64 holds libopenvr_api.so and is where libvreditor.so is installed.
set(PLUGIN_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../Plugins/Linux/x86_64")
if(NOT EXISTS "${PLUGIN_DIR}/libopenvr_api.so")
  message(FATAL_ERROR "[VREditor] ${PLUGIN_DIR}/libopenvr_api.so missing")
endif()

# Screen capture (Linux) uses GLib/GIO and PipeWire headers only: the libraries are loaded with dlopen.
find_package(PkgConfig REQUIRED)
pkg_check_modules(CAPTURE_HEADERS REQUIRED gio-2.0 libpipewire-0.3)

add_library(vreditor SHARED src/vreditor.cpp src/capture.cpp src/gamepad.cpp)
target_include_directories(vreditor PRIVATE
  "${UNITY_PLUGINAPI_DIR}"
  "${CMAKE_CURRENT_SOURCE_DIR}/third_party/openvr"
  "${VULKAN_INCLUDE_DIR}"
  ${CAPTURE_HEADERS_INCLUDE_DIRS})
# Link by -l so DT_NEEDED is the bare name (libopenvr_api.so has no SONAME); resolved via $ORIGIN.
target_link_directories(vreditor PRIVATE "${PLUGIN_DIR}")
target_link_libraries(vreditor PRIVATE openvr_api pthread dl)
target_compile_options(vreditor PRIVATE -Wall -Wextra -Wno-unused-parameter -fvisibility=hidden)
target_link_options(vreditor PRIVATE -Wl,--no-undefined)
set_target_properties(vreditor PROPERTIES
  BUILD_WITH_INSTALL_RPATH TRUE
  INSTALL_RPATH "$ORIGIN")
