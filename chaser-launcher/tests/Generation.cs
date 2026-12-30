using System;
using System.IO;
using System.Linq;

namespace Chaser
{
    internal static partial class Checks
    {
        static void VerifyGeneration(Store store,Gpu current,Gpu other)
        {
            var p=store.Saved.Copy();
            var blackwell=new Gpu{Vendor=0x10de,Shader=0x66,Supported=true,Name="NVIDIA GeForce RTX 5060",Id="17",Dxr=11};
            var forty=new Gpu{Vendor=0x10de,Shader=0x66,Supported=true,Name="GeForce RTX 4090",Id="18",Dxr=11};
            Check(Generation.Modes.Take(9).SequenceEqual("off|2x|fsr|xess|opti|3x|4x|xess3|xess4".Split('|')) &&
                Generation.Modes.SequenceEqual(Profiles.Options.Single(o=>o.Key=="Generation").Values) &&
                Generation.Choices(blackwell,"off").Take(4).SequenceEqual("off|2x|3x|4x".Split('|')) &&
                !Generation.Choices(forty,"off").Any(Generation.NvidiaMulti) &&
                !Generation.Choices(blackwell,"off").Any(Generation.IntelMulti),"stable FG indexes and provider grouping");
            foreach(string mode in new[]{"3x","4x"})
            {
                var multi=Profiles.Defaults();multi["Generation"]=mode;
                Check(Generation.Eligible(blackwell,multi) && Generation.Dlss(multi) && !Generation.Xe(Generation.Id(multi)) &&
                    Generation.Reason(forty,multi)=="fgMultiOnly" && Hardware.ForAdapter(forty,multi)["Generation"]=="off" &&
                    Hardware.ForAdapter(blackwell,multi)["Generation"]==mode && Profiles.Import(Profiles.Export(multi))["Generation"]==mode,
                    mode+" eligibility, profile and adapter changes");
                var run=new Session{FgAttempt=true};
                int rate=mode[0]-'0';
                string prefix="DLSS frame generation: running status=0x0 presented_each="+rate;
                run.Observe(prefix+" active_generated=1 accepted_interval=true most_generated=5");
                run.Observe(prefix+" active_generated="+(rate-1)+" accepted_interval=false most_generated=5");
                Check(!run.Finish(0,multi,"17").On("FgReported"),mode+" mismatched or rejected intervals do not confirm");
                run.Observe(prefix+" active_generated="+(rate-1)+" accepted_interval=true most_generated=5");
                run.Observe("DLSS frame generation: running status=0x0 presented_each=2 active_generated=1 accepted_interval=true most_generated=5");
                var result=run.Finish(0,multi,"17");
                Check(result.On("FgReported") && result.Number("DlssActive")==2 && result.Number("DlssLimit")==6 &&
                    !Session.Confirmed(result),mode+" observed match and later lower rate stay distinct");
            }
            var old=new Gpu{Vendor=0x10de,Shader=0x66,Supported=true,Name="NVIDIA GeForce RTX 2060"};
            var ampere=new Gpu{Vendor=0x10de,Shader=0x66,Supported=true,Name="NVIDIA GeForce RTX 3070 Ti"};
            var ada=new Gpu{Vendor=0x10de,Shader=0x66,Supported=true,Name="NVIDIA GeForce RTX 4060 Laptop GPU"};
            Check(Generation.OlderRtx(old) && Generation.OlderRtx(ampere) && !Generation.OlderRtx(ada) &&
                !Generation.Eligible(old,p) && Generation.Eligible(ada,p),"model K advice and NVIDIA 2x eligibility");
            p["Hdr"]="1";p["Vsync"]="1";p["Cap"]="60";p["Reflex"]="off";p["Upscaler"]="off";
            var legacy=new Gpu{Vendor=0x1002,Shader=0x66,Supported=true,Name="Radeon",Dxr=0};
            var defaults=Profiles.Defaults();
            defaults["Generation"]="opti";
            var native=Hardware.ForAdapter(legacy,defaults);
            Check(native["Upscaler"]=="off" && native["Reflex"]=="off" && native["Ray"]=="off" &&
                !Generation.Requested(native) && defaults["Upscaler"]=="dlss" && defaults["Generation"]=="opti",
                "non-RTX preview works without add-ons and preserves original");
            defaults["Upscaler"]="fsr";defaults["Generation"]="xess";
            var alternate=Hardware.ForAdapter(legacy,defaults);
            Check(alternate["Upscaler"]=="fsr" && alternate["Generation"]=="xess" &&
                Generation.Compatible(legacy,defaults)["Ray"]=="off","preserve compatible choices and avoid unsupported RT");
            Check(Hardware.ForAdapter(current,store.Saved).Same(store.Saved),"NVIDIA reference unchanged");
            var adjusted=Generation.Compatible(current,p);
            Check(!Generation.Eligible(current,p) && Generation.Eligible(current,adjusted) &&
                p.On("Vsync") && p.On("Hdr") && p["Reflex"]=="off","compatible settings are a preview");
            adjusted["Vsync"]="1";
            Check(Generation.Reason(current,adjusted)=="fgSync","specific VSync advice");
            string missing=Path.Combine(Output,"test-"+Files.Id());
            Directory.CreateDirectory(missing);
            File.WriteAllText(Path.Combine(missing,"OptiScaler.dll"),"wrong");
            var opti=store.Saved.Copy();opti["Generation"]="opti";
            var addon=Generation.Required(opti).Last();
            Reject(()=>addon.Import(store.User,missing),"fgWrongFiles");
            Check(!Directory.Exists(Path.Combine(store.User,"OptiScaler")),"rejected import leaves no plugin");
            Environment.SetEnvironmentVariable("CHASER_OPTISCALER","1");
            foreach(string mode in new[]{"fsr","xess","opti"})
            {
                var alt=store.Saved.Copy();alt["Generation"]=mode;
                Check(Generation.Eligible(old,alt) && Generation.Eligible(ampere,alt) &&
                    !Generation.Eligible(other,alt) && Profiles.Import(Profiles.Export(alt))["Generation"]==mode,mode+" alternate backend");
                var orig=store.Saved;
                store.Saved=alt;
                var e=Runtime.Plan(store,old,new Session(),true).EnvironmentVariables;
                store.Saved=orig;
                Check(e["LARP_FRAME_GENERATION"]=="0" && e["LARP_XESS_FG"]=="0" && e["CHASER_OPTISCALER"]==null &&
                    e["LARP_FSR_PATH"]==null && e["LARP_XESS_PATH"]==null && e["LARP_NO_MODS"]=="1",mode+" missing files keep native output");
                var trial=new Session{Device=true,RenderId="17",Ended=true,Idle=true,Dlss=true,FgAttempt=true};
                trial.Observe("Chaser present block first=2 intervals_us=[33333, 50000]");
                trial.Observe("DLSS frame generation: running status=0x0 presented_each=2");
                Check(!trial.Finish(0,alt,"17").On("FgReported"),mode+" ignores unrelated reports");
                trial.Observe(mode=="fsr"?"FSR frame generation: first dispatch submitted":
                    mode=="xess"?"XeSS frame generation: generating shown=2":"Chaser OptiScaler 0.9.5 loaded");
                var row=trial.Finish(0,alt,"17");
                Check(row.On("FgRequested") && row.On("FgReported")==(mode!="opti") && row.On("OptiLoaded")==(mode=="opti") &&
                    row.Number("Over50")==1 && !Session.Confirmed(row),mode+" telemetry cannot replace native recovery");
            }
            Environment.SetEnvironmentVariable("CHASER_OPTISCALER",null);
            var fsr=Profiles.Defaults();fsr["Generation"]="xess";fsr["Scale"]="native";
            var cross=Generation.Compatible(other,fsr);
            Check(cross["Scale"]=="quality" && cross["Upscaler"]=="fsr" && cross["Reflex"]=="off" &&
                Generation.Eligible(other,cross) && Generation.Required(cross).Count()==2,"FSR upscaler and XeLL on other GPUs");
            cross["Scale"]="native";
            Reject(()=>Profiles.Validate(cross),"invalidProfile");
            cross["Scale"]="quality";cross["Generation"]="off";
            var m=new Session{Device=true,RenderId="17",Ended=true,Idle=true};
            m.Observe("Chaser present block first=1 intervals_us=[33333]");
            m.Observe("FSR: first frame evaluated input=1280x720 output=1920x1080");
            var fr=m.Finish(0,cross,"17");
            Check(fr.On("FsrEvaluated") && !fr.On("Dlss") && !fr.On("Unverified") && !Session.Confirmed(fr),
                "FSR telemetry and recovery isolation");
            var crash=new Session{Device=true,RenderId="17",Stage="playing"};
            crash.Sample(123,456*Space.MiB,789*Space.MiB);
            crash.Observe(@" ERROR unreleased path C:\secret\private; device removed: test (0x887A0007); private details");
            var failed=crash.Finish(unchecked((int)0x887A0005),opti,"17",current,"nvActive");
            failed["Name"]="secret";failed["Extra"]="raw log";failed["Driver"]="other";
            string report=Session.Report(failed);
            Check(report.Contains("gpuLost / playing") && report.Contains("DXGI_ERROR_DEVICE_RESET") &&
                report.Contains("MinFreeRam = 456") && report.Contains("NvHeap = 1") && !report.Contains("secret") &&
                !report.Contains("private") && !report.Contains("raw log") && !report.Contains("other"),"safe copy report");
            Check(Session.DeviceCodes(new Bag{["Exit"]="-1073741819"}).Contains("STATUS_ACCESS_VIOLATION") &&
                !Session.DeviceCodes(new Bag{["Exit"]="1"}).Contains("DXGI"),"non-GPU exit classification");
        }

        // Opt-in test with externally provisioned official DLLs, never in the repo.
        static void CheckComponents(string source,string optional)
        {
            var s=new Store(Path.Combine(Output,"Components "+Files.Id()),"en");
            s.Install["Game"]=Output;s.Install["Shaders"]=Output;
            var gpu=new Gpu{Vendor=0x10de,Shader=0x66,Supported=true,Name="NVIDIA GeForce RTX 5060",Id="17"};
            foreach(string mode in Generation.Modes.Skip(1).Where(x=>x!="xess3" && x!="xess4"))
            {
                s.Saved["Generation"]=mode;
                foreach(var c in Generation.Required(s.Saved))
                {
                    if(!c.Verified(s.User))
                    {
                        Check(c.Bundled(s.Root)==null,"no bundle "+c.Version);
                        string bundleDir=Path.Combine(s.Root,"Components",c.Folder);
                        Directory.CreateDirectory(bundleDir);
                        foreach(string name in c.Names.Split('\n'))
                            File.Copy(Path.Combine(source,c.Folder,name),Path.Combine(bundleDir,name));
                        File.WriteAllText(Path.Combine(bundleDir,"LICENSE.txt"),"test notice");
                        c.Import(s.User,c.Bundled(s.Root));
                        Check(!File.Exists(Path.Combine(s.User,c.Folder,"LICENSE.txt")),"only pinned files "+c.Version);
                    }
                    Check(c.Verified(s.User),"pinned import "+c.Version);
                    Reject(()=>c.Import(s.User,Path.Combine(source,c.Folder)),"fgExisting");
                }
                var e=Runtime.Plan(s,gpu,new Session(),true).EnvironmentVariables;
                Check(e["LARP_NO_MODS"]=="1" && e["LARP_FRAME_WARP"]=="off" &&
                    e["LARP_FRAME_GENERATION"]==(Generation.Dlss(s.Saved)?mode.Substring(0,1):mode=="fsr"?"2":"0") &&
                    (e["LARP_STREAMLINE_DIR"]!=null)==Generation.Dlss(s.Saved) && (e["LARP_FSR_PATH"]!=null)==(mode=="fsr") &&
                    (e["LARP_XESS_FG"]=="2" && e["LARP_REFLEX"]=="off")== (mode=="xess") &&
                    (e["CHASER_OPTISCALER"]=="1")== (mode=="opti"),mode+" single generator");
                foreach(var safe in new[]{Runtime.Plan(s,gpu,null,false),Runtime.Plan(s,gpu,new Session(),true,false)})
                    Check(safe.EnvironmentVariables["CHASER_OPTISCALER"]==null && safe.EnvironmentVariables["LARP_XESS_FG"]=="0" &&
                        safe.EnvironmentVariables["LARP_FRAME_GENERATION"]=="0",mode+" preflight / declined");
            }
            if(optional!=null)
            {
                gpu.Dxr=11;
                Check(!s.Saved.On("RawReflections"),"raw reflections default off");
                s.Saved["RawReflections"]="1";
                s.Saved["Warp"]="1";s.Saved["Reconstruct"]="1";s.Saved["WarpReach"]="2.5";
                foreach(var c in Generation.Extra(s.Saved))c.Import(s.User,Path.Combine(optional,c.Folder));
                foreach(string mode in new[]{"off","2x","3x","4x"})
                {
                    s.Saved["Generation"]=mode;
                    var e=Runtime.Plan(s,gpu,new Session(),true).EnvironmentVariables;
                    Check(e["LARP_FRAME_WARP"]=="on" && e["LARP_FRAME_WARP_MAX_DEG"]=="2.5" &&
                        (e["LARP_FRAME_WARP_WITH_FG"]=="1")== (mode!="off") && e["LARP_RR"]=="on" && e["LARP_RR_RAW"]=="1" &&
                        File.Exists(Path.Combine(e["CHASER_RR_PATH"],"nvngx_dlssd.dll")) &&
                        File.Exists(Path.Combine(e["LARP_LATEWARP_PATH"],"nvngx_latewarp.dll")),mode+" verified warp and RR");
                }
                var probe=Runtime.Plan(s,gpu,null,false).EnvironmentVariables;
                Check(probe["LARP_FRAME_WARP"]=="off" && probe["LARP_RR"]=="off" && probe["LARP_RR_RAW"]=="0" && probe["LARP_LATEWARP_PATH"]==null &&
                    probe["CHASER_RR_PATH"]==null,"no extra files during probe");
                File.WriteAllText(Path.Combine(s.User,"Latewarp","unexpected.dll"),"unexpected");
                Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"extraMissing");
                s.Saved["Warp"]="0";s.Saved["Reconstruct"]="0";
                s.Saved["Generation"]="off";
                Check(Runtime.Plan(s,gpu,new Session(),true).EnvironmentVariables["LARP_RR_RAW"]=="0","raw requires reconstruction");
                s.Saved["RawReflections"]="0";
            }
            s.Saved["Upscaler"]="fsr";s.Saved["Reflex"]="off";
            var amd=new Gpu{Vendor=0x1002,Name="Radeon",Supported=true,Shader=0x66,Id="9"};
            foreach(string mode in new[]{"off","fsr","xess"})
            {
                s.Saved["Generation"]=mode;
                var plan=Runtime.Plan(s,amd,new Session(),true).EnvironmentVariables;
                Check(plan["LARP_UPSCALER"]=="fsr" && plan["LARP_UPSCALER_SCALE"]=="0.6666666666666666" &&
                    plan["LARP_FSR_PATH"]!=null && plan["LARP_DLSS_PRESET"]==null && plan["LARP_REFLEX"]=="off" &&
                    (mode=="fsr")== (plan["LARP_FRAME_GENERATOR"]=="fsr") && (mode=="xess")== (plan["LARP_XESS_FG"]=="2"),
                    "cross-vendor plan "+mode);
            }
            var arc=new Gpu{Vendor=0x8086,Name="Intel Arc",Supported=true,Shader=0x66,Id="11"};
            foreach(string mode in new[]{"xess3","xess4"})
            {
                s.Saved["Generation"]=mode;
                var env=Runtime.Plan(s,arc,new Session(),true).EnvironmentVariables;
                Check(env["LARP_XESS_FG"]==mode.Substring(4) && env["LARP_REFLEX"]=="off" &&
                    Generation.Reason(amd,s.Saved)=="fgArcOnly",mode+" Arc only");
                var run=new Session{FgAttempt=true};
                run.Observe("XeSS frame generation: generating shown="+mode.Substring(4));
                Check(run.Finish(0,s.Saved,arc.Id).On("FgReported"),mode+" exact telemetry");
            }
            s.Saved["Upscaler"]="dlss";s.Saved["Generation"]="opti";
            string dir=Path.Combine(s.User,"OptiScaler");
            File.AppendAllText(Path.Combine(dir,"OptiScaler.ini"),"\n[Plugins]\nLoadAsiPlugins=true");
            Check(!Generation.Ready(gpu,s.Saved,s.User),"modified OptiScaler configuration rejected");
            File.WriteAllText(Path.Combine(s.User,"FSR","unexpected.dll"),"unexpected");
            s.Saved["Generation"]="fsr";
            Check(!Generation.Ready(gpu,s.Saved,s.User),"unexpected optional files rejected");
        }
    }
}
