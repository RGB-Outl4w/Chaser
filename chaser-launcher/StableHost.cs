using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Chaser
{
    // These controls target a later host. Retain the profile fields for a
    // lossless upgrade and remove unsupported switches at the process boundary.
    internal static class StableHost
    {
        internal static bool TimedBenchmark => false;
        static readonly HashSet<string> Later = new HashSet<string>(
            ("ProDetail FullDetail Tint DrivingDetail MenuKey CameraKey MouseBatch PanelKey "+
             "Throttle SonySpeaker RawReflections RrGaps Letterbox Background DriverCache ReplayDrawn Forecast").Split(' '));
        internal static bool Supports(string key) => !Later.Contains(key);

        internal static void Filter(ProcessStartInfo plan)
        {
            foreach(var key in ("CHASER_BENCHMARK CHASER_COLD_MIPS CHASER_PRO_DETAIL LARP_ASI_HOST "+
                "LARP_AUDIO_MMCSS LARP_CAMERA_KEY LARP_COLOR_FILTER LARP_CUT_PSO_PRELOAD LARP_D3D12_BG_MODE "+
                "LARP_DISPLAY LARP_DRIVER_CACHE_WARM LARP_DS_SPEAKER LARP_FULL_REFLECTIONS "+
                "LARP_GAS_RISE_MS LARP_LAZY_DRAWN_REPLAY LARP_LOG_HITCH_DETAIL LARP_MOUSE_RAW_BATCH LARP_NO_LETTERBOX "+
                "LARP_PANEL_KEY LARP_RR_HOLD_FRAMES LARP_RR_MENU_PLAIN LARP_RR_RAW "+
                "LARP_SETTINGS_KEY LARP_STREAM_SPEED_RULE LARP_WARM_SIBLINGS LARP_WINDOW_MEMORY").Split(' '))
                plan.EnvironmentVariables.Remove(key);
        }
    }
}
