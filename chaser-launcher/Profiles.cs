using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Chaser
{
    internal sealed class Option
    {
        public readonly string Group, Key, Variable;
        public readonly string[] Values;
        public Option(string group, string key, string options, string variable = null)
        {
            Group = group; Key = key; Variable = variable; Values = options.Split('|');
        }
        public bool NewControl => Group=="detail" || Group=="driver" || Key=="RawReflections" || Key=="RrGaps" || Key=="RrPreset" || Key=="Pacing";
        public string Reason(Bag b)
        {
            if ((Key=="FullDetail" || Key=="ProDetail") && b.Get("Ray")!="hardware")return "needsHardwareRt";
            if ((Key=="RrGaps" || Key=="RrPreset" || Key=="RawReflections") && !b.On("Reconstruct"))return "needsRr";
            if (Key=="DriverCache" && b.Get("GpuTrial")=="dxcache")return "cacheTrialFirst";
            if (Key=="ReplayDrawn" && b.On("FullPrecompile"))return "replayNeedsLazy";
            if (Key=="Forecast" && !Profiles.ForecastAllowed(b))return "forecastNeedsAuto";
            if (Key=="LeanPreload" && !b.On("FullPrecompile"))return "needsFull";
            if (Key=="Scale" && b.Get("Upscaler")=="off")return "requiresUpscaler";
            if ((Key=="Model" || Key=="Sharpen" || Key=="Filter") && b.Get("Upscaler")!="dlss")return "requiresDlss";
            if ((Key == "White" || Key == "Nits") && !b.On("Hdr")) return "requiresHdr";
            return "";
        }
    }

    internal static class Profiles
    {
        public static string Aspect(string size)
        {
            var parts=size.Split('x');
            if(parts.Length!=2 || !int.TryParse(parts[0],out int w) || !int.TryParse(parts[1],out int h) ||
                w<=0 || h<=0 || w>2560 || h>1440)return "";
            if(9*w==16*h)return "16:9";
            if(10*w==16*h)return "16:10";
            if(27*w==64*h)return "21:9";
            if(2*w==3*h)return "3:2";
            if(3*w==4*h)return "4:3";
            return "";
        }

        public static readonly string[] Presets = { "Performance", "Balanced", "Quality" };
        internal const string LegacyFrontier = "Rdr2";
        public static readonly string[] Layouts = { "Hybrid", "Standard", "Frontier", "Stock" };
        public static readonly Option[] Options = {
            new Option("screen","Output","1920x1080|2560x1440|1664x936|1600x900|1280x720|1920x1200|1680x1050|1440x900|1280x800|2560x1080|2160x1440|1600x1200|1440x1080|1280x960","LARP_RESOLUTION"),
            new Option("screen","Mode","windowed|borderless","LARP_DISPLAY_MODE"),
            new Option("screen","Cap","30|40|60","LARP_FRAME_RATE"),
            new Option("screen","Vsync","0|1","LARP_VSYNC"),
            new Option("screen","Hdr","0|1","LARP_HDR"),
            new Option("screen","White","150|80|100|120|200|250|300|400|500","LARP_HDR_PAPER_WHITE"),
            new Option("screen","Nits","auto|400|600|800|1000|1200|1500|2000|4000","LARP_HDR_MAX_NITS"),
            new Option("image","Upscaler","dlss|off|fsr","LARP_UPSCALER"),
            new Option("image","Scale","quality|balanced|ultra|near90|native|performance"),
            new Option("image","Model","M|K|L|auto|J","LARP_DLSS_PRESET"),
            new Option("image","Ray","hardware|off","LARP_RT"),
            new Option("image","Texture","0|1|2","LARP_TEXTURE_DETAIL"),
            new Option("image","Sharpen","auto|0|0.1|0.2|0.3|0.4|0.5|0.6|0.7|0.8|0.9|1","LARP_SHARPENING"),
            new Option("image","Filter","auto|rcas|cas","LARP_SHARPENER"),
            new Option("image","Focus","0|1|auto","LARP_DEPTH_OF_FIELD"),
            new Option("image","Blur","auto|1|0","CHASER_MOTION_BLUR"),
            new Option("image","Vignette","auto|1|0","LARP_VIGNETTE"),
            new Option("image","Haze","auto|1|0","LARP_HEAT_HAZE"),
            new Option("detail","Surface","auto|off|soft|sharp","LARP_SECONDARY_MIP_BIAS"),
            new Option("detail","Aniso","auto|0|1","LARP_ANISO_16"),
            new Option("detail","ProDetail","0|1","CHASER_PRO_DETAIL"),
            new Option("detail","FullDetail","auto|0|1","LARP_FULL_REFLECTIONS"),
            new Option("detail","Tint","auto|0|25|50|75|100","LARP_COLOR_FILTER"),
            new Option("detail","Letterbox","0|1"),
            new Option("latency","Pacing","auto|1|0","LARP_FRAME_PACING"),
            new Option("latency","Reflex","on|off|boost","LARP_REFLEX"),
            new Option("tuning","Workers","3|1|2|4|warm","LARP_PIPELINE_WORKERS"),
            new Option("tuning","Stream","auto|2048|2560|3072|3584|3977"),
            new Option("tuning","Card","auto|4096|5120|6144|6656|7168|8192"),
            new Option("tuning","Cache","8|2|4|6","LARP_DSTORAGE_CACHE_GB"),
            new Option("tuning","Skip","1|0"),
            new Option("lab","Adaptive","off|observe|assist"),
            new Option("lab","DrivingDetail","auto|soft|off","LARP_STREAM_SPEED_RULE"),
            new Option("lab","GpuTrial","off|compact|indirect|rtguard|dxcache"),
            new Option("screen","Panel","0|1"),
            new Option("latency","Generation",Generation.ModeList),
            new Option("latency","Warp","0|1"),
            new Option("latency","WarpReach","1.9|1.0|1.5|2.5|3.0|4.0"),
            new Option("image","Reconstruct","0|1"),
            new Option("image","RrPreset","auto|D|E|F","LARP_RR_PRESET"),
            new Option("image","RawReflections","0|1"),
            new Option("image","RrGaps","default|plain|hold1|hold2"),
            new Option("driver","DriverCache","off|pressure|warm"),
            new Option("driver","Background","0|1"),
            new Option("world","DrawScale","auto|0.25|0.5|0.75|0.9|1.0|1.25|1.5","LARP_DRAW_SCALE"),
            new Option("world","CrowdDensity","auto|0.0|0.25|0.5|0.75|0.9|1.0|1.25|1.5","LARP_CROWD_DENSITY"),
            new Option("world","TrafficDensity","auto|0.0|0.25|0.5|0.75|0.9|1.0|1.25|1.5","LARP_TRAFFIC_DENSITY"),
            new Option("world","WeatherFix","0|1"),
            new Option("world","RainFix","0|1"),
            new Option("world","FirstPerson","auto|1|0","LARP_FIRST_PERSON"),
            new Option("world","AimVignette","auto|1|0","LARP_AIM_VIGNETTE"),
            new Option("world","DarkEdges","auto|1|0","LARP_DARK_EDGES"),
            new Option("tuning","MipBias","default|auto-soft|auto|-0.5|0.5"),
            new Option("tuning","KeptMips","64|0|32|128|256|cold"),
            new Option("tuning","AsyncCompute","auto|1|0","LARP_ASYNC_COMPUTE"),
            new Option("tuning","Subrender","auto|5|6|7|8","LARP_SUBRENDER_WORKERS"),
            new Option("lab","Dred","0|hw|1"),
            new Option("tuning","FullPrecompile","0|1"),
            new Option("tuning","DecodeRam","auto|repeat|0"),
            new Option("tuning","ReplayDrawn","0|1"),
            new Option("tuning","Forecast","off|cuts|siblings|both"),
            new Option("tuning","LeanPreload","0|1|recent|adaptive|predictive"),
            new Option("lab","CatchUp","0|1"),
            new Option("lab","SplitLighting","0|1"),
            new Option("lab","Queries","0|1","CHASER_QUERY_POOL"),
            new Option("lab","VectorReverb","0|1"),
            new Option("input","Layout",string.Join("|",Layouts)),
            new Option("input","Meters","off|simple|full","LARP_PERF_OVERLAY"),
            new Option("input","MenuKey","F10|F1|F2|F3|F11","LARP_SETTINGS_KEY"),
            new Option("input","CameraKey","F7|F1|F2|F3|F11","LARP_CAMERA_KEY"),
            new Option("input","MouseBatch","0|1","LARP_MOUSE_RAW_BATCH"),
            new Option("input","SteadyAudio","0|1"),
            new Option("input","PanelKey","auto|F9|F1|F2|F3|F4|F11|Insert|Home|End|PageUp|PageDown|Pause|ScrollLock|PrintScreen|off","LARP_PANEL_KEY"),
            new Option("input","ControllerOnly","0|1"),
            new Option("input","Throttle","0|150|300|500|750|1000"),
            new Option("input","SonySpeaker","0|1"),
            new Option("input","SonyInput","auto|native|off","LARP_DUALSENSE"),
            new Option("input","Prompts","auto|keys|xbox|playstation","LARP_PROMPTS"),
            new Option("input","Dead","0|5|10|15|20|25","CHASER_PAD_DEADZONE"),
            new Option("input","Vibration","100|75|50|25|0","CHASER_PAD_RUMBLE")
        };
        public static readonly Option[] Controls = {
            new Option("mouse","Sensitivity","0.135|0.05|0.075|0.1|0.12|0.15|0.18|0.2|0.25|0.3|0.5|1"),
            new Option("mouse","AimSensitivity","0.0015|0.0005|0.0008|0.001|0.0012|0.0018|0.002|0.0025|0.003|0.004|0.006|0.01"),
            new Option("mouse","InvertY","0|1"),
            new Option("mouse","NativeAim","1|0"),
            new Option("mouse","MenuMouse","1|0"),
            new Option("mouse","KeyboardDriving","1|0"),
            new Option("mouse","VehicleAutoCenter","auto|on|off"),
            new Option("mouse","SprintMode","tap|hold|holda|click"),
            new Option("mouse","NativeActions","1|0"),
            new Option("mouse","WalkScale","0.3|0.1|0.2|0.4|0.5|0.6|0.7|0.8|0.9|1"),
            new Option("mouse","AircraftBumperYaw","0|1"),
            new Option("mouse","AircraftTenkeyless","0|1"),
            new Option("mouse","WheelWeaponSwitch","1|0")
        };
        public static readonly Dictionary<string,Bag> Builtins =
            Layouts.ToDictionary(k => k, k => {
                var layout=Bag.Parse(Files.Asset(k),true);
                // Old profiles keep their current W/S and A/D axes. Only explicit
                // complete pairs replace them. The new actions begin unbound.
                foreach(var key in new[]{"Walk","AircraftRollLeft","AircraftRollRight","AircraftFire",
                    "AircraftGear","AircraftPitchForward","AircraftPitchBack"})layout[key]="none";
                layout["WalkScale"]="0.3";
                layout["AircraftBumperYaw"]="0";
                layout["AircraftTenkeyless"]="0";
                return layout;
            });
        public static readonly string[] Actions = Builtins["Hybrid"].Keys.Where(k =>
            k != "Prompts" && !Controls.Any(o => o.Key == k)).ToArray();
        public static readonly string[] Single = { "Headlights", "QuickThrow", "SwitchShoulder", "Dive", "VehicleAim", "Handbrake", "AircraftYawLeft", "AircraftYawRight", "RightStickMouse", "Walk", "AircraftGear", "AircraftFire" };
        static readonly Regex Token = new Regex(@"^(?:[a-z0-9]|Mouse[1-5]|WheelUp|WheelDown|Backspace|Tab|Enter|[lr]?(?:Shift|Ctrl|Alt)|CapsLock|Esc|Space|PageUp|PageDown|End|Home|Left|Up|Right|Down|Insert|Delete|Num[0-9]|F(?:[1-9]|1[0-2])|Semicolon|Equals|Comma|Minus|Period|Slash|Grave|LBracket|Backslash|RBracket|Quote|0x[0-9a-f]{1,2})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public static string MapKey(Bag p, string key) => "bind." + p.Get("Layout") + "." + key;
        public static Bag Map(Bag p)
        {
            string layout = p.Get("Layout");
            var b = Builtins[layout].Copy();
            foreach (var key in b.Keys.ToArray()) b[key] = p.Get(MapKey(p,key), b[key]);
            b["Prompts"] = p.Get("Prompts");
            return b;
        }
        public static void SetBinding(Bag p, string key, string value)
        {
            string name = MapKey(p,key);
            if (Builtins[p.Get("Layout")][key] == value) p.Remove(name);
            else p[name] = value;
        }
        public static void ResetMap(Bag p)
        {
            foreach (var k in Builtins[p.Get("Layout")].Keys) p.Remove(MapKey(p,k));
        }
        public static bool ValidBinding(string key, string value)
        {
            var setting = Controls.FirstOrDefault(o => o.Key == key);
            if (setting != null)
            {
                if (key == "Sensitivity" || key == "AimSensitivity")
                    return double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)
                        && d >= 0.00001 && d <= 10;
                return setting.Values.Contains(value);
            }
            if (!Actions.Contains(key)) return false;
            if (value == "none") return true;
            var parts = Keys(value);
            return parts.Length <= (Single.Contains(key) ? 1 : 8) &&
                parts.All(x=>Token.IsMatch(x)) &&
                parts.Select(Bindings.Normal).Distinct().Count()==parts.Length &&
                parts.Select(Bindings.Normal).All(x=>x!="0X00" && x!="0XFF");
        }
        public static string[] Keys(string s) => s.Split(',').Select(t => t.Trim()).ToArray();

        public static bool ForecastAllowed(Bag b)=>!b.On("FullPrecompile") || b.Get("LeanPreload","0")=="0";
        public static bool Nonstandard(Bag b)=>b.Get("Scale")=="near90" || Options.Any(o=>
            (o.Group=="world" || (o.NewControl && o.Key!="Pacing") || o.Key=="MipBias" || o.Key=="KeptMips" || o.Key=="AsyncCompute" ||
             o.Key=="Subrender" || o.Key=="Dred" || o.Key=="ReplayDrawn" || o.Key=="Forecast" || o.Key=="DrivingDetail") && b.Get(o.Key,o.Values[0])!=o.Values[0]);
        public static Bag Defaults()
        {
            var b = new Bag();
            foreach (var o in Options) b[o.Key] = o.Values[0];
            return b;
        }
        public static Bag Preset(Bag source, string preset)
        {
            if (!Presets.Contains(preset)) throw new InvalidDataException("badFile");
            var result = source.Copy();
            Universal.Clear(result);
            PortWatch.Leave(result);
            foreach (var o in Options.Where(o => o.Group != "input" && o.Key != "Skip" && o.Key != "Cache" && o.Key != "Panel"))
                result[o.Key] = o.Values[0];
            result["Scale"] = preset == "Quality" ? "ultra" : preset == "Performance" ? "balanced" : "quality";
            return result;
        }
        // A selected adapter can change after importing a profile. Only adapt
        // the proposal. Leave saved settings alone until the user accepts.
        public static Bag ForCard(Bag source,string preset,Gpu gpu)
        {
            var next=Preset(source,preset);
            if(gpu==null || !gpu.Supported)return next;
            next=Hardware.ForAdapter(gpu,next);
            if(Generation.OlderRtx(gpu))next["Model"]="auto";
            if(!gpu.Rtx && preset!="Balanced")next["Upscaler"]="fsr";
            return next;
        }
        public static string CardTier(Bag profile,Gpu gpu)
        {
            foreach(var key in Presets)
                if(profile.Same(ForCard(profile,key,gpu)))return key;
            return "Custom";
        }
        public static string Classify(Bag profile)
        {
            string chosen=Universal.Selected(profile);
            if(chosen!="")return chosen;
            foreach (var preset in Presets)
                if (profile.Same(Preset(profile,preset))) return preset;
            return "Custom";
        }
        public static bool DlssOnlyScale(string scale)=>scale=="native" || scale=="near90";
        public static string Ratio(string scale)
        {
            switch (scale) {
                case "balanced": return "0.58";
                case "ultra": return "0.77";
                case "near90": return "0.9";
                case "native": return "1.0";
                case "performance": return "0.5";
                default: return "0.6666666666666666";
            }
        }
        // Normalize on read only. Inactive layouts also hold per-profile overrides.
        // Leave the original bytes and optimistic save stamp intact until a normal save.
        internal static void MigrateLayout(Bag profile)
        {
            if(profile.Get("Layout").Equals(LegacyFrontier,StringComparison.OrdinalIgnoreCase))
                profile["Layout"]="Frontier";
            const string prefix="bind."+LegacyFrontier+".";
            foreach(var key in profile.Keys.Where(k=>k.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                string current="bind.Frontier."+key.Substring(prefix.Length);
                if(profile.ContainsKey(current) && profile[current]!=profile[key])
                    throw new InvalidDataException("invalidProfile");
                profile[current]=profile[key];
                profile.Remove(key);
            }
        }
        public static bool PortableKey(string key)
        {
            if (PortWatch.Metadata(key) || Options.Any(o => o.Key == key)) return true;
            var parts = key.Split('.');
            return parts.Length == 3 && parts[0] == "bind" && Layouts.Contains(parts[1])
                && (Actions.Contains(parts[2]) || Controls.Any(o => o.Key == parts[2]));
        }
        internal static string BindingName(string name)
        {
            var fields=name.Split('.');
            if(fields.Length!=3 || !fields[0].Equals("bind",StringComparison.OrdinalIgnoreCase) ||
                !Layouts.Contains(fields[1],StringComparer.OrdinalIgnoreCase))return null;
            return Actions.Concat(Controls.Select(o=>o.Key)).FirstOrDefault(k=>k.Equals(fields[2],StringComparison.OrdinalIgnoreCase));
        }
        public static readonly string[] Shortcuts={"PanelKey","MenuKey","CameraKey"};
        public static bool DuplicateShortcut(Bag b)=>Shortcuts.Select(k=>b.Get(k)).Distinct().Count()!=Shortcuts.Length;
        public static void Validate(Bag b)
        {
            bool tester=PortWatch.Active(b);
            if(!tester && b.Keys.Any(PortWatch.Metadata))throw new InvalidDataException("invalidProfile");
            foreach (Option o in Options)
                if (!(tester && o.Key=="Output") && !o.Values.Contains(b.Get(o.Key)))
                    throw new InvalidDataException("invalidProfile");
            if(DuplicateShortcut(b))throw new InvalidDataException("shortcutTaken");
            foreach(var pair in b)
                if(BindingName(pair.Key) is string name && !ValidBinding(name,pair.Value))
                    throw new InvalidDataException("invalidBinding");
            if (b.Get("Upscaler")=="fsr" && DlssOnlyScale(b.Get("Scale")))throw new InvalidDataException("invalidProfile");
            if (b.On("Hdr") && b.Number("Nits") > 0 && b.Number("White") > b.Number("Nits"))
                throw new InvalidDataException("hdrRange");
        }
        public static Bag Export(Bag profile)
        {
            Validate(profile);
            var b = new Bag { ["Format"] = "Chaser-1" };
            foreach (var p in profile.Where(p => PortableKey(p.Key))) b[p.Key] = p.Value;
            return b;
        }
        public static Bag Import(Bag file)
        {
            file=file.Copy();
            MigrateLayout(file);
            if (file.Get("Format") != "Chaser-1" || file.Keys.Any(k => k != "Format" && !PortableKey(k)))
                throw new InvalidDataException("invalidProfile");
            var b = Defaults();
            foreach (var p in file.Where(x => x.Key != "Format")) b[p.Key] = p.Value;
            Validate(b);
            return b;
        }
        public static bool UnmeasuredExtras(Bag b)=>b.On("Reconstruct") || b.On("Warp") || b.On("FullDetail") || b.On("ProDetail");
        // One reversible change at a time. Never guess the memory footprint
        // of optional SDKs or quietly change frame generation, RT or output.
        public static Bag Trim(Bag b,bool overBudget=false)
        {
            var result = b.Copy();
            if(b.On("RawReflections")){result["RawReflections"]="0";return result;}
            if(b.On("Reconstruct")){result["Reconstruct"]="0";return result;}
            if(b.On("Warp")){result["Warp"]="0";return result;}
            if(b.On("ProDetail")){result["ProDetail"]="0";return result;}
            if(b.On("FullDetail")){result["FullDetail"]="0";return result;}
            if(overBudget && b.Number("Texture")<2)
            {
                result["Texture"]=(b.Number("Texture")+1).ToString();
                return result;
            }
            if (b.Get("Upscaler") == "dlss" && (DlssOnlyScale(b.Get("Scale")) || b.Get("Scale")=="ultra")) result["Scale"] = "quality";
            else if (b.Get("Upscaler") == "dlss" && b.Get("Scale") == "quality") result["Scale"] = "balanced";
            else if (b.Number("Texture") < 2) result["Texture"] = (b.Number("Texture") + 1).ToString();
            else result["Stream"] = "2048";
            return result;
        }
    }
}
