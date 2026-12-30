using System;
using System.IO;
using System.Linq;

namespace Chaser
{
    internal static partial class Checks
    {
        // Header-only WPF test data. The host has a separate real DLL load test.
        internal static void TestPlugin(string path,byte version)
        {
            byte[] data=new byte[512];
            data[0]=77;data[1]=90;data[60]=128;data[128]=80;data[129]=69;
            data[132]=100;data[133]=134;data[151]=32;data[152]=11;data[153]=2;data[511]=version;
            File.WriteAllBytes(path,data);
        }
        static void Verify1041()
        {
            var s=new Store(Path.Combine(Output,"Mods "+Files.Id()),"en");
            s.Install["Game"]=Output;s.Install["Shaders"]=Output;
            var gpu=new Gpu{Vendor=0x10de,Shader=0x66,Supported=true,Dxr=11,Name="NVIDIA GeForce RTX 5060",Id="17"};
            var ada=new Gpu{Vendor=0x10de,Shader=0x66,Supported=true,Dxr=11,Name="NVIDIA GeForce RTX 4060"};
            var b=s.Saved;
            Check(!Profiles.Nonstandard(b) && !Generation.Extra(b).Any() && !Generation.Requested(b),"1041 default stays native");
            var legacy=b.Copy();
            foreach(string key in new[]{"Warp","WarpReach","Reconstruct","Dred","MipBias","KeptMips","AsyncCompute","Subrender",
                "WeatherFix","RainFix","FirstPerson","DrawScale","TrafficDensity","CrowdDensity","AimVignette","DarkEdges"})legacy.Remove(key);
            legacy["Generation"]="2x";legacy["Scale"]="native";legacy["LeanPreload"]="predictive";
            legacy.Save(s.ProfileFile);
            var upgraded=new Store(s.Root,"en");
            Check(upgraded.Saved["Scale"]=="native" && upgraded.Saved["Generation"]=="2x" && upgraded.Saved["LeanPreload"]=="predictive" &&
                !Generation.Extra(upgraded.Saved).Any() && !Profiles.Nonstandard(upgraded.Saved) && Bag.Read(s.ProfileFile).Same(legacy),
                "104 profile opens without rewriting it or enabling new experiments");
            b["Warp"]="1";b["Reconstruct"]="1";b["Generation"]="3x";
            Check(Generation.ExtraReason(gpu,b)=="" && Generation.Eligible(gpu,b) && Generation.Reason(ada,b)=="fgMultiOnly","native multiplier gating");
            Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"extraMissing");
            Check(Generation.SetupReason(gpu,b)=="" && Generation.SetupReason(ada,b)=="fgMultiOnly",
                "setup checks multiplier before requesting an optional runtime");
            var blocked=b.Copy();
            blocked["Generation"]="off";blocked["Reconstruct"]="0";blocked["Upscaler"]="off";
            Check(Generation.SetupReason(gpu,blocked)=="warpNeeds","standalone warp requires an upscaler before setup");
            blocked["Upscaler"]="dlss";
            Check(Generation.SetupReason(gpu,blocked)=="" && Generation.SetupReason(null,blocked)=="fgRtx",
                "standalone warp is eligible on a supported adapter without generation");
            blocked["Generation"]="xess";
            Check(Generation.SetupReason(gpu,blocked)=="warpNeeds","XeSS cannot request Frame Warp setup");
            blocked["Generation"]="opti";
            Check(Generation.SetupReason(gpu,blocked)=="extraOpti","OptiScaler cannot request NVIDIA extras");
            blocked["Generation"]="off";blocked["Warp"]="0";blocked["Reconstruct"]="1";blocked["Ray"]="off";
            Check(Generation.SetupReason(gpu,blocked)=="rrNeeds","RT is required before requesting reconstruction setup");
            b["Generation"]="xess";Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"warpNeeds");
            b["Generation"]="opti";Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"extraOpti");
            b["Generation"]="off";b["Ray"]="off";Reject(()=>Runtime.Plan(s,gpu,new Session(),true),"rrNeeds");
            b["Ray"]="hardware";b["Generation"]="4x";b["WeatherFix"]="1";b["RainFix"]="1";b["Model"]="L";b["TrafficDensity"]="0.75";b["MipBias"]="auto-soft";
            Check(Profiles.Import(Profiles.Export(b)).On("Warp") && Profiles.Import(Profiles.Export(b))["TrafficDensity"]=="0.75","1041 profile round trip");
            var session=new Session{FgAttempt=true,Mods=true};
            session.Observe("DLSS frame generation: running status=0x0 presented_each=2");
            Check(!session.Finish(0,b,"17").On("FgReported"),"2x does not certify 4x");
            session.Observe("DLSS frame generation: running status=0x0 presented_each=4");
            session.Observe("Ray Reconstruction: first frame evaluated");
            session.Observe("frame warp (Reflex 2): telemetry warped=1");
            session.Observe("mod loaded mod_name=example");
            var row=Session.Numeric(session.Finish(0,b,"17"));
            Check(row.On("FgReported") && row.On("WarpSeen") && row.On("RrSeen") && row.On("ModsLoaded") &&
                row.On("Tuned") && !Session.Confirmed(row),"numeric experiment and plugin evidence");
            b["Generation"]="off";b["Warp"]="0";b["Reconstruct"]="0";
            var env=Runtime.Plan(s,gpu,new Session(),true).EnvironmentVariables;
            Check(env["LARP_RAIN_FIX"]=="1" && env["LARP_WEATHER_FIX"]=="1" && env["LARP_DLSS_PRESET"]=="L","weather and DLSS model L");
            Check(env["LARP_TRAFFIC_DENSITY"]=="0.75" && env["LARP_MIP_BIAS"]=="auto-soft" && env["LARP_D3D12_DRED"]==null,"world and texture overrides");
            var lib=new ModLibrary(s.User);
            string name="Sample.asi",source=Path.Combine(s.Root,name);
            Check(!ModLibrary.Plugin("../x.dll") && !ModLibrary.Plugin("x.zip") && !ModLibrary.Plugin("x.dll:y.asi"),"single native filename only");
            File.WriteAllText(source,"invalid");
            try{lib.Install(source,Files.Hash(source));throw new Exception("accepted invalid image");}catch(InvalidDataException){}
            TestPlugin(source,1);string old=Files.Hash(source);
            lib.Install(source,old);lib.Toggle(name,true);
            TestPlugin(source,2);lib.Install(source,Files.Hash(source));
            string previous=Directory.GetFiles(Path.Combine(lib.Root,"Previous"),name,SearchOption.AllDirectories).Single();
            Check(!lib.Entries(true).Any() && lib.Entries(false).Single()==name && Files.Hash(previous)==old,"disabled update with backup");
            Check(lib.LastBackup()==previous,"quick restore finds updated plugin");
            lib.Install(previous,old);lib.Toggle(name,false);
            Check(Files.Hash(lib.FileFor(name,true))==old,"restore previous mod");
            using(var selection=new ModSelection(s.User))
            {
                var plan=Runtime.Plan(s,gpu,new Session(),true);
                Check(plan.EnvironmentVariables["LARP_NO_MODS"]=="1" && plan.EnvironmentVariables["CHASER_MOD_FILES"]==null && plan.EnvironmentVariables["LARP_ASI_HOST"]==null,"regular Play stays clean");
                selection.Apply(plan);
                Check(plan.EnvironmentVariables["LARP_MODS_DIR"]==lib.Root && plan.EnvironmentVariables["CHASER_MOD_FILES"]==name &&
                    plan.EnvironmentVariables["LARP_NO_MODS"]=="0" && plan.EnvironmentVariables["LARP_ASI_HOST"]==ProviderCatalog.Current.loader,"explicit isolated selection");
                plan.EnvironmentVariables["CHASER_OPTISCALER"]="1";
                try{selection.Apply(plan);throw new Exception("mixed plugin hosts");}catch(InvalidOperationException){}
                try{selection.Apply(Runtime.Plan(s,gpu,null,false));throw new Exception("modded probe");}catch(InvalidOperationException){}
                try{File.WriteAllText(lib.FileFor(name,true),"invalid");throw new Exception("unlocked plugin");}catch(IOException){}
            }
            lib.Remove(name,true);
            Check(!lib.Entries(true).Any() && !lib.Entries(false).Any(),"remove mod");
            VerifyPackages(s,gpu);
        }
    }
}
