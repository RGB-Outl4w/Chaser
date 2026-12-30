using System;
using System.IO;
using System.Linq;

namespace Chaser
{
    // Only explicit choices carry these local keys. A previous profile that
    // happens to look like a tier must never start adapting on its own.
    internal static class Universal
    {
        const string TierKey="UniversalPreset", PathKey="UniversalRenderer";
        const string OriginalKey="OriginalPreset";

        // Limit the preset to graphics and its dependencies. Display, stream
        // and VRAM limits, controls, caches and personal effects stay intact.
        static readonly string[] Managed={
            "Cap","Upscaler","Scale","Model","Ray","Texture","Aniso","FullDetail","ProDetail",
            "Reflex","Generation","Reconstruct","RawReflections","Warp","GpuTrial","Adaptive",
            "Surface","MipBias","DrivingDetail","Pacing"
        };
        static readonly Bag Baseline=Profiles.Defaults();

        // A category label only. Exact names of existing exports are never
        // a capability check, a consent record or a preset to auto-apply.
        internal static bool Optimized(Bag b)
        {
            if(b.Get("Generation")!="3x")return false;
            switch(b.Get("Name").Replace('×','x'))
            {
                case "RTX 5060 Headroom 3x":
                case "RTX 5060 Balanced 3x":
                case "RTX 5060 Selective 3x":return true;
                default:return false;
            }
        }

        // Old 1080p recipes remain selectable, but a pre-existing custom
        // profile matching a recipe by coincidence is not an explicit choice.
        internal static Bag Original(Bag source,string tier,Gpu gpu)
        {
            var next=Profiles.ForCard(source,tier,gpu);
            next[OriginalKey]=tier;
            return next;
        }
        internal static string OriginalTier(Bag b,Gpu gpu)
        {
            string key=b.Get(OriginalKey);
            return Profiles.Presets.Contains(key) && Profiles.CardTier(b,gpu)==key?key:"Custom";
        }

        internal static bool Capable(Gpu gpu)=>gpu!=null && gpu.Supported && gpu.Shader>=0x66;

        static string PathFor(Bag source,string tier,Gpu gpu)
        {
            if(!Capable(gpu))return "game";
            string path=!gpu.Rtx?"game":Generation.OlderRtx(gpu)?"auto":"M";
            // Base the choice on static capacity, never the transient budget.
            // Retain manual card limits and run the real budget checks at play.
            if(tier!="Performance" && gpu.Dxr>=11 && gpu.Uma==0 &&
                gpu.Vram>=7680*Space.MiB && source.Number("Card",8192)>=7680)path+="+RT";
            return path;
        }

        static Bag Build(Bag source,string tier,string path)
        {
            var next=source.Copy();
            PortWatch.Leave(next);
            foreach(string k in Managed)next[k]=Baseline[k];
            next.Remove(OriginalKey);
            next[TierKey]=tier;
            next[PathKey]=path;
            next["Ray"]=path.EndsWith("+RT",StringComparison.Ordinal)?"hardware":"off";
            if(path.StartsWith("game",StringComparison.Ordinal))
            {
                next["Upscaler"]="off";
                next["Reflex"]="off";
            }
            else
            {
                if(path.StartsWith("auto",StringComparison.Ordinal))next["Model"]="auto";
                next["Scale"]=tier=="Performance"?"balanced":tier=="Quality"?"ultra":"quality";
            }
            if(tier=="Performance")next["Texture"]="1";
            if(tier=="Quality")next["Aniso"]="1";
            return next;
        }
        // A new installation keeps the old first-run values until discovery.
        internal static Bag Initial()=>Build(Baseline,"Balanced","M+RT");

        internal static Bag Choose(Bag source,string tier,Gpu gpu)
        {
            if(!Profiles.Presets.Contains(tier))throw new InvalidDataException("badFile");
            return Build(source,tier,PathFor(source,tier,gpu));
        }

        internal static string Selected(Bag b)
        {
            // Even stale tier metadata must never adapt a tester's renderer.
            if(PortWatch.Marked(b))return "";
            string key=b.Get(TierKey),path=b.Get(PathKey);
            if(!Profiles.Presets.Contains(key) || !(path=="game" || path=="auto" || path=="M" ||
                (key!="Performance" && (path=="game+RT" || path=="auto+RT" || path=="M+RT"))))return "";
            var expected=Build(b,key,path);
            return Managed.All(k=>b.Get(k)==expected[k])?key:"";
        }
        internal static void Clear(Bag b){b.Remove(TierKey);b.Remove(PathKey);}
        internal static Bag Resolve(Bag b,Gpu gpu)
        {
            string tier=Selected(b);
            if(tier=="")return b;
            string path=PathFor(b,tier,gpu);
            return b[PathKey]==path?b:Build(b,tier,path);
        }
        internal static bool Effective(Bag b,Gpu gpu)
        {
            string tier=Selected(b);
            return tier!="" && Capable(gpu) && b[PathKey]==PathFor(b,tier,gpu);
        }
        internal static bool Separate(Bag saved,Bag proposal)=>
            proposal.SeparateDraft || (PortWatch.Active(proposal) && !PortWatch.Active(saved)) ||
            (Selected(saved)=="" && proposal.ContainsKey(TierKey) &&
                (!saved.ContainsKey(TierKey) || Selected(proposal)!="")) ||
            (proposal.ContainsKey(OriginalKey) && !saved.ContainsKey(OriginalKey));
    }
}
