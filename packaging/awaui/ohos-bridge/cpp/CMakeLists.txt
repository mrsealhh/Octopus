cmake_minimum_required(VERSION 3.16)
project(awaui_ohos_bridge LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(AWAUI_APP_SO "${CMAKE_CURRENT_SOURCE_DIR}/../../../libs/${OHOS_ARCH}/libAwAUIApp.so")

add_library(awaui_ohos_bridge SHARED
    awaui_ohos_bridge.cpp
)

target_link_libraries(awaui_ohos_bridge PUBLIC
    ace_napi.z
    ace_ndk.z
    native_window
    hilog_ndk.z
    dl
)

if(EXISTS "${AWAUI_APP_SO}")
    target_link_libraries(awaui_ohos_bridge PRIVATE "${AWAUI_APP_SO}")
endif()

if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/octopus_ohos_bridge.cmake")
    include(octopus_ohos_bridge.cmake)
endif()
