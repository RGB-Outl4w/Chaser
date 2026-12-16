using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Chaser
{
    // Never persist stdout/stderr. Performance records are deliberately numeric.
    // Only the learning cache gets opaque pipeline IDs, outside diagnostics.
    internal sealed class Session
    {
        public readonly Stopwatch Clock=Stopwatch.StartNew();
        readonly int[] hist=new int[10002]; // 0.1 ms bins, last bin includes >= 1 s
        readonly Dictionary<string,int> waits=new Dictionary<string,int>();
        readonly Dictionary<string,long> notices=new Dictionary<string,long>();
        public string Stage="starting", FirstFailure="", RenderId="", Notice="";
        public int Done, Total, LastFrame, Stalls, WorstWait, PeakCard, Budget, Pressure, PeakRam, MaxPrep, StartupMs;
        public int RenderW, RenderH, OutputW, OutputH;
        public bool Ended, Idle, Suspended, Device, Dlss, Observer, Hdr, Reflex;
        long intervals, sumUs, over50, maximumUs, lastAlert;
        int alerts;
        static readonly Regex Warm = new Regex(@"Chaser startup stage=""(index|device|priority|warm|ready|done|history|bind|drain|finish)"" done=(\d{1,8}) total=(\d{1,8})");
        static readonly Regex Wait = new Regex(@"pipeline: stall on draw/dispatch ms=(\d{2,8}) kind=""(?:compute|graphics_depth|graphics_no_depth|quad_mask|bake)"".*\bkey=""([a-f0-9]{32})""\s*$");
        static readonly Regex Card = new Regex(@"card memory summary .*? card_mb=(\d{1,8}) budget_mb=(\d{1,8}) target_mb=(\d{1,8}).*?refused=(\d{1,10}) level=(\d{1,3})");
        static readonly Regex Frames = new Regex(@"Chaser present block first=(\d{1,9}) intervals_us=\[([0-9, ]{1,2000})\]");
        static readonly Regex Sizes = new Regex(@"upscaler=""([^""]{1,24})"".*?max_render=(\d{1,5})x(\d{1,5}) max_upscale=(\d{1,5})x(\d{1,5})");
        static readonly Regex Evaluated = new Regex(@"DLSS: first frame evaluated input=(\d{1,5})x(\d{1,5}) output=(\d{1,5})x(\d{1,5})");
        public static readonly string[] Fields = { "Schema","Duration","StartMs","Frames","AverageUs","P99Us","WorstUs","Over50","Waits","WorstWait",
            "PeakCard","Budget","Pressure","PeakRam","MaxPrep","RenderW","RenderH","OutputW","OutputH","Exit","Clean","Alerts","Observer","Dlss","Hdr","Reflex","Cap","Tier","Error","Unverified" };
        public static readonly string[] Failures = { "", "gpuLost","outOfMemory","shaderFailure","wrongGpu","wrongScale","unclean","noWindow","noDlss","hostFailure","badGame" };
        static int Num(Match m,int index) => int.Parse(m.Groups[index].Value,CultureInfo.InvariantCulture);
        public void Fail(string cause) { if (FirstFailure=="") FirstFailure=cause; }
        public void Notify(string kind,long seconds)
        {
            if (notices.TryGetValue(kind,out long last) && seconds-last<180) return;
            notices[kind]=seconds; Notice=kind; lastAlert=seconds; alerts++;
        }
        public string ActiveNotice => Clock.ElapsedMilliseconds/1000-lastAlert<15 ? Notice : "";
        public void Sample(int useMiB, long available, long commit)
        {
            lock(this)
            {
                PeakRam=Math.Max(PeakRam,useMiB);
                if (available>=0 && commit>=0 && (available<5100*Space.MiB || commit<9200*Space.MiB))
                    Notify("lowRam",Clock.ElapsedMilliseconds/1000);
            }
        }
        public void Observe(string line)
        {
            if (line==null || line.Length>16384) return;
            lock(this)
            {
                if (line.Contains(" ERROR ") && line.Contains("device removed")) Fail("gpuLost");
                else if (line.Contains("E_OUTOFMEMORY") || line.Contains("0x8007000E")) Fail("outOfMemory");
                else if (line.Contains("shader replacement refused") || line.Contains("shader replacement not used")) Fail("shaderFailure");
                else if (line.Contains("DLSS: a call failed")) Fail("noDlss");
                else if (line.Contains("Chaser render adapter luid="))
                {
                    var m=Regex.Match(line,@"Chaser render adapter luid=(\d+)");
                    if(m.Success) RenderId=m.Groups[1].Value;
                }
                else if (line.Contains("host device: D3D12 device made")) { Device=true; Stage="device"; }
                else if (line.Contains("Chaser startup stage="))
                {
                    var m=Warm.Match(line);
                    if (m.Success && LastFrame==0) { Stage=m.Groups[1].Value; Done=Num(m,2); Total=Num(m,3); }
                }
                else if (!Dlss && line.Contains("max_render="))
                {
                    var m=Sizes.Match(line);
                    if (m.Success)
                    {
                        RenderW=Num(m,2); RenderH=Num(m,3); OutputW=Num(m,4); OutputH=Num(m,5);
                    }
                }
                else if (line.Contains("DLSS: first frame evaluated"))
                {
                    var m=Evaluated.Match(line);
                    if (m.Success)
                    {
                        Dlss=true;
                        RenderW=Num(m,1); RenderH=Num(m,2); OutputW=Num(m,3); OutputH=Num(m,4);
                    }
                }
                else if (line.Contains("Chaser present block"))
                {
                    var m=Frames.Match(line);
                    if (!m.Success) return;
                    if (LastFrame==0) StartupMs=(int)Clock.ElapsedMilliseconds;
                    Stage="playing"; Done=Total=0; LastFrame=Num(m,1);
                    foreach (string part in m.Groups[2].Value.Split(','))
                    {
                        if (!int.TryParse(part,out int us) || us<=0) continue;
                        hist[Math.Min(hist.Length-1,(int)(((long)us+99)/100))]++;
                        intervals++; sumUs+=us; maximumUs=Math.Max(maximumUs,us);
                        if(us>50000) over50++;
                    }
                }
                else if (line.Contains("card memory summary"))
                {
                    var m=Card.Match(line);
                    if (!m.Success || Num(m,2)==0) return;
                    PeakCard=Math.Max(PeakCard,Num(m,1)); Budget=Num(m,2);
                    // High usage alone is not pressure. Require thinning or a real refusal.
                    if (Num(m,5)>0 || m.Groups[4].Value!="0") { Pressure++; Notify("pressure",Clock.ElapsedMilliseconds/1000); }
                }
                else if (line.Contains("pipeline: stall on draw/dispatch"))
                {
                    var m=Wait.Match(line);
                    if (m.Success)
                    {
                        int ms=Num(m,1); Stalls++; WorstWait=Math.Max(WorstWait,ms);
                        Keep(m.Groups[2].Value,ms);
                        if(ms>=100) Notify("compileWait",Clock.ElapsedMilliseconds/1000);
                    }
                }
                else if (line.Contains("hitch: frame interval"))
                {
                    var m=Regex.Match(line,@" prep_ms=(\d{1,7})");
                    if (m.Success) MaxPrep=Math.Max(MaxPrep,Num(m,1));
                }
                else if (line.Contains("Chaser adaptive v2")) Observer=true;
                else if (line.Contains("Chaser host stall")) Notify("hostStall",Clock.ElapsedMilliseconds/1000);
                else if (line.Contains("title: suspending")) { Suspended=true; Stage="closing"; }
                else if (line.Contains("title: ending (suspended)")) Ended=true;
                else if (line.Contains("title: save store idle")) Idle=true;
                else if (line.Contains("swap chain: HDR10")) Hdr=true;
                else if (line.Contains("Reflex") && line.Contains("low latency")) Reflex=true;
            }
        }
        void Keep(string key,int ms)
        {
            if (ms<50) return;
            if (waits.TryGetValue(key,out int old) && old>=ms) return;
            waits[key]=ms;
            if (waits.Count>384) foreach (var k in Ranked().Skip(192).Select(p=>p.Key).ToList()) waits.Remove(k);
        }
        IOrderedEnumerable<KeyValuePair<string,int>> Ranked() =>
            waits.OrderByDescending(x=>x.Value).ThenByDescending(x=>x.Key,StringComparer.Ordinal);
        public string Learn(string path, bool write)
        {
            if (File.Exists(path))
                foreach (string s in File.ReadLines(path).Take(192))
                {
                    var m=Regex.Match(s,@"^([a-f0-9]{32}) (\d{2,10})$");
                    if (m.Success && int.TryParse(m.Groups[2].Value,out int ms)) Keep(m.Groups[1].Value,ms);
                }
            var entries=Ranked().Take(192).ToList();
            if (write && entries.Count>0)
            {
                string rows=string.Join("\r\n",entries.Select(x=>x.Key+" "+x.Value))+"\r\n";
                if (!File.Exists(path) || (new FileInfo(path).Length<65536 && File.ReadAllText(path)!=rows)) Files.Write(path,rows);
            }
            return string.Join(" ",entries.Select(x=>x.Key));
        }
        int P99()
        {
            if (intervals==0) return 0;
            long target=(intervals*99+99)/100;
            for(int i=0;i<hist.Length;i++) if ((target-=hist[i])<=0) return i*100;
            return 0;
        }
        public Bag Finish(int exit,Bag profile,string expected)
        {
            Clock.Stop();
            if (RenderId!=expected && Device) Fail("wrongGpu");
            if (OutputW>0 && OutputW+"x"+OutputH!=profile.Get("Output")) Fail("wrongScale");
            // Setup and menu frames are presented before the first DLSS
            // evaluation. Closing here is legitimate. Keep the last known
            // good profile until we have observed the requested renderer.
            bool unverified=intervals==0 || (profile.Get("Upscaler")=="dlss" && !Dlss);
            if(unverified)RenderW=RenderH=0;
            if (exit!=0) Fail("hostFailure");
            if (!Device || (intervals==0 && !Ended)) Fail("noWindow");
            if (!Ended || !Idle) Fail("unclean");
            var values = new long[]{1,Clock.ElapsedMilliseconds,StartupMs,intervals,intervals==0?0:sumUs/intervals,P99(),maximumUs,over50,
                Stalls,WorstWait,PeakCard,Budget,Pressure,PeakRam,MaxPrep,RenderW,RenderH,OutputW,OutputH,exit,
                FirstFailure==""?1:0,alerts,Observer?1:0,Dlss?1:0,Hdr?1:0,Reflex?1:0,profile.Number("Cap"),
                Array.IndexOf(Profiles.Presets,Profiles.Classify(profile)),Array.IndexOf(Failures,FirstFailure),unverified?1:0};
            var b=new Bag();
            for(int i=0;i<Fields.Length;i++) b[Fields[i]]=values[i].ToString(CultureInfo.InvariantCulture);
            return b;
        }
        public static Bag Numeric(Bag source)
        {
            var b=new Bag();
            foreach (var k in Fields)
                if (long.TryParse(source.Get(k),NumberStyles.Integer,CultureInfo.InvariantCulture,out long n))
                    b[k]=n.ToString(CultureInfo.InvariantCulture);
            return b;
        }
        public static List<Bag> Recent(string directory)
        {
            if (!Directory.Exists(directory)) return new List<Bag>();
            var result=new List<Bag>();
            foreach (var path in Directory.GetFiles(directory,"*.ini").OrderByDescending(x=>x).Take(30))
            {
                string id=Path.GetFileNameWithoutExtension(path);
                if (!Regex.IsMatch(id,@"^\d{8}-\d{6}-\d{3}$")) continue;
                try
                {
                    var row=Numeric(Bag.Read(path,true));
                    if(row.Number("Schema")!=1) continue;
                    row["Time"]=id;
                    result.Add(row);
                } catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException) {}
            }
            return result;
        }
    }
}
