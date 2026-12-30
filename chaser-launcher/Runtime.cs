using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Chaser
{
    internal static class Runtime
    {
        public static ProcessStartInfo ProcessInfo(string args)
        {
            var info=new ProcessStartInfo(Package.Host,args) {
                UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=Package.Engine,
                StandardOutputEncoding=Encoding.UTF8, StandardErrorEncoding=Encoding.UTF8,
                RedirectStandardError=true, RedirectStandardOutput=true
            };
            // Environment overrides apply only to this child. Never inherit
            // captures, input scripts, lab switches or alternate DLL paths.
            foreach (string key in info.EnvironmentVariables.Keys.Cast<string>().ToArray())
                if (new[]{"LARP_","CHASER_","VODKA_","VICTORY_","RUST_LOG"}.Any(k=>key.StartsWith(k,StringComparison.OrdinalIgnoreCase)))
                    info.EnvironmentVariables.Remove(key);
            info.EnvironmentVariables["CHASER_PORTABLE"]="1";
            info.EnvironmentVariables["LARP_NO_MODS"]="1";
            info.EnvironmentVariables["LARP_LOG"]="info";
            info.EnvironmentVariables["NO_COLOR"]="1";
            return info;
        }
        // Only used for non-executing probes. Never kill a running game.
        public static void WaitProbe(Process p,int timeout)
        {
            if (!p.WaitForExit(timeout))
            {
                if (!p.HasExited) { p.Kill(); p.WaitForExit(); }
                throw new InvalidDataException("probeTimeout");
            }
            p.WaitForExit(); // drain both async readers
        }
        public static string Quote(string path)
        {
            if (path.IndexOfAny(new[]{'"','\r','\n','\0'})>=0) throw new InvalidDataException("unsafePath");
            return "\"" + path.TrimEnd('\\') + "\"";
        }
        // The same contract as scripts/chaser.ps1 and chaser-test-data.ps1.
        // The shipped launcher does not need PowerShell or a personal profile.
        public static ProcessStartInfo Plan(Store store,Gpu gpu,Session session,bool execute,bool allowGeneration=true,string benchmarkRuntimes=null)
        {
            // Initial dry validation can run before Home has rendered the
            // newly discovered adapter. Use the same explicit tier resolution.
            var b=Universal.Resolve(store.Saved,gpu);
            string components=benchmarkRuntimes??store.User;
            if(benchmarkRuntimes!=null && (store.BenchmarkCache==null || allowGeneration || Generation.Requested(b) || b.On("Warp")))
                throw new InvalidDataException("benchUnsafe");
            Profiles.Validate(b);
            bool tester=PortWatch.Active(b);
            if(tester)
            {
                string reason=PortWatch.Adapter(gpu,b["Upscaler"]);
                if(reason!="")throw new InvalidDataException(reason);
            }
            string game=store.Install.Get("Game");
            string args="run "+Quote(Path.Combine(game,Package.GameFile))+" --console series-s";
            if (execute)
            {
                args+=" --execute";
                if (b.Number("Stream")>0) args+=" --stream-budget "+b["Stream"];
                if (b.Number("Card")>0) args+=" --card-budget "+b["Card"];
                if (b.On("Skip")) args+=" -- -skipToIIS";
            }
            var info=ProcessInfo(args);
            var e=info.EnvironmentVariables;
            e["CHASER_ADAPTER_LUID"]=gpu.Id;
            e["LARP_DATA_DIR"]=store.Data;
            e["LARP_CACHE_DIR"]=store.Cache;
            e["LARP_GAME_DIR"]=game;
            e["LARP_SHADER_REPLACE"]=store.Install["Shaders"];
            e["LARP_DLSS_PATH"]=Path.Combine(Package.Engine,"dlss");
            e["LARP_MNK_BINDINGS"]=store.Bindings;
            foreach (var o in Profiles.Options)
                if (o.Variable!=null && o.Reason(b)=="" && (b[o.Key]!="auto" || o.Key=="Prompts"))
                    e[o.Variable]=b[o.Key];
            if(execute && tester)
            {
                string target=store.Install.Get("Display");
                e["LARP_DISPLAY"]=target==""?"primary":target;
                e["LARP_WINDOW_MEMORY"]="0";
            }
            if(execute && store.BenchmarkCache==null)
            {
                string display=store.Install.Get("Display");
                if(!tester && (display=="primary" || System.Windows.Forms.Screen.AllScreens.Any(s=>s.DeviceName==display)))
                    e["LARP_DISPLAY"]=display;
                if(b.On("ControllerOnly"))e["LARP_MNK"]="0";
                else if(b.Number("Throttle")>0)e["LARP_GAS_RISE_MS"]=b["Throttle"];
                e["LARP_DS_SPEAKER"]=b.Get("SonyInput")=="off"?"0":b["SonySpeaker"];
            }
            else e["LARP_WINDOW_MEMORY"]="0";
            if(execute && b.On("SteadyAudio"))
            {
                e["LARP_AUDIO_BUFFER_MS"]="150";
                e["LARP_AUDIO_MMCSS"]="1";
            }
            if(b.Get("Workers")=="warm"){
                e["LARP_PIPELINE_WORKERS"]="3";
                if(execute && b.On("FullPrecompile"))e["CHASER_WARM_BURST"]="1";
            }
            if(b["Upscaler"]!="off")e["LARP_UPSCALER_SCALE"]=Profiles.Ratio(b["Scale"]);
            if(execute && b.On("CatchUp"))e["LARP_FRAME_CATCH_UP"]="1";
            if(execute && b.On("SplitLighting"))e["CHASER_SPLIT_LIGHTING"]="1";
            if(execute && b["DecodeRam"]=="repeat")e["CHASER_ZLIB_REPEAT"]="1";
            if(execute && b["DecodeRam"]=="0")e["LARP_INFLATE_CACHE_MB"]="0";
            if(execute && b["Upscaler"]=="fsr")
            {
                if(!Generation.Amd.Verified(components))throw new InvalidDataException("fsrMissing");
                e["LARP_FSR_PATH"]=Path.Combine(components,"FSR");
            }
            e["LARP_RR"]="off";
            e["LARP_RR_RAW"]="0";
            // Only one owner of presentation. Never load these libraries for probes,
            // or activate a mode the player declined at the launch prompt.
            e["LARP_FRAME_GENERATION"]="0";
            e["LARP_XESS_FG"]="0";
            if(execute && allowGeneration && Generation.Ready(gpu,b,store.User))
            {
                session.FgAttempt=true;
                switch(b.Get("Generation"))
                {
                    case "2x":case "3x":case "4x":
                        e["LARP_FRAME_GENERATION"]=b["Generation"].Substring(0,1);
                        e["LARP_FRAME_GENERATOR"]="dlss";
                        e["LARP_STREAMLINE_DIR"]=Path.Combine(store.User,"Streamline");
                        break;
                    case "fsr":
                        e["LARP_FRAME_GENERATION"]="2";
                        e["LARP_FRAME_GENERATOR"]="fsr";
                        e["LARP_FSR_PATH"]=Path.Combine(components,"FSR");
                        break;
                    case "xess":case "xess3":case "xess4":
                        e["LARP_REFLEX"]="off"; // XeLL controls latency during XeFG.
                        e["LARP_XESS_FG"]=b["Generation"]=="xess"?"2":b["Generation"].Substring(4);
                        e["LARP_XESS_PATH"]=Path.Combine(store.User,"XeSS");
                        break;
                    case "opti":
                        e["CHASER_OPTISCALER"]="1";
                        break;
                }
            }
            e["LARP_FRAME_WARP"]="off";
            if(execute)
            {
                string incompatibility=Generation.ExtraReason(gpu,b);
                if(incompatibility!="")throw new InvalidDataException(incompatibility);
                foreach(var component in Generation.Extra(b))
                    if(!component.Verified(components))throw new InvalidDataException("extraMissing");
                if(b.On("Warp"))
                {
                    e["LARP_FRAME_WARP"]="on";
                    e["LARP_LATEWARP_PATH"]=Path.Combine(store.User,"Latewarp");
                    e["LARP_FRAME_WARP_MAX_DEG"]=b["WarpReach"];
                    if(session.FgAttempt && Generation.Dlss(b))e["LARP_FRAME_WARP_WITH_FG"]="1";
                }
                if(b.On("Reconstruct"))
                {
                    e["LARP_RR"]="on";
                    if(b.On("RawReflections"))e["LARP_RR_RAW"]="1";
                    e["CHASER_RR_PATH"]=Path.Combine(components,"RayReconstruction");
                    if(b["RrGaps"]=="plain")e["LARP_RR_MENU_PLAIN"]="1";
                    if(b["RrGaps"]=="hold1" || b["RrGaps"]=="hold2")
                        e["LARP_RR_HOLD_FRAMES"]=b["RrGaps"].Substring(4);
                }
                if(b.On("Letterbox"))e["LARP_NO_LETTERBOX"]="1";
                if(gpu.Vendor==0x10de)
                {
                    if(b.On("Background"))e["LARP_D3D12_BG_MODE"]="no-work";
                    if(b["GpuTrial"]!="dxcache")
                    {
                        if(b["DriverCache"]=="pressure")
                        {
                            e["LARP_DRIVER_CACHE_TRIM"]="pressure";
                            e["LARP_DRIVER_CACHE_WARM"]="0";
                        }
                        if(b["DriverCache"]=="warm")e["LARP_DRIVER_CACHE_WARM"]="auto";
                    }
                }
                if(b["MipBias"]!="default")e["LARP_MIP_BIAS"]=b["MipBias"];
                if(b.On("WeatherFix"))e["LARP_WEATHER_FIX"]="1";
                if(b.On("RainFix"))e["LARP_RAIN_FIX"]="1";
                if(b["Dred"]!="0")e["LARP_D3D12_DRED"]=b["Dred"];
            }
            if (b.On("Panel")) e["LARP_OVERLAY_THEME"]="chaser";
            e["LARP_LAZY_PIPELINES"]=execute && b.On("FullPrecompile") ? "0" : "1";
            // Keep the host default policy. Wine and explicit drawn-only
            // retention must not be forced into Auto to enable predictions.
            if(execute && !b.On("FullPrecompile") && b.On("ReplayDrawn"))
                e["LARP_LAZY_DRAWN_REPLAY"]="1";
            if(execute && Profiles.ForecastAllowed(b))
            {
                string forecast=b.Get("Forecast");
                if(forecast=="cuts" || forecast=="both")e["LARP_CUT_PSO_PRELOAD"]="1";
                if(forecast=="siblings" || forecast=="both")e["LARP_WARM_SIBLINGS"]="1";
            }
            string retention=b.Get("LeanPreload");
            if(execute && b.On("FullPrecompile") && (retention=="1" || retention=="recent" || retention=="adaptive" || retention=="predictive")){
                e["LARP_PRELOAD_NO_DEPTH"]="drawn";
                if(retention!="1")e["CHASER_RECENT_PRELOAD"]=retention=="recent"?"1":retention;
            }
            e["LARP_WAIT_PIPELINES"]="1";
            e["LARP_QUAD_VARIANT_WAIT"]="1";
            e["LARP_HITCH_MS"]="45";
            bool cold=b["KeptMips"]=="cold";
            e["LARP_KEPT_MIPS_MB"]=cold?"64":b["KeptMips"];
            if(execute && cold)e["CHASER_COLD_MIPS"]="1";
            e["LARP_ARENA_KEEP"]="64";
            e["LARP_HEAP_DIRECT"]="0";
            e["LARP_SEND_AS_PREPARED_MIN_WEIGHT"]="256";
            e["CHASER_ASYNC_DEPTH"]="both";
            e["CHASER_DSTORAGE_WRITE_MIB"]="512";
            e["CHASER_DSTORAGE_QUEUE_MIB"]="32";
            e["CHASER_INTERVALS"]="1";
            e["CHASER_STARTUP"]="1";
            e["CHASER_PRIME_BINDS"]="1";
            if (b["Upscaler"]=="dlss" && b["Model"]=="M" && b["Scale"]=="quality" && b["Cap"]=="30")
                foreach(string s in new[]{"RAMP_CACHE","HEAP_INDEX","PRIME_SCRATCH","PRIME_BUFFERS","PRIME_ALLOCATORS","MIP_PAGES"})
                    e["CHASER_"+s]="1";
            if (execute)
            {
                string problem=Experiments.Reason(gpu,b);
                if(problem!="")throw new InvalidDataException(problem);
                string warm=session.Learn(Path.Combine(store.Cache,"pipelines","chaser-waits.txt"),false);
                if (warm.Length>0) e["CHASER_SLOW_KEYS"]=warm;
                if(b.Get("Adaptive")=="observe")e["CHASER_ADAPTIVE"]="observe";
                if(b.Get("Adaptive")=="assist")
                {
                    e["CHASER_ADAPTIVE"]="assist";
                    string key=session.Assist.Begin(store.Cache,gpu,b,warm);
                    if(key!="")e["CHASER_ASSIST_KEY"]=key;
                }
                int trial=Experiments.Id(b);
                if(trial>0)e[Experiments.Variables[trial]]="1";
                if(b.On("VectorReverb"))e["LARP_DSP_SIMD"]="1";
            }
            return info;
        }
        public static bool CanBind(IEnumerable<string> lines)
        {
            bool correct=false, exe=false, manifest=false;
            foreach (string line in lines)
            {
                if (Regex.IsMatch(line,@"^build\s+Series X 1\.0\.2\.1 \(")) correct=true;
                if (Regex.IsMatch(line,@"^title\s+7952987A, storage ")) manifest=true;
                if (!line.StartsWith("bound ",StringComparison.Ordinal)) continue;
                if (Regex.IsMatch(line,@"\b[1-9]\d* missing")) return false;
                if (Regex.IsMatch(line,@"^bound\s+game_scarlett_master\.exe:.*\b0 missing\b")) exe=true;
            }
            return correct && manifest && exe;
        }
        public static void Check(Store store,Gpu gpu)=>CheckPlan(Plan(store,gpu,null,false));
        public static void DiagnosticCheck(Store store,Gpu gpu)
        {
            var info=Plan(store,gpu,null,false);
            DiagnosticPlan(info);
            CheckPlan(info);
        }
        public static void DiagnosticPlan(ProcessStartInfo plan)
        {
            if(plan.FileName!=Package.Host || !Package.WithDiagnosticHost || NvidiaProfile.DiagnosticState()!="nvActive")
                throw new InvalidDataException("diagnosticMissing");
            // Both names are pinned independently by the embedded engine inventory.
            Files.Plain(Package.DiagnosticHost);
            if(Files.Hash(Package.Host)!=Files.Hash(Package.DiagnosticHost))
                throw new InvalidDataException("badRuntime");
            plan.FileName=Package.DiagnosticHost;
        }
        static void CheckPlan(ProcessStartInfo plan)
        {
            StableHost.Filter(plan);
            var summary=new List<string>();
            using(var proc=new Process {StartInfo=plan})
            {
                proc.OutputDataReceived+=(s,e)=> {
                    if (e.Data!=null && e.Data.Length<512 && (e.Data.StartsWith("build ")||e.Data.StartsWith("title ")||e.Data.StartsWith("bound ")) && summary.Count<128)
                        summary.Add(e.Data);
                };
                proc.ErrorDataReceived+=(s,e)=>{};
                proc.Start(); proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
                WaitProbe(proc,60000);
                if (proc.ExitCode!=0 || !CanBind(summary)) throw new InvalidDataException("bindFailed");
            }
        }
        public static Process Start(ProcessStartInfo info,Session metrics,Action<Process> started=null)
        {
            StableHost.Filter(info);
            var proc=new Process { StartInfo=info };
            proc.OutputDataReceived+=(s,e)=>{};
            proc.ErrorDataReceived+=(s,e)=>{ if(e.Data!=null) metrics.Observe(e.Data); };
            proc.Start();
            started?.Invoke(proc);
            proc.BeginOutputReadLine();proc.BeginErrorReadLine();
            return proc;
        }
        public static void Learn(Store store,Session session)
        {
            session.Assist.Save();
            string dir=Path.Combine(store.Cache,"pipelines"), path=Path.Combine(dir,"chaser-waits.txt");
            if (session.Learn(path,true).Length==0) return;
            var mem=new Hardware(); mem.Memory();
            if(mem.AvailableRam<8*Space.GiB || mem.Commit<8*Space.GiB) return;
            var related=Path.Combine(dir,"chaser-related.txt");
            if (File.Exists(related) && File.GetLastWriteTimeUtc(related)>=File.GetLastWriteTimeUtc(path)
                && File.GetLastWriteTimeUtc(related)>=File.GetLastWriteTimeUtc(Package.Host)) return;
            var keys=new List<string>();
            using (var proc=new Process {StartInfo=ProcessInfo("related-pipelines "+Quote(dir))})
            {
                proc.StartInfo.EnvironmentVariables["LARP_CACHE_DIR"]=store.Cache;
                proc.StartInfo.EnvironmentVariables["LARP_DATA_DIR"]=store.Data;
                proc.StartInfo.EnvironmentVariables["LARP_SHADER_REPLACE"]=store.Install.Get("Shaders");
                proc.OutputDataReceived+=(s,e)=>{ if(e.Data!=null && keys.Count<=64) keys.Add(e.Data); };
                proc.ErrorDataReceived+=(s,e)=>{};
                proc.Start(); proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
                WaitProbe(proc,60000);
                if (proc.ExitCode==0 && keys.Count<=64 && keys.All(k=>Regex.IsMatch(k,@"^[a-f0-9]{32}\z")))
                    Files.Write(related,string.Join("\r\n",keys)+(keys.Count>0 ? "\r\n" : ""));
            }
        }
    }
}
