using System;
using System.Collections.Generic;

namespace Chaser
{
    // Keep comparisons out of the three stable tier IDs used by session history.
    internal static class MorePresets
    {
        internal static Dictionary<string,Bag> Choices(Gpu gpu,Bag draft)
        {
            var choices=new Dictionary<string,Bag>();
            if(gpu==null || !gpu.Supported || gpu.Shader<0x66)return choices;
            void Offer(string key,Bag b)
            {
                if(b==null || b.Same(draft) || Experiments.Reason(gpu,b)!="")return;
                if(Generation.ExtraReason(gpu,b)!="" || (Generation.Requested(b) && !Generation.Eligible(gpu,b)))return;
                if((!gpu.Rtx && (b["Upscaler"]=="dlss" || b["Reflex"]!="off")) ||
                   (gpu.Dxr<11 && b["Ray"]=="hardware"))return;
                choices.Add(key,b);
            }
            Bag baseline=Profiles.ForCard(draft,"Balanced",gpu);
            if(gpu.Dxr>=11)
            {
                var pro=baseline.Copy();
                pro["Ray"]="hardware";pro["FullDetail"]="1";pro["ProDetail"]="1";
                Offer("proDetail",pro);
            }
            if(gpu.Rtx)
            {
                var dlaa=baseline.Copy();
                dlaa["Scale"]="native";
                Offer("dlaa",dlaa);
                var quality=baseline.Copy();
                quality["Model"]="K";
                Offer("qualityK",quality);
            }
            var light=baseline.Copy();
            light["Ray"]="off";
            light["Upscaler"]="off";
            Offer("light",light);
            var fsr=light.Copy();
            fsr["Upscaler"]="fsr";
            Offer("fsrQuality",fsr);

            void Compare(string name,string key,string value)
            {
                var comparison=draft.Copy();
                comparison[key]=value;
                Offer(name,comparison);
            }
            string alternate=draft["Model"]=="M"?"K":"M";
            if(draft["Upscaler"]=="dlss")
            {
                if(gpu.Rtx)Compare("near90","Scale","near90");
                Compare("model"+alternate,"Model",alternate);
            }
            Compare("noFg","Generation","off");
            Compare("noRt","Ray","off");
            Compare("noQueries","Queries","0");
            if(draft["DecodeRam"]!="0")Compare("ram","DecodeRam","repeat");
            if(draft.Number("Texture")<2)
                Compare("vram","Texture",draft["Texture"]=="0"?"1":"2");
            foreach(var mode in new[]{"2x","xess","fsr"})
            {
                var next=draft.Copy();
                next["Generation"]=mode;
                Offer(mode,Generation.Compatible(gpu,next));
            }
            foreach(var mode in new[]{"compact","dxcache","assist"})
            {
                var next=draft.Copy();
                string key=mode=="assist"?"Adaptive":"GpuTrial";
                next[key]=mode;
                Offer(mode,Experiments.Compatible(gpu,next,key));
            }
            return choices;
        }
    }
}
