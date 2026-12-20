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
        public string Reason(Bag b)
        {
            if (Key=="LeanPreload" && !b.On("FullPrecompile"))return "needsFull";
            if (Key=="Scale" && b.Get("Upscaler")=="off")return "requiresUpscaler";
            if ((Key=="Model" || Key=="Sharpen" || Key=="Filter") && b.Get("Upscaler")!="dlss")return "requiresDlss";
            if ((Key == "White" || Key == "Nits") && !b.On("Hdr")) return "requiresHdr";
            return "";
        }
    }

    internal static class Profiles
    {
        public static readonly string[] Presets = { "Performance", "Balanced", "Quality" };
        public static readonly string[] Layouts = { "Hybrid", "Standard", "Rdr2", "Stock" };
        public static readonly Option[] Options = {
            new Option("screen","Output","1920x1080|1280x720|1664x936|1680x1050|1920x1200|2560x1440","LARP_RESOLUTION"),
            new Option("screen","Mode","windowed|borderless","LARP_DISPLAY_MODE"),
            new Option("screen","Cap","30|40|60","LARP_FRAME_RATE"),
            new Option("screen","Vsync","0|1","LARP_VSYNC"),
            new Option("screen","Hdr","0|1","LARP_HDR"),
            new Option("screen","White","150|80|100|120|200|250|300|400|500","LARP_HDR_PAPER_WHITE"),
            new Option("screen","Nits","auto|400|600|800|1000|1200|1500|2000|4000","LARP_HDR_MAX_NITS"),
            new Option("image","Upscaler","dlss|off|fsr","LARP_UPSCALER"),
            new Option("image","Scale","quality|balanced|ultra|native|performance"),
            new Option("image","Model","M|K|L","LARP_DLSS_PRESET"),
            new Option("image","Ray","hardware|off","LARP_RT"),
            new Option("image","Texture","0|1|2","LARP_TEXTURE_DETAIL"),
            new Option("image","Sharpen","auto|0|0.1|0.2|0.3|0.4|0.5|0.6|0.7|0.8|0.9|1","LARP_SHARPENING"),
            new Option("image","Filter","auto|rcas|cas","LARP_SHARPENER"),
            new Option("image","Focus","0|1|auto","LARP_DEPTH_OF_FIELD"),
            new Option("image","Blur","auto|1|0","CHASER_MOTION_BLUR"),
            new Option("image","Vignette","auto|1|0","LARP_VIGNETTE"),
            new Option("image","Haze","auto|1|0","LARP_HEAT_HAZE"),
            new Option("latency","Reflex","on|off|boost","LARP_REFLEX"),
            new Option("tuning","Workers","3|1|2|4|warm","LARP_PIPELINE_WORKERS"),
            new Option("tuning","Stream","auto|2048|2560|3072|3584|3977"),
            new Option("tuning","Card","auto|4096|5120|6144|6656|7168|8192"),
            new Option("tuning","Cache","8|2|4|6","LARP_DSTORAGE_CACHE_GB"),
            new Option("tuning","Skip","1|0"),
            new Option("lab","Adaptive","off|observe|assist"),
            new Option("lab","GpuTrial","off|compact|indirect|rtguard|dxcache"),
            new Option("lab","Panel","0|1"),
            new Option("lab","Generation","off|2x|fsr|xess|opti|3x|4x|xess3|xess4"),
            new Option("lab","Warp","0|1"),
            new Option("lab","WarpReach","1.9|1.0|1.5|2.5|3.0|4.0"),
            new Option("lab","Reconstruct","0|1"),
            new Option("world","DrawScale","auto|0.25|0.5|0.75|0.9|1.0|1.25|1.5","LARP_DRAW_SCALE"),
            new Option("world","CrowdDensity","auto|0.0|0.25|0.5|0.75|0.9|1.0|1.25|1.5","LARP_CROWD_DENSITY"),
            new Option("world","TrafficDensity","auto|0.0|0.25|0.5|0.75|0.9|1.0|1.25|1.5","LARP_TRAFFIC_DENSITY"),
            new Option("world","WeatherFix","0|1"),
            new Option("world","RainFix","0|1"),
            new Option("world","FirstPerson","auto|1|0","LARP_FIRST_PERSON"),
            new Option("world","AimVignette","auto|1|0","LARP_AIM_VIGNETTE"),
            new Option("world","DarkEdges","auto|1|0","LARP_DARK_EDGES"),
            new Option("tuning","MipBias","default|auto-soft|auto|-0.5|0.5"),
            new Option("tuning","KeptMips","64|0|32|128|256"),
            new Option("tuning","AsyncCompute","auto|1|0","LARP_ASYNC_COMPUTE"),
            new Option("tuning","Subrender","auto|5|6|7|8","LARP_SUBRENDER_WORKERS"),
            new Option("lab","Dred","0|hw|1"),
            new Option("lab","FullPrecompile","0|1"),
            new Option("lab","DecodeRam","auto|repeat|0"),
            new Option("lab","LeanPreload","0|1|recent|adaptive|predictive"),
            new Option("lab","CatchUp","0|1"),
            new Option("lab","SplitLighting","0|1"),
            new Option("lab","Queries","0|1","CHASER_QUERY_POOL"),
            new Option("lab","VectorReverb","0|1"),
            new Option("input","Layout","Hybrid|Standard|Rdr2|Stock"),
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
            new Option("mouse","WheelWeaponSwitch","1|0")
        };
        public static readonly Dictionary<string,Bag> Builtins =
            Layouts.ToDictionary(k => k, k => Bag.Parse(Files.Asset(k),true));
        public static readonly string[] Actions = Builtins["Hybrid"].Keys.Where(k =>
            k != "Prompts" && !Controls.Any(o => o.Key == k)).ToArray();
        public static readonly string[] Single = { "Headlights", "QuickThrow", "SwitchShoulder", "Dive", "VehicleAim", "Handbrake", "AircraftYawLeft", "AircraftYawRight", "RightStickMouse" };
        static readonly Regex Token = new Regex(@"^(?:[a-z0-9]|Mouse[1-5]|WheelUp|WheelDown|Backspace|Tab|Enter|[lr]?(?:Shift|Ctrl|Alt)|CapsLock|Esc|Space|PageUp|PageDown|End|Home|Left|Up|Right|Down|Insert|Delete|Num[0-9]|F(?:[1-9]|1[0-2])|Semicolon|Equals|Comma|Minus|Period|Slash|Grave|LBracket|Backslash|RBracket|Quote|0x[0-9a-f]{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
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
                parts.Distinct(StringComparer.OrdinalIgnoreCase).Count() == parts.Length &&
                parts.All(x => Token.IsMatch(x) && !x.Equals("0x00",StringComparison.OrdinalIgnoreCase) && !x.Equals("0xff",StringComparison.OrdinalIgnoreCase));
        }
        public static string[] Keys(string s) => s.Split(',').Select(t => t.Trim()).ToArray();

        public static bool Nonstandard(Bag b)=>Options.Any(o=>
            (o.Group=="world" || o.Key=="MipBias" || o.Key=="KeptMips" || o.Key=="AsyncCompute" ||
             o.Key=="Subrender" || o.Key=="Dred") && b.Get(o.Key,o.Values[0])!=o.Values[0]);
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
            foreach (var preset in Presets)
                if (profile.Same(Preset(profile,preset))) return preset;
            return "Custom";
        }
        public static string Ratio(string scale)
        {
            switch (scale) {
                case "balanced": return "0.58";
                case "ultra": return "0.77";
                case "native": return "1.0";
                case "performance": return "0.5";
                default: return "0.6666666666666666";
            }
        }
        public static bool PortableKey(string key)
        {
            if (Options.Any(o => o.Key == key)) return true;
            var parts = key.Split('.');
            return parts.Length == 3 && parts[0] == "bind" && Layouts.Contains(parts[1])
                && (Actions.Contains(parts[2]) || Controls.Any(o => o.Key == parts[2]));
        }
        public static void Validate(Bag b)
        {
            foreach (Option o in Options)
                if (!o.Values.Contains(b.Get(o.Key))) throw new InvalidDataException("invalidProfile");
            foreach (var pair in b.Where(x => x.Key.StartsWith("bind.",StringComparison.Ordinal) && PortableKey(x.Key)))
                if (!ValidBinding(pair.Key.Split('.')[2],pair.Value)) throw new InvalidDataException("invalidBinding");
            if (b.Get("Upscaler")=="fsr" && b.Get("Scale")=="native")throw new InvalidDataException("invalidProfile");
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
            if (file.Get("Format") != "Chaser-1" || file.Keys.Any(k => k != "Format" && !PortableKey(k)))
                throw new InvalidDataException("invalidProfile");
            var b = Defaults();
            foreach (var p in file.Where(x => x.Key != "Format")) b[p.Key] = p.Value;
            Validate(b);
            return b;
        }
        public static Bag Trim(Bag b)
        {
            var result = b.Copy();
            if (b.Get("Upscaler") == "dlss" && new[]{"native","ultra"}.Contains(b.Get("Scale"))) result["Scale"] = "quality";
            else if (b.Get("Upscaler") == "dlss" && b.Get("Scale") == "quality") result["Scale"] = "balanced";
            else if (b.Number("Texture") < 2) result["Texture"] = (b.Number("Texture") + 1).ToString();
            else result["Stream"] = "2048";
            return result;
        }
    }
}
