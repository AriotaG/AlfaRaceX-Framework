/*
 * P0-3: exhaustive check of what an imported setting can still enable once
 * ARX_SAFE_BENCH_START has been applied. Each legacy slot is set alone to an
 * active value; the result is compared with the bench profile of an erased page.
 * Any slot that changes the bench configuration must be in the passive list
 * below. A feature added later and forgotten in arx_config_apply_bench_start
 * fails here. Host evidence only (CONFIRMED_BY_SOFTWARE_TEST).
 */
#include "arx/arx_config.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CHECK(x) do { if(!(x)){fprintf(stderr,"FAIL line %d: %s\n",__LINE__,#x);exit(1);} } while(0)

static uint16_t active_value(unsigned slot) {
    switch (slot) {
    case 4: return 5000u;   /* shift threshold rpm */
    case 17: return 150u;   /* launch torque threshold */
    case 19: return ARX_CFG_PEDAL_LIMITER;
    case 23: case 24: case 25: return 2u;
    case 28: return 3u;     /* pedal power */
    default: return 1u;
    }
}

static void bench_from(const uint16_t *slots, ArxRuntimeConfig *out) {
    CHECK(arx_config_import_legacy_slots(slots, out));
    arx_config_apply_bench_start(out);
}

int main(void) {
    uint16_t slots[ARX_CONFIG_LEGACY_SLOT_COUNT];
    for (unsigned i = 0; i < ARX_CONFIG_LEGACY_SLOT_COUNT; i++) slots[i] = 0xFFFFu;
    ArxRuntimeConfig baseline;
    bench_from(slots, &baseline);

    /* Bench baseline: no vehicle action, no automatic diagnostic polling. */
    CHECK(!baseline.diagnostics_enabled && !baseline.sgw_detection_enabled);
    CHECK(baseline.pedal_mode == ARX_CFG_PEDAL_DISABLED && baseline.pedal_power == 0);

    /*
     * Slots allowed to survive bench start (current candidate behaviour):
     *  2 led_strip, 4 shift threshold value, 5 ipc_my23 (cluster variant),
     * 15 diesel_profile, 17 launch threshold value, 18 seatbelt_alarm (QN10/QN18),
     * 30 sniffer (receive-only to USB), 31 elm327 bridge (QN17: forwards any
     * request from the USB host to the bus).
     */
    const unsigned allowed[] = {2u, 4u, 5u, 15u, 17u, 18u, 30u, 31u};
    unsigned survivors = 0;
    for (unsigned i = 0; i < ARX_CONFIG_LEGACY_SLOT_COUNT; i++) {
        /* Both an active value and an explicit 0: some defaults are already on. */
        int changed = 0;
        for (unsigned v = 0; v < 2u; v++) {
            uint16_t one[ARX_CONFIG_LEGACY_SLOT_COUNT];
            memcpy(one, slots, sizeof(one));
            one[i] = v ? active_value(i) : 0u;
            ArxRuntimeConfig bench;
            bench_from(one, &bench);
            if (memcmp(&bench, &baseline, sizeof(bench)) != 0) changed = 1;
        }
        if (!changed) continue;
        if (getenv("ARX_SWEEP_VERBOSE")) fprintf(stderr, "survivor %u\n", i);
        int ok = 0;
        for (unsigned k = 0; k < sizeof(allowed) / sizeof(allowed[0]); k++)
            if (allowed[k] == i) ok = 1;
        if (!ok) fprintf(stderr, "slot %u survives bench start\n", i);
        CHECK(ok);
        survivors++;
    }
    CHECK(survivors == sizeof(allowed) / sizeof(allowed[0]));

    /* Every slot active at once (a worst-case golden page): still no vehicle action. */
    uint16_t all[ARX_CONFIG_LEGACY_SLOT_COUNT];
    for (unsigned i = 0; i < ARX_CONFIG_LEGACY_SLOT_COUNT; i++) all[i] = active_value(i);
    ArxRuntimeConfig worst;
    bench_from(all, &worst);
    CHECK(!worst.immobilizer_enabled && !worst.smart_start_stop_enabled && !worst.shift_indicator_enabled);
    CHECK(!worst.route_messages_enabled && !worst.dyno_enabled && !worst.acc_virtual_pad_enabled);
    CHECK(!worst.front_brake_override_enabled && !worst.awd_control_enabled && !worst.clear_faults_enabled);
    CHECK(!worst.esc_tc_customizer_enabled && !worst.read_faults_enabled && !worst.regeneration_alert_enabled);
    CHECK(!worst.odometer_blink_mask_enabled && !worst.race_mask_enabled && !worst.park_mirror_enabled);
    CHECK(worst.acc_autostart_mode == 0 && worst.close_windows_mode == 0 && worst.open_windows_mode == 0);
    CHECK(!worst.has_virtual_pad_enabled && !worst.exhaust_flap_enabled && !worst.front_park_mute_enabled);
    CHECK(worst.pedal_mode == ARX_CFG_PEDAL_DISABLED && worst.pedal_power == 0);
    CHECK(!worst.diagnostics_enabled && !worst.sgw_detection_enabled && !worst.dynamic_shift_in_dynamic_enabled);

    /* Applying the profile twice is idempotent. */
    ArxRuntimeConfig twice = worst;
    arx_config_apply_bench_start(&twice);
    CHECK(memcmp(&twice, &worst, sizeof(twice)) == 0);
    puts("bench_start_sweep: PASS");
    return 0;
}
