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
        long intervals, sumUs, over50, over100, over250, maximumUs, lastAlert;
        int nextFrame, lateRun, maxLateRun, observedTrial, cachePasses, cacheWorkerMs;
        int reverbMode;
        bool queryServed;
        internal readonly AssistHistory Assist=new AssistHistory();
        int alerts;
        // Status codes are persisted as numeric, optional fields. Zero means no
        // evidence. Prior summaries remain readable without inventing a mode.
        int hdrMode, reflexMode, warmMs=-1, observedFrames;
        long observedNs;
        bool incomplete, observerEnd;
        static readonly Regex AdaptiveBlock = new Regex(@"Chaser adaptive v2 end=(\d{1,8}) ns=(\d{1,12}) peak_ns=\d+ flags=\[([0-9, ]{1,400})\]");
        static readonly Regex Warm = new Regex(@"Chaser startup stage=""(index|device|priority|warm|ready|done|history|bind|drain|finish)"" done=(\d{1,8}) total=(\d{1,8})");
        static readonly Regex Wait = new Regex(@"pipeline: stall on draw/dispatch ms=(\d{2,8}) kind=""(?:compute|graphics_depth|graphics_no_depth|quad_mask|bake)"".*\bkey=""([a-f0-9]{32})""\s*$");
        static readonly Regex Card = new Regex(@"card memory summary .*? card_mb=(\d{1,8}) budget_mb=(\d{1,8}) target_mb=(\d{1,8}).*?refused=(\d{1,10}) level=(\d{1,3})");
        static readonly Regex Frames = new Regex(@"Chaser present block first=(\d{1,9}) intervals_us=\[([0-9, ]{1,2000})\]");
        static readonly Regex Sizes = new Regex(@"upscaler=""([^""]{1,24})"".*?max_render=(\d{1,5})x(\d{1,5}) max_upscale=(\d{1,5})x(\d{1,5})");
        static readonly Regex Evaluated = new Regex(@"(?:DLSS|FSR): first frame evaluated input=(\d{1,5})x(\d{1,5}) output=(\d{1,5})x(\d{1,5})");
        public static readonly string[] Fields = { "Schema","Duration","StartMs","Frames","AverageUs","P99Us","WorstUs","Over50","Waits","WorstWait",
            "PeakCard","Budget","Pressure","PeakRam","MaxPrep","RenderW","RenderH","OutputW","OutputH","Exit","Clean","Alerts","Observer","Dlss","Hdr","Reflex","Cap","Tier","Error","Unverified",
            "HdrMode","ReflexMode","WarmMs","ObserverFrames","ObserverMeanNs","Incomplete","Fallback","ModeUnknown","RemovalReason","FgRequested","FgReported",
            "FgMode","FgAttempt","OptiLoaded","StageId","FullPrecompile","ModelK","HardwareRt","Build",
            "Vendor","DeviceId","VramMiB","Driver","MinFreeRam","MinFreeCommit","NvHeap","FsrRequested","FsrEvaluated",
            "P95Us","Over100","Over250","Longest40","GpuTrial","TrialSeen","Assist","AssistCode","CachePasses","CacheWorkerMs",
            "AssistResult","AssistDemand","AssistWorkerUs","VectorReverb","ReverbMode","Queries","QueryServed","PresentError",
            "PeakWorkingSetMiB","DecodeCacheOff","TextureLevel","DecodeRepeat","LeanPreload","WarmBurst","SplitLighting","CatchUp",
            "Warp","WarpSeen","Reconstruct","RrSeen","Tuned","Mods","ModsLoaded","ModsFailed" };
        public static readonly string[] Failures = { "", "gpuLost","outOfMemory","shaderFailure","wrongGpu","wrongScale","unclean","noWindow","noDlss","hostFailure","badGame","fsrFailure" };
        static int Num(Match m,int index) => int.Parse(m.Groups[index].Value,CultureInfo.InvariantCulture);
        public void Fail(string cause) { if (FirstFailure=="") FirstFailure=cause; }
        public void Notify(string kind,long seconds)
        {
            if (notices.TryGetValue(kind,out long last) && seconds-last<180) return;
            notices[kind]=seconds; Notice=kind; lastAlert=seconds; alerts++;
        }
        public string ActiveNotice => Clock.ElapsedMilliseconds/1000-lastAlert<15 ? Notice : "";
        long minRam=long.MaxValue, minCommit=long.MaxValue;
        long peakWorkingSet;
        public void Sample(int useMiB, long available, long commit,long workingSetMiB=0)
        {
            lock(this)
            {
                PeakRam=Math.Max(PeakRam,useMiB);
                peakWorkingSet=Math.Max(peakWorkingSet,workingSetMiB);
                if(available>=0)minRam=Math.Min(minRam,available/Space.MiB);
                if(commit>=0)minCommit=Math.Min(minCommit,commit/Space.MiB);
                if (available>=0 && commit>=0 && (available<5100*Space.MiB || commit<9200*Space.MiB))
                    Notify("lowRam",Clock.ElapsedMilliseconds/1000);
            }
        }
        int removalReason, presentError;
        public bool FgAttempt, Mods;
        bool warpSeen,rrSeen;
        int modsLoaded,modsFailed;
        int fgEvidence;
        bool fsrEvaluated;
        public static readonly string[] Stages={"starting","index","device","priority","warm","ready","done","history","bind","drain","finish","playing","closing"};
        const int DeviceRemoved=unchecked((int)0x887A0005);
        static readonly Regex ReasonCode=new Regex(@"0x([89a-fA-F][0-9a-fA-F]{7})\b");
        static readonly Regex LostPresent=new Regex(@"swap chain: Present did not plainly succeed \(said once per result\) result=0x(887[Aa]00(?:05|06|07|20))\b");
        public static string DeviceCodes(Bag row)
        {
            int exit=row.Number("Exit"), reason=row.Number("RemovalReason"), present=row.Number("PresentError");
            if(exit!=DeviceRemoved && reason==0 && present==0 && row.Number("Error")!=Array.IndexOf(Failures,"gpuLost"))
                return exit==0?"":"\nExit 0x"+exit.ToString("X8")+(Symbol(exit)==""?"":" · "+Symbol(exit));
            string codes="\nDXGI · Exit 0x"+exit.ToString("X8");
            if(present!=0)codes+=" · Present 0x"+present.ToString("X8");
            if(reason!=0)codes+=" · GetDeviceRemovedReason 0x"+reason.ToString("X8");
            string symbol=Symbol(reason!=0?reason:present!=0?present:exit);
            return symbol==""?codes:codes+"\n"+symbol;
        }
        public static string Symbol(int code)
        {
            switch(unchecked((uint)code))
            {
                case 0x887A0005:return "DXGI_ERROR_DEVICE_REMOVED";
                case 0x887A0006:return "DXGI_ERROR_DEVICE_HUNG";
                case 0x887A0007:return "DXGI_ERROR_DEVICE_RESET";
                case 0x887A0020:return "DXGI_ERROR_DRIVER_INTERNAL_ERROR";
                case 0x8007000E:return "E_OUTOFMEMORY";
                case 0xC0000005:return "STATUS_ACCESS_VIOLATION";
                default:return "";
            }
        }
        public static string Failure(Bag row)
        {
            int id=row.Number("Error");
            return id>0 && id<Failures.Length ? Failures[id] : "hostFailure";
        }
        public static string Report(Bag row)
        {
            var safe=Numeric(row);
            string label=safe.On("Clean") && safe.Number("Exit")==0 && safe.Number("Error")==0 ? "clean" : Failure(safe);
            int stage=safe.Number("StageId",-1);
            string last=stage>=0 && stage<Stages.Length?Stages[stage]:"unknown";
            return "Chaser / "+label+" / "+last+DeviceCodes(safe)+"\n"+safe.Encode();
        }
        public void Observe(string line)
        {
            if (line==null) return;
            // DRED can make this line very long. Retain only the numeric HRESULT.
            if (line.Contains(" ERROR ") && line.Contains("device removed"))
            {
                lock(this)
                {
                    Fail("gpuLost");
                    const string marker="; device removed: ";
                    int at=line.LastIndexOf(marker,StringComparison.Ordinal);
                    if(at>=0 && removalReason==0)
                    {
                        at+=marker.Length;
                        int end=line.IndexOf("; ",at,StringComparison.Ordinal);
                        var match=ReasonCode.Match(line,at,Math.Min(1024,(end<0?line.Length:end)-at));
                        if(match.Success)int.TryParse(match.Groups[1].Value,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out removalReason);
                    }
                }
                return;
            }
            if (line.Length>16384) return;
            lock(this)
            {
                // A close request can finish before the next fence detects a lost GPU.
                // Preserve the swap-chain HRESULT separately from the driver reason.
                if(presentError==0 && line.Contains("swap chain: Present"))
                {
                    var lost=LostPresent.Match(line);
                    if(lost.Success && int.TryParse(lost.Groups[1].Value,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out presentError))
                        Fail("gpuLost");
                }
                if(line.Contains("frame warp (Reflex 2): telemetry"))warpSeen=true;
                if(line.Contains("Ray Reconstruction: first frame evaluated"))rrSeen=true;
                if(Mods && line.Contains("mod loaded") && line.Contains("mod_name="))modsLoaded++;
                if(Mods && line.Contains("mod failed to load") && line.Contains("mod_name="))modsFailed++;
                if(line.Contains("frame generation:"))
                {
                    if(line.Contains("DLSS frame generation: running") && Regex.IsMatch(line,@"\bstatus=0x0\b"))
                    {
                        var count=Regex.Match(line,@"\bpresented_each=([234])\b");
                        if(count.Success)fgEvidence=count.Groups[1].Value=="2"?1:count.Groups[1].Value=="3"?5:6;
                    }
                    else if(line.Contains("FSR frame generation: first dispatch submitted"))fgEvidence=2;
                    else if(line.Contains("XeSS frame generation: generating ") && !line.Contains("generating failed"))
                    {
                        var count=Regex.Match(line,@"\bshown=([234])\b");
                        if(count.Success)fgEvidence=count.Groups[1].Value=="2"?3:count.Groups[1].Value=="3"?7:8;
                    }
                }
                else if(line.Contains("Chaser OptiScaler 0.9.5 loaded"))fgEvidence=4;
                if (line.Contains("E_OUTOFMEMORY") || line.Contains("0x8007000E")) Fail("outOfMemory");

                else if (line.Contains("shader replacement refused") || line.Contains("shader replacement not used")) Fail("shaderFailure");
                else if (line.Contains("DLSS: a call failed")) Fail("noDlss");
                else if (line.Contains("FSR: a call failed") || line.Contains("FSR: the title's upscaler context was not made"))Fail("fsrFailure");
                else if (line.Contains("Chaser render adapter luid="))
                {
                    var m=Regex.Match(line,@"Chaser render adapter luid=(\d+)");
                    if(m.Success) RenderId=m.Groups[1].Value;
                }
                else if (line.Contains("host device: D3D12 device made")) { Device=true; Stage="device"; }
                else if (line.Contains("Chaser startup finished ms="))
                {
                    var m=Regex.Match(line,@"Chaser startup finished ms=(\d{1,8})\b");
                    if(m.Success) warmMs=Num(m,1);
                }
                else if (line.Contains("Chaser startup stage="))
                {
                    var m=Warm.Match(line);
                    if (m.Success && LastFrame==0) { Stage=m.Groups[1].Value; Done=Num(m,2); Total=Num(m,3); }
                }
                else if (!Dlss && !fsrEvaluated && line.Contains("max_render="))
                {
                    var m=Sizes.Match(line);
                    if (m.Success)
                    {
                        RenderW=Num(m,2); RenderH=Num(m,3); OutputW=Num(m,4); OutputH=Num(m,5);
                    }
                }
                else if (line.Contains("DLSS: first frame evaluated") || line.Contains("FSR: first frame evaluated"))
                {
                    var m=Evaluated.Match(line);
                    if (m.Success)
                    {
                        if(line.Contains("DLSS: first frame evaluated"))Dlss=true;
                        else fsrEvaluated=true;
                        RenderW=Num(m,1); RenderH=Num(m,2); OutputW=Num(m,3); OutputH=Num(m,4);
                    }
                }
                else if (line.Contains("Chaser present block"))
                {
                    var m=Frames.Match(line);
                    if (!m.Success) return;
                    if (LastFrame==0) StartupMs=(int)Clock.ElapsedMilliseconds;
                    Stage="playing"; Done=Total=0; LastFrame=Num(m,1);
                    if(nextFrame!=LastFrame)lateRun=0;
                    nextFrame=LastFrame;
                    foreach (string part in m.Groups[2].Value.Split(','))
                    {
                        nextFrame++;
                        if (!int.TryParse(part,out int us) || us<=0){lateRun=0;continue;}
                        hist[Math.Min(hist.Length-1,(int)(((long)us+99)/100))]++;
                        intervals++; sumUs+=us; maximumUs=Math.Max(maximumUs,us);
                        if(us>=50000) over50++;
                        if(us>=100000) over100++;
                        if(us>=250000) over250++;
                        lateRun=us>=40000?lateRun+1:0;
                        maxLateRun=Math.Max(maxLateRun,lateRun);
                    }
                }
                else if(line.Contains("Chaser assist "))Assist.Observe(line);
                else if(line.Contains("Chaser vector reverb "))
                {
                    var m=Regex.Match(line,@"Chaser vector reverb mode=([123])\s*$");
                    if(m.Success)reverbMode=Num(m,1);
                }
                else if(line.EndsWith("Chaser query pool served a request",StringComparison.Ordinal))queryServed=true;
                else if(line.Contains("Chaser compact geometry allocation"))observedTrial=1;
                else if(line.Contains("Chaser indirect sets") && Regex.IsMatch(line,@"\bhits=[1-9]\d*\b"))observedTrial=2;
                else if(line.Contains("Chaser RT lifetime") && Regex.IsMatch(line,@"\bpublished=[1-9]\d*\b"))observedTrial=3;
                else if(line.Contains("Chaser early NVIDIA cache pass") && cachePasses<3)
                {
                    var m=Regex.Match(line,@"Chaser early NVIDIA cache pass views=[1-9]\d{0,6} elapsed_ms=(\d{1,8})\s*$");
                    if(m.Success){observedTrial=4;cachePasses++;cacheWorkerMs+=Num(m,1);}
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
                else if (line.Contains("Chaser adaptive v2 end="))
                {
                    var m=AdaptiveBlock.Match(line);
                    if (!m.Success || m.Groups[3].Value.Split(',').Length!=60 || Num(m,1)!=observedFrames+60)
                        incomplete=true;
                    else
                    {
                        observedFrames+=60;
                        observedNs+=long.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture);
                        Observer=true;
                    }
                }
                else if (line.Contains("Chaser adaptive v2 end_of_trace"))
                {
                    var m=Regex.Match(line,@"blocks=(\d{1,8}) invalid=(true|false)\b");
                    observerEnd=true;
                    if (!m.Success || Num(m,1)!=observedFrames/60 || m.Groups[2].Value!="false") incomplete=true;
                }
                else if (line.Contains("Chaser host stall")) Notify("hostStall",Clock.ElapsedMilliseconds/1000);
                else if (line.Contains("title: suspending")) { Suspended=true; Stage="closing"; }
                else if (line.Contains("title: ending (suspended)")) Ended=true;
                else if (line.Contains("title: save store idle")) Idle=true;
                else if (line.Contains("swap chain: HDR10 (DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020) active"))
                    SetHdr(1);
                else if (line.Contains("HDR: Windows display is not in HDR mode")) SetHdr(2);
                else if (line.Contains("HDR: could not query DXGI output")) SetHdr(3);
                else if (line.Contains("swap chain: SetColorSpace1(HDR10) failed")) SetHdr(4);
                else if (line.Contains("Reflex: low latency mode on")) SetReflex(line.Contains("boost=true")?2:1);
                else if (line.Contains("Reflex: through Streamline"))
                {
                    // Streamline can accept markers while low latency is off.
                    string mode=Regex.Match(line,@"\bmode=(Off|On|Boost)\b").Groups[1].Value;
                    SetReflex(mode=="Off"?3:mode=="On"?1:mode=="Boost"?2:0);
                }
                else if (line.Contains("Reflex: low latency mode off")) SetReflex(3);
                else if (line.Contains("Reflex: NvAPI_D3D_SetSleepMode refused") ||
                    line.Contains("Reflex: Streamline refused")) SetReflex(4);
                else if (line.Contains("Reflex: not available")) SetReflex(5);
            }
        }
        void SetHdr(int value) { hdrMode=value; Hdr=value==1; }
        void SetReflex(int value) { reflexMode=value; Reflex=value==1 || value==2; }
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
            // Apply the same size limit as the engine before allocating a
            // line. Leave oversized history intact for offline inspection.
            Files.PlainParents(Path.GetDirectoryName(Path.GetFullPath(path)));
            if (File.Exists(path))
            {
                Files.Plain(path);
                if (new FileInfo(path).Length>16384) return "";
                foreach (string s in File.ReadLines(path).Take(192))
                {
                    var m=Regex.Match(s,@"^([a-f0-9]{32}) (\d{2,10})$");
                    if (m.Success && int.TryParse(m.Groups[2].Value,out int ms)) Keep(m.Groups[1].Value,ms);
                }
            }
            var entries=Ranked().Take(192).ToList();
            if (write && entries.Count>0)
            {
                string rows=string.Join("\r\n",entries.Select(x=>x.Key+" "+x.Value))+"\r\n";
                if (!File.Exists(path) || File.ReadAllText(path)!=rows) Files.Write(path,rows);
            }
            return string.Join(" ",entries.Select(x=>x.Key));
        }
        int Percentile(int percent)
        {
            if (intervals==0) return 0;
            long target=(intervals*percent+99)/100;
            for(int i=0;i<hist.Length;i++) if ((target-=hist[i])<=0) return i*100;
            return 0;
        }
        public Bag Finish(int exit,Bag profile,string expected,Gpu gpu=null,string heap="")
        {
            Clock.Stop();
            if (RenderId!=expected && Device) Fail("wrongGpu");
            if (OutputW>0 && OutputW+"x"+OutputH!=profile.Get("Output")) Fail("wrongScale");
            // Setup and menu frames are presented before the first DLSS
            // evaluation. Closing here is legitimate. Keep the last known
            // good profile until we have observed the requested renderer.
            bool fsr=profile.Get("Upscaler")=="fsr";
            bool unverified=intervals==0 || (profile.Get("Upscaler")=="dlss" && !Dlss) || (fsr && !fsrEvaluated);
            if(unverified)RenderW=RenderH=0;
            if (exit!=0) Fail(exit==DeviceRemoved?"gpuLost":"hostFailure");
            if (!Device || (intervals==0 && !Ended)) Fail("noWindow");
            if (!Ended || !Idle) Fail("unclean");
            int fg=Generation.Id(profile);
            // A submitted FSR dispatch or an SDK report is evidence for its own
            // backend only. Loading OptiScaler alone cannot prove interpolation.
            bool reported=fg>0 && fg!=4 && fgEvidence==fg;
            string requested=Generation.Xe(fg) && FgAttempt ? "off" : profile.Get("Reflex","off");
            bool unknown=(profile.On("Hdr") && hdrMode==0) || (requested!="off" && reflexMode==0) ||
                (fg>0 && FgAttempt && !reported);
            bool fallback=(fg>0 && !FgAttempt) || (profile.On("Hdr") && hdrMode>=2) ||
                (requested!="off" && reflexMode>=3) || (requested=="boost" && reflexMode==1);
            bool partial=incomplete || (Observer && !observerEnd) ||
                (profile.Get("Adaptive")=="observe" && !Observer);
            int trial=Experiments.Id(profile);
            bool assist=profile.Get("Adaptive")=="assist";
            bool reverb=profile.On("VectorReverb"),queries=profile.On("Queries");
            unknown|=(profile.On("Warp") && !warpSeen) || (profile.On("Reconstruct") && !rrSeen);
            unknown|=(reverb && (reverbMode==0 || reverbMode==3)) || (queries && !queryServed);
            fallback|=reverb && reverbMode==2;
            bool seen=trial>0 && observedTrial==trial;
            unknown|=(trial>0 && !seen) || (assist && (Assist.Decision==0 || Assist.Decision==3 ||
                (Assist.Decision==4 && Assist.Result==0)));
            Assist.Healthy=assist && FirstFailure=="" && intervals>=60 && !unverified && !unknown &&
                !fallback && !partial && Pressure==0 && Assist.Result!=3;
            int driver=0;
            if(gpu?.Vendor==0x10de && Regex.IsMatch(gpu.Driver??"",@"^[0-9]{3}\.[0-9]{2}$"))
                int.TryParse(gpu.Driver.Replace(".",""),out driver);
            var values = new long[]{1,Clock.ElapsedMilliseconds,StartupMs,intervals,intervals==0?0:sumUs/intervals,Percentile(99),maximumUs,over50,
                Stalls,WorstWait,PeakCard,Budget,Pressure,PeakRam,MaxPrep,RenderW,RenderH,OutputW,OutputH,exit,
                FirstFailure==""?1:0,alerts,Observer?1:0,Dlss?1:0,Hdr?1:0,Reflex?1:0,profile.Number("Cap"),
                Array.IndexOf(Profiles.Presets,Profiles.Classify(profile)),Array.IndexOf(Failures,FirstFailure),unverified?1:0,
                hdrMode,reflexMode,warmMs,observedFrames,observedFrames>0 && !partial?observedNs/observedFrames:0,
                partial?1:0,fallback?1:0,unknown?1:0,removalReason,fg>0?1:0,reported?1:0,
                fg,FgAttempt?1:0,fg==4 && fgEvidence==4?1:0,Array.IndexOf(Stages,Stage),profile.On("FullPrecompile")?1:0,
                profile.Get("Model")=="K"?1:0,profile.Get("Ray")=="hardware"?1:0,10401,
                gpu?.Vendor??0,gpu?.Device??0,(gpu?.Vram??0)/Space.MiB,driver,
                minRam==long.MaxValue?-1:minRam,minCommit==long.MaxValue?-1:minCommit,heap=="nvActive"?1:heap=="nvMissing"?2:0,
                fsr?1:0,fsrEvaluated?1:0,Percentile(95),over100,over250,maxLateRun,trial,seen?1:0,
                assist?1:0,assist?Assist.Decision:0,cachePasses,cacheWorkerMs,
                assist?Assist.Result:0,assist?Assist.Demand:0,assist?Assist.WorkerUs:0,
                reverb?1:0,reverb?reverbMode:0,queries?1:0,queries && queryServed?1:0,presentError,
                peakWorkingSet,profile.Get("DecodeRam")=="0"?1:0,profile.Number("Texture"),profile.Get("DecodeRam")=="repeat"?1:0,
                !profile.On("FullPrecompile")?0:profile.Get("LeanPreload")=="predictive"?4:profile.Get("LeanPreload")=="adaptive"?3:profile.Get("LeanPreload")=="recent"?2:profile.On("LeanPreload")?1:0,
                profile.On("FullPrecompile") && profile.Get("Workers")=="warm"?1:0,profile.On("SplitLighting")?1:0,profile.On("CatchUp")?1:0,
                profile.On("Warp")?1:0,warpSeen?1:0,profile.On("Reconstruct")?1:0,rrSeen?1:0,
                Profiles.Nonstandard(profile)?1:0,Mods?1:0,modsLoaded,modsFailed};
            var b=new Bag();
            for(int i=0;i<Fields.Length;i++) b[Fields[i]]=values[i].ToString(CultureInfo.InvariantCulture);
            return b;
        }
        public static bool Confirmed(Bag row) =>
            row.On("Clean") && !row.On("FgRequested") && !row.On("FsrRequested") && !row.On("Unverified") && !row.On("Fallback") &&
            !row.On("ModeUnknown") && !row.On("Incomplete") && !row.On("Assist") && row.Number("GpuTrial")==0 &&
            !row.On("VectorReverb") && !row.On("Queries") && !row.On("DecodeCacheOff") && !row.On("DecodeRepeat") && row.Number("LeanPreload")==0 && !row.On("WarmBurst") && !row.On("SplitLighting") && !row.On("CatchUp") &&
            !row.On("Warp") && !row.On("Reconstruct") && !row.On("Tuned") && !row.On("Mods");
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
