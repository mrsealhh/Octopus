// Pure AwAUI.HarmonyOS ArkUI XComponent / NAPI host bridge for Octopus Mobile (zero Avalonia.OpenHarmony).
#include <ace/xcomponent/native_interface_xcomponent.h>
#include <hilog/log.h>
#include <napi/native_api.h>
#include <cstdint>
#include <cstring>
#include <string>

#define LOG_TAG "OctopusAwAUI"
#define LOG_DOMAIN 0x0204

extern "C" {
int octopus_ohos_init(int pixelWidth, int pixelHeight, double density);
void octopus_ohos_shutdown(void);
int octopus_ohos_open_uri(const uint8_t* utf8Uri, int byteLength);
void octopus_ohos_notify_network_changed(void);

void awaui_ohos_surface_created(void* nativeWindow, int width, int height, double density);
void awaui_ohos_surface_changed(int width, int height, double density);
void awaui_ohos_surface_destroyed(void);
void awaui_ohos_lifecycle(int state);
int awaui_ohos_back_pressed(void);
void awaui_ohos_safe_area(double top, double right, double bottom, double left);
void awaui_ohos_drain_dispatcher(void);
}

static double g_density = 3.0;

static void OnSurfaceCreatedCB(OH_NativeXComponent* component, void* window) {
    uint64_t width = 1080;
    uint64_t height = 2340;
    if (component != nullptr) {
        OH_NativeXComponent_GetXComponentSize(component, window, &width, &height);
    }
    octopus_ohos_init(static_cast<int>(width), static_cast<int>(height), g_density);
    awaui_ohos_surface_created(window, static_cast<int>(width), static_cast<int>(height), g_density);
    OH_LOG_INFO(LOG_APP, "AwAUI surface created (%{public}llu x %{public}llu)",
                static_cast<unsigned long long>(width), static_cast<unsigned long long>(height));
}

static void OnSurfaceChangedCB(OH_NativeXComponent* component, void* window) {
    uint64_t width = 1080;
    uint64_t height = 2340;
    if (component != nullptr) {
        OH_NativeXComponent_GetXComponentSize(component, window, &width, &height);
    }
    awaui_ohos_surface_changed(static_cast<int>(width), static_cast<int>(height), g_density);
}

static void OnSurfaceDestroyedCB(OH_NativeXComponent* /*component*/, void* /*window*/) {
    awaui_ohos_surface_destroyed();
}

static void DispatchTouchEventCB(OH_NativeXComponent* /*component*/, void* /*window*/) {
    awaui_ohos_drain_dispatcher();
}

static OH_NativeXComponent_Callback g_xcomponentCallback = {
    OnSurfaceCreatedCB,
    OnSurfaceChangedCB,
    OnSurfaceDestroyedCB,
    DispatchTouchEventCB,
};

static napi_value NapiInit(napi_env env, napi_callback_info info) {
    size_t argc = 3;
    napi_value args[3] = {nullptr, nullptr, nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    int32_t width = 1080;
    int32_t height = 2340;
    double density = 3.0;
    if (argc >= 1) napi_get_value_int32(env, args[0], &width);
    if (argc >= 2) napi_get_value_int32(env, args[1], &height);
    if (argc >= 3) napi_get_value_double(env, args[2], &density);
    g_density = density > 0.0 ? density : 3.0;
    int ok = octopus_ohos_init(width, height, g_density);
    napi_value result = nullptr;
    napi_get_boolean(env, ok != 0, &result);
    return result;
}

static napi_value NapiSetLifecycle(napi_env env, napi_callback_info info) {
    size_t argc = 1;
    napi_value args[1] = {nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    int32_t state = 0;
    if (argc >= 1) napi_get_value_int32(env, args[0], &state);
    awaui_ohos_lifecycle(state);
    return nullptr;
}

static napi_value NapiBackPressed(napi_env env, napi_callback_info /*info*/) {
    int handled = awaui_ohos_back_pressed();
    napi_value result = nullptr;
    napi_get_boolean(env, handled != 0, &result);
    return result;
}

static napi_value NapiOpenUri(napi_env env, napi_callback_info info) {
    size_t argc = 1;
    napi_value args[1] = {nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    size_t len = 0;
    if (argc < 1 || napi_get_value_string_utf8(env, args[0], nullptr, 0, &len) != napi_ok || len == 0) {
        return nullptr;
    }
    std::string uri(len, '\0');
    napi_get_value_string_utf8(env, args[0], uri.data(), len + 1, &len);
    octopus_ohos_open_uri(reinterpret_cast<const uint8_t*>(uri.data()), static_cast<int>(len));
    return nullptr;
}

static napi_value NapiNotifyNetworkChanged(napi_env /*env*/, napi_callback_info /*info*/) {
    octopus_ohos_notify_network_changed();
    return nullptr;
}

static napi_value NapiShutdown(napi_env /*env*/, napi_callback_info /*info*/) {
    octopus_ohos_shutdown();
    return nullptr;
}

static napi_value InitModule(napi_env env, napi_value exports) {
    napi_property_descriptor desc[] = {
        {"init", nullptr, NapiInit, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"setLifecycle", nullptr, NapiSetLifecycle, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"backPressed", nullptr, NapiBackPressed, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"openUri", nullptr, NapiOpenUri, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"notifyNetworkChanged", nullptr, NapiNotifyNetworkChanged, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"shutdown", nullptr, NapiShutdown, nullptr, nullptr, nullptr, napi_default, nullptr},
    };
    napi_define_properties(env, exports, sizeof(desc) / sizeof(desc[0]), desc);

    napi_value exportInstance = nullptr;
    if (napi_get_named_property(env, exports, OH_NATIVE_XCOMPONENT_OBJ, &exportInstance) == napi_ok) {
        OH_NativeXComponent* xcomponent = nullptr;
        if (napi_unwrap(env, exportInstance, reinterpret_cast<void**>(&xcomponent)) == napi_ok && xcomponent != nullptr) {
            OH_NativeXComponent_RegisterCallback(xcomponent, &g_xcomponentCallback);
        }
    }
    return exports;
}

static napi_module g_module = {
    1,
    0,
    nullptr,
    InitModule,
    "awaui_ohos_bridge",
    nullptr,
    {0},
};

extern "C" __attribute__((constructor)) void RegisterAwAUIModule(void) {
    napi_module_register(&g_module);
}
