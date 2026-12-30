using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Chaser
{
    internal static class Experiments
    {
        // Stable numeric IDs for the local diagnostics format.
        internal static readonly string[] Modes={"off","compact","indirect","rtguard","dxcache"};
        internal static readonly string[] Variables={"","CHASER_COMPACT_HEAPS","CHASER_INDIRECT_POOL","CHASER_RT_LIFETIME","CHASER_EARLY_DXCACHE"};
        internal static int Id(Bag b)=>Array.IndexOf(Modes,b.Get("GpuTrial","off"));
        internal static bool Active(Bag b)=>Id(b)>0 || b.Get("Adaptive")=="assist";
        internal static bool NeedsNative(Bag b)=>Active(b) && (Id(b)!=4 || b.Get("Adaptive")=="assist");

        internal static string GpuReason(Gpu gpu,Bag b)
        {
            if(Id(b)==1 && (gpu==null || gpu.Uma!=0 || gpu.Vram<=0 || gpu.Vram>=10*Space.GiB))return "trialSmall";
            if(Id(b)==3 && (gpu==null || gpu.Dxr<11 || b.Get("Ray")!="hardware"))return "trialRay";
            if(Id(b)==4 && (gpu==null || gpu.Vendor!=0x10de))return "trialNvidia";
            return "";
        }
        internal static string Reason(Gpu gpu,Bag b)
        {
            if(!Active(b))return "";
            if(NeedsNative(b) && (b.Get("Cap")!="30" || Generation.Requested(b)))return "trialNative";
            if(b.Get("Adaptive")=="assist" && (Id(b)>0 || b.On("FullPrecompile")))return "trialSelective";
            return GpuReason(gpu,b);
        }

        // Resolve conflicts in favor of the experiment the player just
        // selected. The caller previews every change before editing a draft.
        internal static Bag Compatible(Gpu gpu,Bag choice,string key)
        {
            var next=choice.Copy();
            if(key=="Adaptive")
            {
                next["GpuTrial"]="off";
                next["FullPrecompile"]="0";
            }
            else
            {
                if(next.Get("Adaptive")=="assist")next["Adaptive"]="off";
                if(next.Get("GpuTrial")=="rtguard" && gpu!=null && gpu.Dxr>=11)next["Ray"]="hardware";
            }
            if(NeedsNative(next))
            {
                next["Generation"]="off";
                next["Cap"]="30";
            }
            return Reason(gpu,next)==""?next:null;
        }
    }

    // Keep at most one preceding healthy session and a two-session score.
    // Only the engine can turn a matching, fully registered base into work.
    internal sealed class AssistHistory
    {
        const int Limit=64;
        readonly Dictionary<string,int> current=new Dictionary<string,int>();
        readonly Dictionary<string,int> previous=new Dictionary<string,int>();
        string path,signature;
        public int Decision,Result,Demand,WorkerUs;
        public bool Healthy;
        static readonly Regex Outcome=new Regex(@"Chaser assist result state=([1-3]) worker_us=([0-9]{1,9})\s*$");
        static readonly Regex Request=new Regex(@"Chaser assist demand ready=([01])\s*$");
        static readonly Regex Wait=new Regex(@"Chaser assist wait ms=([1-4][0-9]) key=""([a-f0-9]{32})""\s*$");
        static readonly Regex Row=new Regex(@"\A([a-f0-9]{32}) ([1-4][0-9]) (0|[1-4][0-9])\z");
        static string Signature(Gpu gpu,Bag b)
        {
            // No names, paths, command lines or bindings in this private cache.
            string settings=string.Join("|",Profiles.Options.Where(o=>o.Group!="input" && !(o.NewControl && b.Get(o.Key,o.Values[0])==o.Values[0])).Select(o=>o.Key+"="+b.Get(o.Key)));
            string id="v1|"+gpu.Key+"|"+gpu.Driver+"|"+settings;
            using(var hash=SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(id))).Replace("-","");
        }
        public string Begin(string cache,Gpu gpu,Bag b,string warm)
        {
            signature=Signature(gpu,b);
            string file=Path.Combine(cache,"pipelines","chaser-assist-v1.txt");
            try
            {
                Files.PlainParents(Path.GetDirectoryName(file));
                string[] lines=Array.Empty<string>();
                if(File.Exists(file))
                {
                    Files.Plain(file);
                    if(new FileInfo(file).Length>4096)return "";
                    lines=File.ReadAllLines(file);
                    // Consume before launching. A crash or interrupted start cannot
                    // cause the same offer to repeat on the next launch.
                    Files.Write(file,signature+"\r\n");
                }
                path=file;
                if(lines.Length<2 || lines.Length>Limit+1 || lines[0]!=signature)return "";
                var reserved=new HashSet<string>(warm.Split(' '));
                string best="";
                int score=0;
                foreach(string line in lines.Skip(1))
                {
                    var m=Row.Match(line);
                    string key=m.Groups[1].Value;
                    if(!m.Success || previous.ContainsKey(key))
                    {
                        previous.Clear();
                        return "";
                    }
                    int ms=int.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture);
                    int repeat=int.Parse(m.Groups[3].Value,CultureInfo.InvariantCulture);
                    previous.Add(key,ms);
                    if(repeat>score && repeat<=ms && !reserved.Contains(key))
                    {
                        best=key;
                        score=repeat;
                    }
                }
                return best;
            }
            catch(Exception e) when(e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
            {
                path=null;
                return "";
            }
        }
        public void Observe(string line)
        {
            var decision=Regex.Match(line,@"Chaser assist decision code=(10|[1-9])\s*$");
            if(decision.Success){Decision=int.Parse(decision.Groups[1].Value,CultureInfo.InvariantCulture);return;}
            var outcome=Outcome.Match(line);
            if(outcome.Success && Result==0)
            {
                Result=int.Parse(outcome.Groups[1].Value,CultureInfo.InvariantCulture);
                WorkerUs=int.Parse(outcome.Groups[2].Value,CultureInfo.InvariantCulture);
                return;
            }
            var request=Request.Match(line);
            if(request.Success && Demand==0){Demand=request.Groups[1].Value=="1"?1:2;return;}
            var m=Wait.Match(line);
            if(!m.Success || path==null)return;
            string key=m.Groups[2].Value;
            if(!current.TryGetValue(key,out int ms) && current.Count>=256)return;
            current[key]=Math.Max(ms,int.Parse(m.Groups[1].Value,CultureInfo.InvariantCulture));
        }
        public void Save()
        {
            if(path==null || !Healthy || Decision==0)return;
            var rows=current.OrderByDescending(x=>x.Value).ThenBy(x=>x.Key,StringComparer.Ordinal).Take(Limit)
                .Select(x=>string.Format(CultureInfo.InvariantCulture,"{0} {1} {2}\r\n",x.Key,x.Value,
                    previous.TryGetValue(x.Key,out int ms)?Math.Min(ms,x.Value):0));
            Files.Write(path,signature+"\r\n"+string.Concat(rows));
        }
    }
}
