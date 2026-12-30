using System;
using System.IO;
using System.Linq;

namespace Chaser
{
    internal static partial class Checks
    {
        static void VerifyExperiments(Gpu gpu,Gpu uma)
        {
            var s=new Store(Path.Combine(Output,"Experiments "+Files.Id()),"en");
            s.Install["Game"]=s.Install["Shaders"]=s.Root;
            var b=s.Saved;
            var old=Profiles.Export(b);old.Remove("GpuTrial");old.Remove("VectorReverb");
            Check(!Experiments.Active(Profiles.Import(old)) && !Profiles.Import(old).On("VectorReverb"),"1.0.3 import defaults to native policies");
            var modes=Profiles.Options.Single(o=>o.Key=="GpuTrial");
            Check(modes.Values.SequenceEqual(Experiments.Modes),"stable GPU policy IDs");
            foreach(var key in Experiments.Variables.Skip(1).Concat(new[]{"CHASER_ASSIST_KEY","CHASER_ADAPTIVE","LARP_DSP_SIMD"}))
            {
                string prev=Environment.GetEnvironmentVariable(key);
                try
                {
                    Environment.SetEnvironmentVariable(key,"1");
                    Check(Runtime.Plan(s,gpu,new Session(),true).EnvironmentVariables[key]==null,"parent setting isolated "+key);
                }
                finally{Environment.SetEnvironmentVariable(key,prev);}
            }
            b["VectorReverb"]="1";
            Check(Runtime.Plan(s,gpu,new Session(),true).EnvironmentVariables["LARP_DSP_SIMD"]=="1" &&
                Runtime.Plan(s,gpu,new Session(),false).EnvironmentVariables["LARP_DSP_SIMD"]==null,"audio experiment is play only");
            foreach(int code in new[]{0,1,2,3})
            {
                var sound=new Session();
                sound.Observe("Chaser vector reverb mode="+code);
                sound.Observe("Chaser vector reverb mode=10");
                var info=sound.Finish(0,b,gpu.Id,gpu);
                Check(info.On("VectorReverb") && info.Number("ReverbMode")==code &&
                    info.On("Fallback")== (code==2) && !Session.Confirmed(info),"vector reverb mode "+code);
            }
            var eligible=new Bag {["Clean"]="1",["VectorReverb"]="1",["ReverbMode"]="1"};
            Check(!Session.Confirmed(eligible),"audio experiment preserves recovery");
            Check(Session.Report(eligible).StartsWith("Chaser / clean / ") &&
                Session.Report(new Bag()).StartsWith("Chaser / hostFailure / "),"clean diagnostic label and unknown failure");
            b["VectorReverb"]="0";
            b["Queries"]="1";
            var primed=new Session();
            primed.Observe("Chaser query prewarm count=8 us=200");
            Check(!primed.Finish(0,b,"").On("QueryServed"),"prewarming does not prove a query was served");
            var served=new Session();
            served.Observe("Chaser query pool served a request");
            served.Observe("Chaser vector reverb mode=1");
            var infoQueries=served.Finish(0,b,"");
            Check(infoQueries.On("QueryServed") && infoQueries.Number("ReverbMode")==0,"query receipt independent of disabled audio mode");
            Check(!Session.Confirmed(new Bag {["Clean"]="1",["Queries"]="1",["QueryServed"]="1"}) &&
                Session.Confirmed(new Bag {["Clean"]="1"}),"query pooling preserves the working native profile");
            b["Queries"]="0";
            foreach(string policy in modes.Values.Skip(1))
            {
                b["GpuTrial"]=policy;
                var test=Runtime.Plan(s,gpu,new Session(),true).EnvironmentVariables;
                var probe=Runtime.Plan(s,gpu,null,false).EnvironmentVariables;
                Check(Experiments.Variables.Skip(1).Count(k=>test[k]=="1")==1 &&
                    test[Experiments.Variables[Experiments.Id(b)]]=="1" &&
                    !Experiments.Variables.Skip(1).Any(k=>probe[k]!=null),"single play-only policy "+policy);
                Check(!Experiments.Active(Profiles.Preset(b,"Balanced")),"preset resets "+policy);
            }
            b["GpuTrial"]="dxcache";
            Check(Experiments.Reason(uma,b)=="trialNvidia" && Experiments.Reason(null,b)=="trialNvidia",
                "early maintenance requires an NVIDIA adapter");
            b["Generation"]="2x";
            Check(Generation.Eligible(gpu,b) && Generation.Compatible(gpu,b)["GpuTrial"]=="dxcache",
                "process memory maintenance does not replace the presentation backend");
            var choice=b.Copy();
            choice["Adaptive"]="assist";choice["FullPrecompile"]="1";choice["Scale"]="native";
            var proposed=Experiments.Compatible(gpu,choice,"Adaptive");
            Check(proposed.Get("Generation")=="off" && proposed.Get("GpuTrial")=="off" &&
                !proposed.On("FullPrecompile") && proposed.Get("Scale")=="native" &&
                choice["Generation"]=="2x" && choice.On("FullPrecompile"),"assist preview keeps DLAA and the original profile");
            var maintenance=Experiments.Compatible(gpu,choice,"GpuTrial");
            Check(maintenance.Get("Adaptive")=="off" && maintenance.Get("Generation")=="2x" &&
                maintenance.On("FullPrecompile"),"early cache preview keeps compatible generation and warmup");
            Check(Experiments.Compatible(uma,choice,"GpuTrial")==null,"ineligible hardware has no synthetic fix");
            choice["GpuTrial"]="rtguard";choice["Ray"]="off";choice["Cap"]="60";
            var ray=Experiments.Compatible(gpu,choice,"GpuTrial");
            Check(ray.Get("Cap")=="30" && ray.Get("Ray")=="hardware" && ray.Get("Generation")=="off" &&
                choice.Get("Ray")=="off" && choice.Get("Cap")=="60","RT prerequisites only change in explicit preview");
            b["Generation"]="off";b["GpuTrial"]="rtguard";b["Ray"]="off";
            Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"trialRay");
            b["Ray"]="hardware";b["GpuTrial"]="compact";
            Check(Experiments.Reason(uma,b)=="trialSmall" &&
                Experiments.Reason(new Gpu{Vram=10*Space.GiB},b)=="trialSmall","compact VRAM and UMA gate");
            b["Adaptive"]="assist";
            Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"trialSelective");
            b["GpuTrial"]="off";b["FullPrecompile"]="1";
            Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"trialSelective");
            b["FullPrecompile"]="0";b["Generation"]="2x";
            Check(!Generation.Eligible(gpu,b) && !Experiments.Active(Generation.Compatible(gpu,b)),"FG preview disables active policies");
            Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"trialNative");
            b["Generation"]="off";b["Cap"]="60";
            Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"trialNative");
            b["Cap"]="30";
            Check(Runtime.Plan(s,gpu,null,false).EnvironmentVariables["CHASER_ADAPTIVE"]==null,"no learning during preflight");
            string keyA=new string('a',32),keyB=new string('b',32);
            string file=Path.Combine(s.Cache,"pipelines","chaser-assist-v1.txt");
            string Round(bool pressure=false,bool crash=false)
            {
                var session=new Session();
                var e=Runtime.Plan(s,gpu,session,true).EnvironmentVariables;
                Check(e["CHASER_ADAPTIVE"]=="assist" && e["CHASER_PAIR_TRACE"]==null && e["CHASER_TRIAL_MODE"]==null,"no diagnostic dependency");
                session.Observe("Chaser render adapter luid="+gpu.Id);
                session.Observe("host device: D3D12 device made");
                session.Observe("Reflex: low latency mode on");
                session.Observe("DLSS: first frame evaluated input=1280x720 output=1920x1080");
                session.Observe("Chaser assist decision code=1");
                session.Observe("Chaser present block first=1 intervals_us=["+string.Join(",",Enumerable.Repeat("33000",60))+"]");
                session.Observe("Chaser assist wait ms=12 key=\""+keyA+"\"");
                session.Observe("Chaser assist wait ms=38 key=\""+keyB+"\"");
                session.Observe("Chaser assist wait ms=49 key=\""+new string('X',32)+"\"");
                session.Observe("Chaser assist wait ms=50 key=\""+new string('c',32)+"\"");
                if(pressure)session.Pressure++;
                if(!crash){session.Observe("title: ending (suspended)");session.Observe("title: save store idle");}
                var row=session.Finish(crash?1:0,b,gpu.Id,gpu);
                Check(row.Number("AssistCode")==1 && row.Number("Build")==11020 &&
                    row.On("Assist") && !Session.Confirmed(row),"experimental mode protects recovery");
                session.Assist.Save();
                return e["CHASER_ASSIST_KEY"];
            }
            Check(Round()==null && Round()==null && File.ReadAllLines(file).Length==3,"two clean runs before admission");
            Check(Round()==keyB,"bounded repeat rank");
            Check(new AssistHistory().Begin(s.Cache,gpu,b,keyB)==keyA,"exclude startup list");
            Check(Round()==null && Round()==null,"consume before a child starts");
            Check(Round(crash:true)==keyB && Round()==null,"failure does not replay a job");
            Check(Round(true)==null && Round()==null && Round()==null,"pressure invalidates history");
            b["Texture"]="1";
            Check(Round()==null,"different quality does not reuse observations");
            File.AppendAllText(file,"not a key\r\n");
            Check(Round()==null,"malformed history rejected");
            File.WriteAllText(file,new string('X',5000));
            Check(Round()==null && new FileInfo(file).Length==5000,"oversized cache left alone");
            string slow=Path.Combine(s.Cache,"pipelines","chaser-waits.txt");
            string valid=keyA+" 50\r\n"+keyB+" 49\r\n";
            File.WriteAllText(slow,valid);
            Check(new Session().Learn(slow,false)==keyA,"only actual long waits enter the startup list");
            string damaged=valid+new string('a',16385);
            File.WriteAllText(slow,damaged);
            Check(new Session().Learn(slow,true)=="" && File.ReadAllText(slow)==damaged,
                "oversized startup history is neither read into the warm list nor overwritten");
            var x=new Session();
            x.Observe("Chaser present block first=3 intervals_us=[33000,40000,100000]");
            x.Observe("Chaser present block first=6 intervals_us=[250000,33000,49000]");
            x.Observe("Chaser present block first=10 intervals_us=[50000,50001]");
            x.Observe("Chaser indirect sets hits=2 misses=1");
            var p=Profiles.Defaults();p["GpuTrial"]="indirect";
            var r=x.Finish(0,p,"");
            Check(r.Number("Longest40")==3 && r.Number("Over50")==4 && r.Number("Over100")==2 &&
                r.Number("Over250")==1 && r.Number("P95Us")==250000 && r.On("TrialSeen"),"tail thresholds, gaps and trial evidence");
            Check(!Session.Report(r).Contains(keyB),"diagnostics exclude pipeline identifiers");
            var measured=new Session();
            measured.Observe("Chaser assist decision code=4");
            measured.Observe("Chaser assist demand ready=0");
            measured.Observe("Chaser assist result state=1 worker_us=12504");
            measured.Observe("Chaser assist demand ready=1");
            measured.Observe("Chaser assist result state=1 worker_us=3200");
            var cost=measured.Finish(0,b,gpu.Id,gpu);
            Check(cost.Number("AssistWorkerUs")==12504 && cost.Number("AssistDemand")==2 &&
                cost.Number("AssistResult")==1,"only the first demand and assist worker count");
            var ready=new Session();
            ready.Observe("Chaser assist decision code=4");
            ready.Observe("Chaser assist result state=1 worker_us=156");
            ready.Observe("Chaser assist demand ready=1");
            Check(ready.Finish(0,b,gpu.Id,gpu).Number("AssistDemand")==1,"availability on first request");
            var missing=new Session();
            missing.Observe("Chaser assist decision code=4");
            missing.Observe("Chaser assist result state=0 worker_us=5");
            missing.Observe("Chaser assist result state=1 worker_us=99999999999");
            var incomplete=missing.Finish(0,b,gpu.Id,gpu);
            Check(incomplete.On("ModeUnknown") && incomplete.Number("AssistResult")==0 &&
                incomplete.Number("AssistWorkerUs")==0,"queued work alone cannot confirm preparation");
            var failed=new Session();
            failed.Observe("Chaser assist decision code=4");
            failed.Observe("Chaser assist result state=3 worker_us=7500");
            Check(failed.Finish(0,b,gpu.Id,gpu).Number("AssistResult")==3 &&
                !failed.Assist.Healthy,"failed worker cannot seed another assist");
            foreach(var pair in new[]{
                new[]{"compact","Chaser compact geometry allocation"},
                new[]{"indirect","Chaser indirect sets hits=1 misses=3"},
                new[]{"dxcache","Chaser early NVIDIA cache pass views=1 elapsed_ms=412"},
                new[]{"rtguard","Chaser RT lifetime published=1 rejected=0"}})
            {
                var test=new Session();
                p["GpuTrial"]=pair[0];
                test.Observe("Chaser indirect sets hits=0 misses=30");
                test.Observe("Chaser RT lifetime published=0 rejected=3");
                test.Observe("Chaser early NVIDIA cache pass views=0 elapsed_ms=501");
                Check(!test.Finish(0,p,"").On("TrialSeen"),"no activity inferred from configuration "+pair[0]);
                var active=new Session();
                active.Observe(pair[1]);
                Check(active.Finish(0,p,"").On("TrialSeen"),"verified activity "+pair[0]);
            }
            // The profile is a request. Only the matching host may confirm it.
            var diagnostic=Profiles.Defaults();
            diagnostic["Model"]="auto";diagnostic["Background"]="1";diagnostic["DriverCache"]="warm";
            var absent=new Session();
            const string made=" INFO larp_gpu::dlss: DLSS: feature made render=1280x720 output=1920x1080 perf_quality=1 preset=\"K\" flags=0x4b ray_reconstruction=false";
            const string applied=" INFO larp_gpu::host: D3D12 background processing mode applied mode=no-work";
            const string monitor=" INFO larp_gpu::drivercache: Chaser driver cache monitoring";
            absent.Observe("title said: "+applied);
            absent.Observe("title said: "+made);
            absent.Observe(applied.Replace("no-work","allowed"));
            absent.Observe("title said: "+monitor);
            var unconfirmed=Session.Numeric(absent.Finish(0,diagnostic,""));
            Check(unconfirmed.Number("DriverLimit")==1 && unconfirmed.Number("CacheAction")==0 &&
                unconfirmed.Number("SrHint")==0 && unconfirmed.On("ModeUnknown"),"driver configuration and title output are not evidence");
            var accepted=new Session();
            accepted.Observe(made);
            accepted.Observe(made.Replace("\"K\"","\"M\"").Replace("=false","=true"));
            accepted.Observe(applied);
            accepted.Observe(monitor);
            accepted.Observe(" INFO larp_gpu::drivercache: driver shader cache: startup warm-map probe=true status=\"compiled\" views=3 warm_mapped=true");
            var ran=Session.Numeric(accepted.Finish(0,diagnostic,""));
            Check(ran.Number("DriverLimit")==2 && ran.Number("CacheAction")==3 && ran.Number("SrHint")==11 &&
                ran.Number("CachePolicy")==2 && ran.On("ModelAuto"),"driver accepted the request and RR did not replace the SR hint");
            var blocked=new Session();
            blocked.Observe(" INFO larp_gpu::host: D3D12 background processing mode unchanged. no-work and no-profiling require Developer Mode mode=no-work hresult=HRESULT(0x887A002D)");
            blocked.Observe(" INFO larp_gpu::drivercache: driver shader cache: startup warm-map probe=true status=\"compiled\" views=0 mapped_mb=0 warm_mapped=false");
            var unavailable=Session.Numeric(blocked.Finish(0,diagnostic,""));
            Check(unavailable.Number("DriverLimit")==4 && unavailable.Number("CacheAction")==6,
                "missing component and successful compile without a warm mapping");
            var low=new Session();
            low.Observe(" INFO larp_gpu::host: D3D12 background processing mode unchanged. no-work and no-profiling require Developer Mode mode=no-work hresult=HRESULT(0x80070005)");
            low.Observe(monitor);
            low.Observe(" INFO larp_gpu::drivercache: driver shader cache: insufficient or unknown RAM headroom, keeping compiles on workers");
            low.Observe(" INFO larp_gpu::drivercache: driver shader cache: startup warm-map probe=false status=\"clamp warmed\"");
            var decline=Session.Numeric(low.Finish(0,diagnostic,""));
            Check(decline.Number("DriverLimit")==3 && decline.Number("CacheAction")==4,"driver decline and partial cache warm retained");
            var watched=new Session();
            diagnostic["DriverCache"]="pressure";diagnostic["Background"]="0";
            watched.Observe(applied);
            watched.Observe(monitor);
            watched.Observe(" INFO larp_gpu::drivercache: driver shader cache: startup warm-map probe=false status=\"already mapped\"");
            watched.Observe(" INFO larp_gpu::drivercache: driver shader cache: advancing check under sustained startup RAM pressure look=2");
            var advanced=Session.Numeric(watched.Finish(0,diagnostic,""));
            Check(advanced.Number("DriverLimit")==0 && advanced.Number("CachePolicy")==1 && advanced.Number("CacheAction")==2,
                "pressure check separate from mapped-page and driver override claims");
            var early=new Session();
            early.Observe("Chaser early NVIDIA cache pass views=1 elapsed_ms=421");
            early.Observe("Chaser early NVIDIA cache pass views=1 elapsed_ms=464");
            p["GpuTrial"]="dxcache";
            var seen=early.Finish(0,p,"");
            Check(seen.Number("CachePasses")==2 && seen.Number("CacheWorkerMs")==885,"background time is summed separately");
        }
    }
}
