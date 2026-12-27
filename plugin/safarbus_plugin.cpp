// SafarBus telemetry plugin - step 4: live shared memory + pause-aware CSV recorder.
// Original code. Uses only the public SCS Telemetry SDK headers.
#define _CRT_SECURE_NO_WARNINGS
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <scs/scssdk_telemetry.h>
#include <scs/scssdk_telemetry_event.h>
#include <scs/scssdk_telemetry_channel.h>
#include <scs/eurotrucks2/scssdk_telemetry_eut2.h>
#include <scs/common/scssdk_telemetry_truck_common_channels.h>
#include <scs/common/scssdk_telemetry_common_channels.h>

using sclock = std::chrono::steady_clock;

// Layout read by the companion app (offsets must match companion/MainForm.cs).
struct SharedData {
    uint32_t magic;      // 0   'SBUS' = 0x53425553
    uint32_t version;    // 4   1
    uint32_t seq;        // 8   increments on every publish
    uint32_t paused;     // 12  1 = game paused / not running
    float speed;         // 16  m/s (negative = reverse)
    float lin[3];        // 20  m/s^2 vehicle space
    float ang[3];        // 32  rad/s^2 vehicle space
    float nav_distance;  // 44  meters to destination (0 = no route)
    float nav_time;      // 48  seconds, route advisor ETA
    float nav_limit;     // 52  speed limit from route advisor
    uint32_t game_time;  // 56  in-game minutes
    uint32_t reserved;   // 60
    double pos[3];       // 64  world position x,y,z (meters)
    float heading;       // 88  world heading
    uint32_t reserved2;  // 92
    float throttle;      // 96  input 0..1
    float brake;         // 100 input 0..1
    float steer;         // 104 input -1..1
    float angvel[3];     // 108 vehicle space angular velocity, rotations per second
    uint32_t reserved3;  // 120
    uint32_t reserved4;  // 124
};
static_assert(sizeof(SharedData) == 128, "SharedData must be 128 bytes");

static scs_log_t g_log = nullptr;
static float g_speed = 0.0f;
static scs_value_fvector_t g_lin = {0, 0, 0};
static scs_value_fvector_t g_ang = {0, 0, 0};
static bool g_paused = false;
static float g_nav_distance = 0.0f;
static float g_nav_time = 0.0f;
static float g_nav_limit = 0.0f;
static uint32_t g_game_time = 0;
static double g_pos[3] = {0.0, 0.0, 0.0};
static float g_heading = 0.0f;
static float g_throttle = 0.0f;
static float g_brake = 0.0f;
static float g_steer = 0.0f;
static scs_value_fvector_t g_angvel = {0.0f, 0.0f, 0.0f};
static FILE *g_csv = nullptr;
static HANDLE g_map = nullptr;
static SharedData *g_shared = nullptr;
static sclock::time_point g_start = sclock::now();
static sclock::time_point g_last_sample = sclock::now();
static sclock::time_point g_last_flush = sclock::now();

static void log_message(const char *text)
{
    if (g_log) {
        g_log(SCS_LOG_TYPE_message, text);
    }
}

static void publish()
{
    if (!g_shared) {
        return;
    }
    g_shared->paused = g_paused ? 1u : 0u;
    g_shared->speed = g_speed;
    g_shared->lin[0] = g_lin.x;
    g_shared->lin[1] = g_lin.y;
    g_shared->lin[2] = g_lin.z;
    g_shared->ang[0] = g_ang.x;
    g_shared->ang[1] = g_ang.y;
    g_shared->ang[2] = g_ang.z;
    g_shared->nav_distance = g_nav_distance;
    g_shared->nav_time = g_nav_time;
    g_shared->nav_limit = g_nav_limit;
    g_shared->game_time = g_game_time;
    g_shared->pos[0] = g_pos[0];
    g_shared->pos[1] = g_pos[1];
    g_shared->pos[2] = g_pos[2];
    g_shared->heading = g_heading;
    g_shared->throttle = g_throttle;
    g_shared->brake = g_brake;
    g_shared->steer = g_steer;
    g_shared->angvel[0] = g_angvel.x;
    g_shared->angvel[1] = g_angvel.y;
    g_shared->angvel[2] = g_angvel.z;
    g_shared->seq += 1;
}

SCSAPI_VOID on_speed(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    g_speed = (value && value->type == SCS_VALUE_TYPE_float) ? value->value_float.value : 0.0f;
}

SCSAPI_VOID on_lin(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    if (value && value->type == SCS_VALUE_TYPE_fvector) {
        g_lin = value->value_fvector;
    } else {
        g_lin = {0, 0, 0};
    }
}

SCSAPI_VOID on_ang(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    if (value && value->type == SCS_VALUE_TYPE_fvector) {
        g_ang = value->value_fvector;
    } else {
        g_ang = {0, 0, 0};
    }
}

SCSAPI_VOID on_nav_distance(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    g_nav_distance = (value && value->type == SCS_VALUE_TYPE_float) ? value->value_float.value : 0.0f;
}

SCSAPI_VOID on_nav_time(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    g_nav_time = (value && value->type == SCS_VALUE_TYPE_float) ? value->value_float.value : 0.0f;
}

SCSAPI_VOID on_nav_limit(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    g_nav_limit = (value && value->type == SCS_VALUE_TYPE_float) ? value->value_float.value : 0.0f;
}

SCSAPI_VOID on_game_time(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    g_game_time = (value && value->type == SCS_VALUE_TYPE_u32) ? value->value_u32.value : 0u;
}

SCSAPI_VOID on_throttle(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    g_throttle = (value && value->type == SCS_VALUE_TYPE_float) ? value->value_float.value : 0.0f;
}

SCSAPI_VOID on_brake(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    g_brake = (value && value->type == SCS_VALUE_TYPE_float) ? value->value_float.value : 0.0f;
}

SCSAPI_VOID on_steer(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    g_steer = (value && value->type == SCS_VALUE_TYPE_float) ? value->value_float.value : 0.0f;
}

SCSAPI_VOID on_angvel(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    if (value && value->type == SCS_VALUE_TYPE_fvector)
    {
        g_angvel = value->value_fvector;
    }
}

SCSAPI_VOID on_placement(const scs_string_t, const scs_u32_t, const scs_value_t *const value, const scs_context_t)
{
    if (value && value->type == SCS_VALUE_TYPE_dplacement)
    {
        g_pos[0] = value->value_dplacement.position.x;
        g_pos[1] = value->value_dplacement.position.y;
        g_pos[2] = value->value_dplacement.position.z;
        g_heading = value->value_dplacement.orientation.heading;
    }
}

SCSAPI_VOID on_pause_state(const scs_event_t event, const void *const, const scs_context_t)
{
    g_paused = (event == SCS_TELEMETRY_EVENT_paused);
    publish();
}

SCSAPI_VOID on_frame_end(const scs_event_t, const void *const, const scs_context_t)
{
    publish();

    if (g_paused || !g_csv) {
        return;
    }
    const auto now = sclock::now();
    if (now - g_last_sample < std::chrono::milliseconds(100)) {
        return;
    }
    g_last_sample = now;

    const long long ms = (long long)std::chrono::duration_cast<std::chrono::milliseconds>(now - g_start).count();
    std::fprintf(g_csv, "%lld,%.3f,%.3f,%.3f,%.3f,%.4f,%.4f,%.4f\n",
        ms, g_speed, g_lin.x, g_lin.y, g_lin.z, g_ang.x, g_ang.y, g_ang.z);

    if (now - g_last_flush > std::chrono::seconds(2)) {
        std::fflush(g_csv);
        g_last_flush = now;
    }
}

static void check(const char *what, scs_result_t r)
{
    if (r != SCS_RESULT_ok) {
        char buf[160];
        std::snprintf(buf, sizeof(buf), "[SafarBus] register failed: %s (result=%d)", what, (int)r);
        log_message(buf);
    }
}

SCSAPI_RESULT scs_telemetry_init(const scs_u32_t version, const scs_telemetry_init_params_t *const params)
{
    if (version != SCS_TELEMETRY_VERSION_1_01) {
        return SCS_RESULT_unsupported;
    }

    const scs_telemetry_init_params_v101_t *const p =
        static_cast<const scs_telemetry_init_params_v101_t *>(params);
    g_log = p->common.log;

    char buf[320];
    std::snprintf(buf, sizeof(buf),
        "[SafarBus] plugin loaded. game_id=%s game_version=%u.%u telemetry_api=%u.%u",
        p->common.game_id,
        (unsigned)(p->common.game_version >> 16), (unsigned)(p->common.game_version & 0xFFFF),
        (unsigned)(version >> 16), (unsigned)(version & 0xFFFF));
    log_message(buf);

    const char *home = std::getenv("USERPROFILE");
    if (home) {
        const std::string path = std::string(home) + "\\Documents\\Euro Truck Simulator 2\\safarbus_telemetry.csv";
        g_csv = std::fopen(path.c_str(), "w");
        if (g_csv) {
            std::fprintf(g_csv, "t_ms,speed_mps,lin_x,lin_y,lin_z,ang_x,ang_y,ang_z\n");
            std::snprintf(buf, sizeof(buf), "[SafarBus] recording to %s", path.c_str());
            log_message(buf);
        } else {
            log_message("[SafarBus] could not open CSV file for writing");
        }
    }
    g_start = sclock::now();

    g_map = CreateFileMappingA(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, (DWORD)sizeof(SharedData), "SafarBusTelemetry");
    if (g_map) {
        g_shared = static_cast<SharedData *>(MapViewOfFile(g_map, FILE_MAP_WRITE, 0, 0, sizeof(SharedData)));
    }
    if (g_shared) {
        std::memset(g_shared, 0, sizeof(SharedData));
        g_shared->magic = 0x53425553u;
        g_shared->version = 1u;
        g_shared->paused = 1u;
        log_message("[SafarBus] shared memory 'SafarBusTelemetry' ready");
    } else {
        log_message("[SafarBus] could not create shared memory");
    }

    check("frame_end", p->register_for_event(SCS_TELEMETRY_EVENT_frame_end, on_frame_end, nullptr));
    check("paused", p->register_for_event(SCS_TELEMETRY_EVENT_paused, on_pause_state, nullptr));
    check("started", p->register_for_event(SCS_TELEMETRY_EVENT_started, on_pause_state, nullptr));
    check("speed", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_speed, SCS_U32_NIL,
        SCS_VALUE_TYPE_float, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_speed, nullptr));
    check("linear acceleration", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_local_linear_acceleration, SCS_U32_NIL,
        SCS_VALUE_TYPE_fvector, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_lin, nullptr));
    check("angular acceleration", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_local_angular_acceleration, SCS_U32_NIL,
        SCS_VALUE_TYPE_fvector, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_ang, nullptr));

    check("navigation distance", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_navigation_distance, SCS_U32_NIL,
        SCS_VALUE_TYPE_float, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_nav_distance, nullptr));
    check("navigation time", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_navigation_time, SCS_U32_NIL,
        SCS_VALUE_TYPE_float, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_nav_time, nullptr));
    check("navigation speed limit", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_navigation_speed_limit, SCS_U32_NIL,
        SCS_VALUE_TYPE_float, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_nav_limit, nullptr));
    check("game time", p->register_for_channel(SCS_TELEMETRY_CHANNEL_game_time, SCS_U32_NIL,
        SCS_VALUE_TYPE_u32, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_game_time, nullptr));
    check("truck placement", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_world_placement, SCS_U32_NIL,
        SCS_VALUE_TYPE_dplacement, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_placement, nullptr));
    check("input throttle", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_input_throttle, SCS_U32_NIL,
        SCS_VALUE_TYPE_float, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_throttle, nullptr));
    check("input brake", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_input_brake, SCS_U32_NIL,
        SCS_VALUE_TYPE_float, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_brake, nullptr));
    check("input steering", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_input_steering, SCS_U32_NIL,
        SCS_VALUE_TYPE_float, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_steer, nullptr));
    check("angular velocity", p->register_for_channel(SCS_TELEMETRY_TRUCK_CHANNEL_local_angular_velocity, SCS_U32_NIL,
        SCS_VALUE_TYPE_fvector, SCS_TELEMETRY_CHANNEL_FLAG_each_frame, on_angvel, nullptr));

    return SCS_RESULT_ok;
}

SCSAPI_VOID scs_telemetry_shutdown(void)
{
    if (g_shared) {
        g_shared->paused = 1u;
        g_shared->seq += 1;
        UnmapViewOfFile(g_shared);
        g_shared = nullptr;
    }
    if (g_map) {
        CloseHandle(g_map);
        g_map = nullptr;
    }
    if (g_csv) {
        std::fclose(g_csv);
        g_csv = nullptr;
    }
    log_message("[SafarBus] plugin unloaded.");
    g_log = nullptr;
}

#pragma comment(linker, "/EXPORT:scs_telemetry_init")
#pragma comment(linker, "/EXPORT:scs_telemetry_shutdown")
