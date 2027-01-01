// A program with known call durations, for checking reconstructed calls against the truth.
// Build it with build.sh on macOS or Linux, or build.cmd on Windows.
#include <stdint.h>

#ifdef _WIN32
#include <windows.h>

static uint64_t now(void) {
    LARGE_INTEGER ticks, per_second;
    QueryPerformanceCounter(&ticks);
    QueryPerformanceFrequency(&per_second);
    // Convert whole seconds separately, so that the multiplication can't overflow.
    uint64_t t = (uint64_t)ticks.QuadPart, f = (uint64_t)per_second.QuadPart;
    return t / f * 1000000000u + t % f * 1000000000u / f;
}

static void rest(uint64_t ns) {
    // Sleep can return early, so sleep again until the time is up.
    uint64_t end = now() + ns;
    Sleep((DWORD)(ns / 1000000));
    while (now() < end) Sleep(1);
}
#else
#include <time.h>

static uint64_t now(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (uint64_t)t.tv_sec * 1000000000u + (uint64_t)t.tv_nsec;
}

static void rest(uint64_t ns) {
    struct timespec t = {0, (long)ns};
    nanosleep(&t, 0);
}
#endif

#ifdef _MSC_VER
#define CALL __declspec(noinline)
#else
#define CALL __attribute__((noinline))
#endif

volatile uint64_t sink;
#define MS 1000000ull

CALL void spin(uint64_t ns) { uint64_t end = now() + ns; while (now() < end) sink++; }
CALL void gap(uint64_t ns) { spin(ns); sink++; }
CALL void mixed_speed(uint64_t ns) { spin(ns); sink++; }    // 90 calls of 5 ms, 10 of 40 ms
CALL void mostly_sleeping(void) { spin(MS); rest(20 * MS); spin(MS); sink++; }  // 20 calls of 22 ms or more
CALL void two_call_sites(uint64_t ns) { spin(ns); sink++; } // 100 calls of 4 ms with no gap
CALL void one_call_site(uint64_t ns) { spin(ns); sink++; }  // 50 calls of 4 ms with no gap
CALL void very_short(uint64_t ns) { spin(ns); sink++; }     // 1000 calls of 0.3 ms
// 10 calls. The lines take 9 ms, 3 ms and 12 ms, and the last one doesn't use the CPU.
CALL void slow_and_fast_lines(void) {
    spin(9 * MS);
    spin(3 * MS);
    rest(12 * MS);
    sink++;
}

int main(int argc, char **argv) {
    (void)argv;
    if (argc > 1) { // Any argument makes it quick, for tests that don't check durations.
        for (int i = 0; i < 10; i++) { mixed_speed(5 * MS); gap(2 * MS); }
        for (int i = 0; i < 5; i++) { slow_and_fast_lines(); gap(2 * MS); }
        return 0;
    }
    for (int i = 0; i < 100; i++) { mixed_speed(i % 10 == 9 ? 40 * MS : 5 * MS); gap(2 * MS); }
    for (int i = 0; i < 20; i++) { mostly_sleeping(); gap(2 * MS); }
    for (int i = 0; i < 50; i++) { two_call_sites(4 * MS); two_call_sites(4 * MS); }
    gap(2 * MS);
    for (int i = 0; i < 50; i++) one_call_site(4 * MS);
    for (int i = 0; i < 1000; i++) { very_short(300000); gap(500000); }
    for (int i = 0; i < 10; i++) { slow_and_fast_lines(); gap(2 * MS); }
    return 0;
}
