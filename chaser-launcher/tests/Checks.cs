using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Chaser
{
    internal static partial class Checks
    {
        public static string Output, Pack, Game;
        static int passed;
        public static void Check(bool test,string name)
        {
            if(!test)throw new Exception("FAIL "+name);
            Console.WriteLine("PASS "+name);passed++;
        }
        public static void Reject(Action action,string expected)
        {
            try {action();}
            catch(InvalidDataException e){Check(e.Message==expected,expected+" rejected as "+e.Message);return;}
            throw new Exception("Unexpected acceptance "+expected);
        }
        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                Program.RestrictDllSearch();
                if(args.Length<2)throw new Exception("Checks <unit|ui|route|setup-only|check|shaders|online|tools> <external test folder>");
                Output=Path.GetFullPath(args[1]);
                if(Files.InCheckout(Output))throw new Exception("Checks require an external QA directory");
                Directory.CreateDirectory(Output);
                if(args[0]=="unit"){Unit();return Summary();}
                if(args[0]=="components" && (args.Length==3 || args.Length==4)){CheckComponents(args[2],args.Length==4?args[3]:null);return Summary();}
                if(args[0]=="online")
                {
                    bool installed=args.Length>2 && args[2]=="installed";
                    string compiler=installed?Package.InstalledCompiler():null;
                    if(installed && compiler==null)throw new Exception("Test requires exact installed DXC");
                    var root=Path.Combine(Output,"Шейдеры "+Files.Id());
                    Directory.CreateDirectory(root);
                    string old=Path.Combine(root,"shader-replace");Directory.CreateDirectory(old);
                    File.WriteAllText(Path.Combine(old,"incomplete.txt"),"keep");
                    var stages=new HashSet<string>();
                    int compiled=0;
                    var folder=Package.Prepare(root,compiler,(key,n,total)=>{
                        if(stages.Add(key))Console.WriteLine(key);
                        if(key=="compileSource")compiled=n;
                    },CancellationToken.None);
                    Check(stages.Contains("fetchSources") && stages.Contains("fetchTools")!=installed,"only expected downloads");
                    Package.CheckManifest(folder,"pack",true);
                    Check(compiled==108 && Directory.GetFiles(folder).Length==177,"verified 108 shaders and 69 sidecars");
                    Check(Directory.GetDirectories(root).Length==2 && File.ReadAllText(Path.Combine(old,"incomplete.txt"))=="keep","staging removed, existing files preserved");
                    Check(Package.Prepare(root,null,(k,n,t)=>{throw new Exception("unexpected network");},CancellationToken.None)==folder,"reuses verified repaired pack offline");
                    return Summary();
                }
                if(args[0]=="tools")
                {
                    var path=Path.Combine(Output,"tools-"+Files.Id());Directory.CreateDirectory(path);
                    Check(File.Exists(Package.ExtractTools(args[2],path)) && Directory.GetFiles(path).Length==3,"full SDK response works");
                    return Summary();
                }
                if(args[0]=="shaders")
                {
                    string build=Path.Combine(Output,"pack-source-"+Files.Id());
                    int count=0;
                    string folder=Package.MakePack(args[2],build,(done,total)=>count=done,System.Threading.CancellationToken.None);
                    Package.CheckManifest(folder,"pack",true);
                    Check(count==108 && Directory.GetFiles(folder).Length==177,"pinned source matches all replacement and sidecar hashes");
                    Check(Directory.GetDirectories(build).Length==1,"source staging removed");
                    return Summary();
                }
                var app=new Application {Resources=Design.Theme(),ShutdownMode=ShutdownMode.OnExplicitShutdown};
                Package.Runtime();
                var h=Hardware.Discover("");
                Console.WriteLine("CPU {0}  display {1} {2}x{3}@{4} RAM {5} commit {6}",h.Cpu,h.Display,h.Width,h.Height,h.Hertz,h.AvailableRam,h.Commit);
                foreach(var gpu in h.Adapters)Console.WriteLine("GPU {0} {1}  {2} DXR {3} UMA {4} driver {5} owner {6}",gpu.Name,gpu.Id,gpu.Supported,gpu.Dxr,gpu.Uma,gpu.Driver,h.Owner(h.Display)==gpu);
                Pack=Package.FindPack();Game=Package.FindGame(Pack);
                if(args[0]=="ui") {Ui(h);app.Shutdown();return Summary();}
                if(args[0]=="check") {Preflight(h);app.Shutdown();return Summary();}
                return Route(args,h,app);
            }
            catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
        public static int Summary(){Console.WriteLine("Checks passed "+passed);return 0;}
        static void Unit()
        {
            int runs=0;
            Check(NvidiaProfile.Apply(()=>"nvActive",admin=>++runs)=="nvActive" && runs==0,"active NVIDIA profile untouched");
            Check(NvidiaProfile.Apply(()=>"nvUnknown",admin=>++runs)=="nvUnknown" && runs==0,"unknown profile untouched");
            Check(NvidiaProfile.CanConfigure(false,0) && NvidiaProfile.CanConfigure(true,1) &&
                !NvidiaProfile.CanConfigure(true,0) && !NvidiaProfile.CanConfigure(false,1) &&
                !NvidiaProfile.CanConfigure(true,2),"driver offer matches the single-application write guard");
            Check(NvidiaProfile.Apply(()=>runs==2?"nvActive":"nvMissing",admin=>{runs++;return admin?0:2;})=="nvActive" && runs==2,"permission retry and readback");
            runs=0;
            Check(NvidiaProfile.Apply(()=>"nvMissing",admin=>{runs++;return 0;})=="nvMissing" && runs==1,"do not trust command success alone");
            var nvPrefs=new Bag();
            Check(NvidiaProfile.ShouldOffer(nvPrefs,"nvMissing",()=>0),"new install offers the fix");
            nvPrefs["NvidiaOffered"]="1";
            Check(!NvidiaProfile.ShouldOffer(nvPrefs,"nvMissing",()=>2) &&
                NvidiaProfile.ShouldOffer(nvPrefs,"nvMissing",()=>1),"upgrade distinguishes lost setting from previous refusal");
            nvPrefs["NvLastActive"]="0";
            Check(!NvidiaProfile.ShouldOffer(nvPrefs,"nvMissing",()=>1),"refusal overrides older verified history");
            nvPrefs["NvLastActive"]="1";
            Check(NvidiaProfile.ShouldOffer(nvPrefs,"nvMissing",()=>0) &&
                !NvidiaProfile.ShouldOffer(nvPrefs,"nvActive",()=>0) &&
                !NvidiaProfile.ShouldOffer(nvPrefs,"nvUnknown",()=>0),"only a verified missing setting warrants a repeat prompt");
            Console.WriteLine("Driver readback "+NvidiaProfile.State());
            var staging=Path.Combine(Output,"cancel-"+Files.Id());
            var invalid=Path.Combine(Output,"invalid-"+Files.Id()+".bin");
            File.WriteAllText(invalid,"not a compiler");
            Reject(()=>Package.ExtractTools(invalid,staging),"downloadMismatch");
            Check(!Directory.Exists(staging),"untrusted payload never extracted");
            using(var cancel=new CancellationTokenSource())
            {
                cancel.Cancel();
                try { Package.Prepare(staging,null,(k,n,t)=>{throw new Exception("unexpected request");},cancel.Token);throw new Exception("not cancelled"); }
                catch(OperationCanceledException) {Check(!Directory.Exists(staging),"cancel before network");}
            }
            using(var cancel=new CancellationTokenSource())
            {
                try { Package.Prepare(staging,null,(k,n,t)=>cancel.Cancel(),cancel.Token);throw new Exception("not cancelled"); }
                catch(OperationCanceledException) {Check(!Directory.EnumerateFileSystemEntries(staging).Any(),"cancel cleans the setup folder");}
            }
            var a=Bag.Parse(Files.Asset("English"),true);var b=Bag.Parse(Files.Asset("Russian"),true);
            Check(a.Keys.SequenceEqual(b.Keys) && a.Count>400,"locale parity");
            Check(a.Keys.All(k=>Regex.Matches(a[k],@"\{\d+\}").Cast<Match>().Select(m=>m.Value).OrderBy(x=>x)
                .SequenceEqual(Regex.Matches(b[k],@"\{\d+\}").Cast<Match>().Select(m=>m.Value).OrderBy(x=>x))),"locale placeholders");
            Check(Profiles.Options.Concat(Profiles.Controls).All(o=>a.ContainsKey("hint."+o.Key)&&a.ContainsKey("option."+o.Key)),"option captions");
            Check(Profiles.Actions.All(k=>a.ContainsKey("key."+k) && Bindings.Groups.Values.Any(g=>g.Contains(k))),"all keys visible and contextual");
            foreach(string k in Profiles.Layouts)
            {
                var layout=Profiles.Builtins[k];
                Check(layout.Keys.SequenceEqual(Profiles.Builtins["Hybrid"].Keys),k+" map coverage");
                foreach(var kv in layout)if(kv.Key!="Prompts" && !Profiles.ValidBinding(kv.Key,kv.Value))throw new Exception(k+" invalid "+kv.Key+"="+kv.Value);
            }
            Check(new Pad.State{LX=20480,LY=-20480,Buttons=4096}.Navigation==4106,"controller axes and confirm");
            Check(Bindings.KeyName(Key.D2)=="2" && Bindings.KeyName(Key.LeftShift)=="Shift","keyboard capture");
            var p=Profiles.Defaults();
            Check(Profiles.Classify(p)=="Balanced","native reference");
            VerifyMorePresets(p,a,b);
            foreach(string tier in Profiles.Presets)Check(Profiles.Classify(Profiles.Preset(p,tier))==tier,"classify "+tier);
            Check(Profiles.Map(p)["MoveUp"]=="W" && Profiles.Map(p)["A"]=="Enter","Hybrid keyboard and boat");
            Check(!Bindings.Conflicts(p,"AircraftYawLeft","Q").Any(),"context overrides");
            Check(Bindings.Conflicts(p,"MoveUp","S").Any(x=>x.EndsWith("boat")),"boat conflict");
            var boat=Profiles.Map(p);
            Check(Bindings.ActiveKeys("boat",boat).Contains("X") && !Bindings.ActiveKeys("boat",boat).Contains("Handbrake"),"boat jump uses X independently of land handbrake");
            boat["KeyboardDriving"]="0";
            Check(Bindings.ActiveKeys("boat",boat).Contains("RT") && Bindings.ActiveKeys("drive",boat).Contains("LT") &&
                !Bindings.ActiveKeys("air",boat).Contains("AircraftYawLeft"),"direct trigger and yaw context");
            Check(Bindings.Conflicts(p,"MoveUp","F10").Any(x=>x.Contains("hotkey")),"reserved key collision");
            Check(!Profiles.ValidBinding("RightStickMouse","A, B") && !Profiles.ValidBinding("A","X, X") &&
                !Profiles.ValidBinding("A","Q\nname=bad") && Profiles.ValidBinding("A","Mouse1, X"),"parser limits");
            string folder=Path.Combine(Output,"проверка "+Files.Id());
            var s=new Store(folder,"ru");
            s.Install["Future.Width"]="3";s.SaveInstall();
            p=s.Saved.Copy();p["Unknown"]="private path";p["Name"]="Мой профиль";p["Skip"]="0";
            Profiles.SetBinding(p,"MoveUp","U");Profiles.SetBinding(p,"A","P");
            s.Save(p);s.WriteBindings();
            var map=Bag.Read(s.Bindings);map["A"]="N";map["new_key"]="1";map.Save(s.Bindings);s.ReadBindings();
            s.RecordGood();
            string selected=s.InstanceId;
            var old=s.Saved.Copy();s.NewInstance("Second");
            Check(s.InstanceId!=selected && Profiles.Map(s.Saved)["A"]=="Enter","instance isolation");
            s.SelectInstance(selected);
            Check(s.Saved.Same(old) && s.Install.Get("Future.Width")=="3","unknown keys persist across switches");
            s.WriteBindings();
            Check(Bag.Read(s.Bindings).Get("new_key")=="1" && Profiles.Map(s.Saved)["A"]=="N","F10 edits and forward keys");
            var export=Profiles.Export(s.Saved);
            Check(!export.ContainsKey("Name")&&!export.ContainsKey("Unknown")&&!export.Encode().Contains("private"),"export privacy");
            Check(Profiles.Import(Bag.Parse(export.Encode(),true)).Get("bind.Hybrid.A")=="N","portable binding round trip");
            var injected=export.Copy();injected["LARP_GAME_DIR"]="bad";Reject(()=>Profiles.Import(injected),"invalidProfile");
            injected=export.Copy();injected["bind.Hybrid.A"]="0xFF";Reject(()=>Profiles.Import(injected),"invalidBinding");
            injected=export.Copy();injected["Workers"]="999";Reject(()=>Profiles.Import(injected),"invalidProfile");
            injected=export.Copy();injected["Hdr"]="1";injected["White"]="500";injected["Nits"]="400";Reject(()=>Profiles.Import(injected),"hdrRange");
            Reject(()=>Bag.Parse("name=a\nName=b",true),"badFile");
            s.Duplicate(s.Saved,"Copy");string copy=s.ProfileId;
            var changed=Profiles.Trim(s.Saved);
            s.Save(changed);s=new Store(folder,"en");
            Check(s.ProfileId==copy && s.Saved.Same(changed) && s.Global.Get("Language")=="ru","restart, duplicate and locale");
            Check(Profiles.Map(s.Overlay(s.Saved,Store.LoadProfile(s.LastGood)))["A"]=="N","recovery");
            s.DeleteSelected();Check(s.Saved.Same(old),"delete keeps original");
            Reject(s.DeleteSelected,"lastProfile");
            string brokenPath=s.ProfileFile, beforeRepair=Files.Hash(s.SettingsFile);
            File.WriteAllText(brokenPath,"damaged");
            Reject(()=>new Store(folder,"en",(code,hasGood)=>false),"badFile");
            Check(Files.Hash(s.SettingsFile)==beforeRepair && File.ReadAllText(brokenPath)=="damaged","declining repair writes nothing");
            s=new Store(folder,"en",(code,hasGood)=>code=="ru" && hasGood);
            Check(s.Recovered && s.InstanceId==selected && s.Saved.Same(old) && s.ProfileFile!=brokenPath &&
                s.ProfileList().Count==1 && File.ReadAllText(brokenPath)=="damaged","repair to a copy of the last working profile");
            s=new Store(folder,"en");
            Check(!s.Recovered && s.Saved.Same(old),"repair survives restart");
            var missing=new Store(Path.Combine(Output,"incomplete "+Files.Id()),"en");
            File.Delete(missing.ProfileFile);
            missing=new Store(missing.Root,"en",(code,hasGood)=>!hasGood);
            Check(missing.Recovered && Profiles.Classify(missing.Saved)=="Balanced","recover missing profile without prior play");
            string data=Path.Combine(s.Data,"sentinel"), cache=Path.Combine(s.Cache,"sentinel");
            Files.Write(data,"save");Files.Write(cache,"warm");s.RotateCache();
            Check(File.ReadAllText(data)=="save" && !Directory.Exists(s.Cache) && Directory.GetDirectories(s.DataRoot,"cache-kept-*").Length==1,"cache rotation preserves saves");
            const long G=Space.GiB,M=Space.MiB;
            var cold=Space.Plan(20*G,G,0,0,0,0,8);
            Check(cold.Target==16*G && cold.Hard==4608*M && !cold.Warn,"fresh disk plan");
            cold.UpdateCap(2);
            Check(cold.Target==10*G && cold.Hard==4608*M,"draft cache cap changes preview without writing");
            cold.UpdateCap(8);
            var warm=Space.Plan(4*G,G,8*G,G,2*G,G,8);
            Check(warm.Target==4*G && warm.Hard==2*G && !warm.Blocked && !warm.Warn,"no duplicate growth charge");
            Check(Space.Plan(cold.Hard-1,G,0,0,0,0,8).Blocked && !Space.Plan(cold.Hard,G,0,0,0,0,8).Blocked,"disk hard stop boundary");
            Check(Space.Plan(50*G,127*M,0,0,0,0,8).Blocked && Space.Plan(50*G,250*M,0,0,0,0,8).Warn,"separate settings volume");
            Check(Space.Plan(6*G,G,12*G,0,0,0,2).Warn,"larger old cache never supplies negative growth");
            var h=new Hardware();
            h.Parse("hardware|1|1");h.Parse("gpu|17|4318|11525|8589934592|7340032000|0|1|12|102|1|NVIDIA RTX 5060");
            h.Parse("gpu|9|4098|5710|512000000|18000000000|1|1|11|102|0|Radeon");h.Parse("output|9|DISPLAY2|0");
            var g=h.Render("auto");var igpu=h.Owner("DISPLAY2");
            Check(g.Id=="17" && igpu.Id=="9" && h.Problem(igpu,p)=="noDlss","hybrid rendering and display identity");
            Check(g.MeshShaders==null && igpu.MeshShaders==null,"legacy hardware rows leave mesh support unknown");
            h.Parse("mesh|9|invalid");h.Parse("mesh|12|0");
            Check(g.MeshShaders==null && igpu.MeshShaders==null,"ignore malformed or unrelated mesh reports");
            h.Parse("mesh|9|0");h.Parse("mesh|17|1");
            Check(g.MeshShaders==true && igpu.MeshShaders==false && igpu.Supported,
                "mesh support belongs to the render adapter independently of enhanced barriers");
            Check(Hardware.Estimate(g,p)==6345 && Hardware.Estimate(igpu,p)<0 && Hardware.Estimate(null,p)<0,"fit handles UMA and unknown");
            Check(!Profiles.Trim(p).Same(p) && Hardware.Estimate(g,Profiles.Trim(p))<Hardware.Estimate(g,p),"preview only");
            g.Budget=6345*M;Check(Hardware.BudgetMiB(g,p)==Hardware.Estimate(g,p),"VRAM boundary");
            var m=new Session();
            m.Observe("private=do not export");
            m.Observe("Chaser render adapter luid=17");
            m.Observe("host device: D3D12 device made");
            m.Observe("upscaler=\"DLSS\" max_render=1600x900 max_upscale=1920x1080");
            m.Observe("DLSS: first frame evaluated input=1280x720 output=1920x1080 perf_quality=2");
            Check(m.Dlss && m.RenderW==1280 && m.RenderH==720 && m.OutputW==1920 && m.OutputH==1080,"measured DLSS dimensions override capacity");
            m.Observe("Chaser startup stage=\"warm\" done=23 total=55");
            Check(m.Stage=="warm" && m.Done==23 && m.Total==55,"real stage and count");
            m.Observe("Chaser present block first=2 intervals_us=[33000, 34000, 60000]");
            m.Observe("card memory summary pools=Test card_mb=6100 budget_mb=6200 target_mb=6000 refused=0 level=0");
            Check(m.Pressure==0,"high allocation alone is not pressure");
            m.Observe("title: ending (suspended)");m.Observe("title: save store idle");
            m.Notify("pressure",0);m.Notify("pressure",179);m.Notify("compileWait",179);m.Notify("pressure",180);
            var metrics=m.Finish(0,p,"17");
            Check(metrics.On("Clean") && metrics.Number("P99Us")==60000 && metrics.Number("Over50")==1 && metrics.Number("Alerts")==3,"session, tails and cooldown");
            metrics["Extra"]="path";metrics["PeakCard"]="=CMD";Check(!Session.Numeric(metrics).Encode().Contains("path")&&!Session.Numeric(metrics).ContainsKey("PeakCard"),"numeric-only CSV");
            var declined=new Session{Device=true,RenderId="17",Ended=true,Idle=true,Dlss=true};
            var request=p.Copy();request["Hdr"]="1";request["Reflex"]="boost";
            declined.Observe("Chaser present block first=1 intervals_us=[33333]");
            declined.Observe("Reflex: NvAPI_D3D_SetSleepMode refused the low latency mode (status -3: the driver has none)");
            declined.Observe("swap chain: HDR10 metadata not set");
            Check(!declined.Reflex && !declined.Hdr,"refused modes are never active");
            declined.Observe("HDR: Windows display is not in HDR mode; falling back to SDR");
            var fallback=declined.Finish(0,request,"17");
            Check(fallback.On("Clean") && fallback.On("Fallback") && fallback.Number("HdrMode")==2 &&
                fallback.Number("ReflexMode")==4,"clean SDR fallback preserves recovery profile");
            // Streamline logs marker setup even with low-latency mode off.
            var stream=new Session{Device=true,RenderId="17",Ended=true,Idle=true,Dlss=true};
            stream.Observe("Chaser present block first=1 intervals_us=[33333]");
            stream.Observe("Reflex: through Streamline; the update thread sleeps before each game tick as it says mode=Off");
            var inactive=stream.Finish(0,request,"17");
            Check(!stream.Reflex && inactive.Number("ReflexMode")==3 && inactive.On("Fallback"),"markers do not imply active Reflex");
            stream.Observe("Reflex: through Streamline; mode=On");
            Check(stream.Reflex && stream.Finish(0,request,"17").On("Fallback"),"plain Reflex does not certify Boost");
            stream.Observe("Reflex: through Streamline; mode=Boost");
            var unknownHdr=stream.Finish(0,request,"17");
            Check(unknownHdr.Number("ReflexMode")==2 && unknownHdr.On("ModeUnknown") && !unknownHdr.On("Fallback"),
                  "missing HDR receipt keeps the previous recovery profile");
            stream.Observe("Reflex: through Streamline; mode=Unknown");
            Check(!stream.Reflex && stream.Finish(0,request,"17").Number("ReflexMode")==0,
                  "unknown or missing mode clears the prior observation");
            var observeRequest=request.Copy();observeRequest["Adaptive"]="observe";
            Check(stream.Finish(0,observeRequest,"17").On("Incomplete"),"missing observer stream is incomplete");
            var measured=new Session{Device=true,RenderId="17",Ended=true,Idle=true,Dlss=true};
            measured.Observe("Chaser present block first=1 intervals_us=[33333]");
            measured.Observe("Reflex: low latency mode on; test boost=true");
            measured.Observe("swap chain: HDR10 (DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020) active");
            measured.Observe("Chaser startup finished ms=4023");
            measured.Observe("Chaser adaptive v2 end=60 ns=270600 peak_ns=11100 flags=["+string.Join(", ",Enumerable.Repeat("0",60))+"]");
            measured.Observe("Chaser adaptive v2 end_of_trace blocks=1 invalid=false bytes=403200");
            var state=measured.Finish(0,request,"17");
            Check(state.On("Reflex") && state.On("Hdr") && state.Number("ReflexMode")==2 && !state.On("Fallback") &&
                state.Number("WarmMs")==4023 && state.Number("ObserverMeanNs")==4510 && !state.On("Incomplete"),"modes and actual sampling cost");
            Check(Session.Confirmed(state) && !Session.Confirmed(unknownHdr) && !Session.Confirmed(fallback),
                  "only confirmed sessions can replace the recovery profile");
            var dropped=new Session();
            dropped.Observe("Chaser adaptive v2 end_of_trace blocks=1 invalid=false");
            Check(dropped.Finish(0,p,"17").On("Incomplete") && !dropped.Observer,"missing samples are not observations");
            var removed=new Session();
            removed.Observe(" ERROR host GPU device removed "+new string('x',17000)+"; device removed: test (0x887A0006); debug layer: private");
            var gpuRow=Session.Numeric(removed.Finish(unchecked((int)0x887A0005),p,"17"));
            Check(Session.DeviceCodes(gpuRow)=="\nDXGI · Exit 0x887A0005 · GetDeviceRemovedReason 0x887A0006\nDXGI_ERROR_DEVICE_HUNG","numeric GPU reason from long removal message");
            var noReason=new Session();
            noReason.Observe(" ERROR device removed; device removed: unknown; debug layer: 0x887A0007");
            Check(Session.DeviceCodes(noReason.Finish(unchecked((int)0x887A0005),p,"17"))=="\nDXGI · Exit 0x887A0005\nDXGI_ERROR_DEVICE_REMOVED","do not guess a reason from debug text");
            const string present=" WARN larp_gpu::host: swap chain: Present did not plainly succeed (said once per result) result=";
            var interrupted=new Session{Device=true,RenderId="17",Ended=true,Idle=true};
            interrupted.Observe(present+"0x887a0005 message=private");
            var lost=Session.Numeric(interrupted.Finish(0,p,"17"));
            Check(!lost.On("Clean") && Session.Failure(lost)=="gpuLost" && Session.DeviceCodes(lost)==
                "\nDXGI · Exit 0x00000000 · Present 0x887A0005\nDXGI_ERROR_DEVICE_REMOVED",
                "device removal during shutdown survives exit zero without inventing a driver reason");
            interrupted.Observe(" ERROR host GPU device removed at Present; device removed: 0x887a0006");
            interrupted.Observe(present+"0x887A0007 message=private");
            Check(Session.DeviceCodes(interrupted.Finish(0,p,"17"))==
                "\nDXGI · Exit 0x00000000 · Present 0x887A0005 · GetDeviceRemovedReason 0x887A0006\nDXGI_ERROR_DEVICE_HUNG",
                "first Present failure and driver reason remain distinct");
            var occluded=new Session();
            occluded.Observe(present+"0x087a0001 message=0x887a0005");
            occluded.Observe(present+"0x887a000a message=0x887a0005");
            occluded.Observe(present+"0x887a00050");
            Check(occluded.FirstFailure=="","occlusion, a busy swap chain and malformed codes are not device loss");
            Check(Session.DeviceCodes(new Bag())=="","legacy session without GPU codes");
            var failed=new Session();failed.Fail("gpuLost");failed.Fail("outOfMemory");
            Check(!failed.Finish(1,p,"17").On("Clean") && failed.FirstFailure=="gpuLost","first fault retained");
            var menu=new Session{Device=true,RenderId="17",Suspended=true,Ended=true,Idle=true,RenderW=1280,RenderH=720};
            menu.Observe("Chaser present block first=2 intervals_us=[33000, 34000]");
            var closed=menu.Finish(0,p,"17");
            Check(closed.On("Clean") && closed.On("Unverified") && closed.Number("RenderW")==0,"setup-only clean close preserves last-good state");
            var broken=new Session{Device=true,RenderId="17",Suspended=true,Ended=true,Idle=true};
            broken.Observe("DLSS: a call failed");
            Check(!broken.Finish(0,p,"17").On("Clean") && broken.FirstFailure=="noDlss","real DLSS failure retained");
            string[] verified={"build  Series X 1.0.2.1 (id)","bound game_scarlett_master.exe: 0 missing","title          7952987A, storage ok"};
            Check(Runtime.CanBind(verified) && !Runtime.CanBind(verified.Take(2)) && !Runtime.CanBind(verified.Skip(1)) &&
                !Runtime.CanBind(verified.Concat(new[]{"bound support.dll: 1 missing"})),"version, save identity and required imports");
            s.Install["Game"]=folder;s.Install["Shaders"]=folder;
            Environment.SetEnvironmentVariable("LARP_INPUT_SCRIPT","should not leak");
            string[] lab={"CHASER_SPLIT_LIGHTING","LARP_FRAME_CATCH_UP","CHASER_WARM_BURST",
                "CHASER_TRIAL_MODE","CHASER_TRIAL_WARM","CHASER_FLIGHT_PREFIX","CHASER_TEMPORAL_GI",
                "CHASER_TILE_TRACE","CHASER_RT_LIFETIME","CHASER_FRAME_LINKS","CHASER_WARP_COVERAGE"};
            foreach(string k in lab) Environment.SetEnvironmentVariable(k,"1");
            Environment.SetEnvironmentVariable("LARP_LAZY_PIPELINES","0");
            var info=Runtime.Plan(s,g,m,true);var e=info.EnvironmentVariables;
            Check(e["LARP_LAZY_PIPELINES"]=="1","selective startup by default");
            s.Saved["DecodeRam"]="0";
            Check(e["LARP_INFLATE_CACHE_MB"]==null &&
                Runtime.Plan(s,g,new Session(),true).EnvironmentVariables["LARP_INFLATE_CACHE_MB"]=="0",
                "disable only the in-memory decode cache on request");
            s.Saved["DecodeRam"]="repeat";
            var repeatPlan=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(repeatPlan["CHASER_ZLIB_REPEAT"]=="1" && repeatPlan["LARP_INFLATE_CACHE_MB"]==null &&
                Runtime.Plan(s,g,null,false).EnvironmentVariables["CHASER_ZLIB_REPEAT"]==null,"isolated admission policy");
            s.Saved["DecodeRam"]="auto";
            s.Saved["LeanPreload"]="1";
            Check(Runtime.Plan(s,g,new Session(),true).EnvironmentVariables["LARP_PRELOAD_NO_DEPTH"]==null,"lazy loading is unaffected");
            Check(string.Join("|",Profiles.Options.Single(o=>o.Key=="Output").Values)==
                "1920x1080|1280x720|1664x936|1680x1050|1920x1200|2560x1440","fixed output presets");
            var child=Runtime.ProcessInfo("--version");
            Check(!child.UseShellExecute && child.WorkingDirectory==Package.Engine && child.FileName==Package.Host,
                "host retains Engine lookup");
            VerifyExperiments(g,igpu);
            s.Saved["FullPrecompile"]="1";
            var full=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            s.Saved["CatchUp"]="1";
            var catchUp=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(full["LARP_FRAME_CATCH_UP"]==null && catchUp["LARP_FRAME_CATCH_UP"]=="1" &&
                catchUp["LARP_FRAME_RATE"]==full["LARP_FRAME_RATE"] && catchUp["CHASER_SPLIT_LIGHTING"]==null &&
                Runtime.Plan(s,g,null,false).EnvironmentVariables["LARP_FRAME_CATCH_UP"]==null &&
                !Session.Confirmed(new Bag{["Clean"]="1",["CatchUp"]="1"}),"catch-up isolation and cap");
            s.Saved["CatchUp"]="0";
            s.Saved["SplitLighting"]="1";
            Check(full["CHASER_SPLIT_LIGHTING"]==null &&
                Runtime.Plan(s,g,new Session(),true).EnvironmentVariables["CHASER_SPLIT_LIGHTING"]=="1" &&
                Runtime.Plan(s,g,null,false).EnvironmentVariables["CHASER_SPLIT_LIGHTING"]==null &&
                !Session.Confirmed(new Bag{["Clean"]="1",["SplitLighting"]="1"}),"lighting opt-in, preflight and recovery");
            s.Saved["SplitLighting"]="0";
            s.Saved["Workers"]="warm";
            var burst=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(burst["CHASER_WARM_BURST"]=="1" && burst["LARP_PIPELINE_WORKERS"]=="3" &&
                full["CHASER_WARM_BURST"]==null && Runtime.Plan(s,g,null,false).EnvironmentVariables["CHASER_WARM_BURST"]==null &&
                !Session.Confirmed(new Bag{["Clean"]="1",["WarmBurst"]="1"}),"warm burst, preflight and recovery");
            s.Saved["Workers"]="3";
            Check(full["LARP_PRELOAD_NO_DEPTH"]=="drawn" &&
                Runtime.Plan(s,g,null,false).EnvironmentVariables["LARP_PRELOAD_NO_DEPTH"]==null &&
                !Session.Confirmed(new Bag{["Clean"]="1",["LeanPreload"]="1"}),"selective retention, probe and recovery");
            s.Saved["LeanPreload"]="recent";
            var recent=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(recent["CHASER_RECENT_PRELOAD"]=="1" && recent["LARP_PRELOAD_NO_DEPTH"]=="drawn" &&
                full["CHASER_RECENT_PRELOAD"]==null && Runtime.Plan(s,g,null,false).EnvironmentVariables["CHASER_RECENT_PRELOAD"]==null &&
                !Session.Confirmed(new Bag{["Clean"]="1",["LeanPreload"]="2"}),"recent graphics retention and recovery");
            s.Saved["LeanPreload"]="adaptive";
            var retained=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(retained["CHASER_RECENT_PRELOAD"]=="adaptive" && retained["LARP_PRELOAD_NO_DEPTH"]=="drawn" &&
                Runtime.Plan(s,g,null,false).EnvironmentVariables["CHASER_RECENT_PRELOAD"]==null &&
                !Session.Confirmed(new Bag{["Clean"]="1",["LeanPreload"]="3"}),"adaptive graphics retention and recovery");
            s.Saved["LeanPreload"]="predictive";
            var predicted=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(predicted["CHASER_RECENT_PRELOAD"]=="predictive" && predicted["LARP_PRELOAD_NO_DEPTH"]=="drawn" &&
                Runtime.Plan(s,g,null,false).EnvironmentVariables["CHASER_RECENT_PRELOAD"]==null &&
                !Session.Confirmed(new Bag{["Clean"]="1",["LeanPreload"]="4"}),"predictive graphics retention and recovery");
            s.Saved["LeanPreload"]="0";
            Check(full["LARP_LAZY_PIPELINES"]=="0" && full["LARP_WAIT_PIPELINES"]=="1" &&
                full["LARP_QUAD_VARIANT_WAIT"]=="1","full startup keeps draw waits");
            Check(Runtime.Plan(s,g,null,false).EnvironmentVariables["LARP_LAZY_PIPELINES"]=="1","preflight stays selective");
            Check(Profiles.Import(Profiles.Export(s.Saved)).On("FullPrecompile"),"full startup profile round trip");
            s.Saved["FullPrecompile"]="0";
            Check(Runtime.Plan(s,g,new Session(),true).EnvironmentVariables["LARP_LAZY_PIPELINES"]=="1","restore selective startup");
            Environment.SetEnvironmentVariable("LARP_LAZY_PIPELINES",null);
            Check(e["LARP_INPUT_SCRIPT"]==null && e["CHASER_PORTABLE"]=="1" && e["CHASER_ADAPTER_LUID"]=="17" && !info.UseShellExecute,"process isolation");
            Check(e["CHASER_MIP_PAGES"]=="1" && e["LARP_FRAME_GENERATION"]=="0" && e["CHASER_PRIME_ALLOCATORS"]=="1" && e["LARP_UPSCALER_SCALE"]=="0.6666666666666666","measured reference options");
            s.Saved["Generation"]="2x";
            Check(Generation.Eligible(g,s.Saved) && !Generation.Eligible(igpu,s.Saved),"2x NVIDIA eligibility");
            var native=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(native["LARP_FRAME_GENERATION"]=="0" && native["LARP_STREAMLINE_DIR"]==null,"missing Streamline stays native");
            VerifyGeneration(s,g,igpu);
            Verify1041();
            var sample=new Session{FgAttempt=true};
            sample.Observe("DLSS frame generation: running status=0x0 presented_each=2 most_generated=1");
            Check(sample.Finish(0,s.Saved,g.Id).On("FgReported"),"Streamline telemetry");
            foreach (var t in Profiles.Presets)
            {
                s.Saved["SplitLighting"]="1";
                s.Saved["CatchUp"]="1";
                s.Saved["Workers"]="warm";
                s.Saved["FullPrecompile"]="1";
                s.Saved=Profiles.Preset(s.Saved,t);
                var opts=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
                Check(lab.All(k=>opts[k]==null) && opts["LARP_FRAME_WARP"]=="off" && opts["LARP_HEAP_DIRECT"]=="0","lab isolation "+t);
                Check(opts["LARP_FRAME_RATE"]=="30" && opts["LARP_RT"]=="hardware" && opts["LARP_FRAME_GENERATION"]=="0" &&
                    opts["LARP_UPSCALER_SCALE"]==Profiles.Ratio(s.Saved["Scale"]) && opts["LARP_RESOLUTION"]=="1920x1080","execution plan "+t);
            }
        }
        public static Store Fresh(string path)
        {
            var s=new Store(path,"en");s.Install["Game"]=Game;s.Install["Shaders"]=Pack;s.SaveInstall();return s;
        }
        static void Preflight(Hardware h)
        {
            var s=Fresh(Path.Combine(Output,"Preflight "+Files.Id()));
            Package.Inputs(s);
            var space=Space.Check(s,s.Saved);
            Check(!space.Blocked && space.Free>0,"actual volume lookup");
            Space.CheckWrites(s);s.WriteBindings();
            Runtime.Check(s,h.Render("auto"));
            Check(Directory.Exists(s.Data),"version and all required imports");
            string story=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Chaser","Story");
            if(Directory.Exists(Path.Combine(story,"data")) && Directory.Exists(Path.Combine(story,"cache")))
            {
                // Inspect the paths without running a child or writing to Story.
                string own=s.DataRoot;
                s.Install["Location"]=story;
                var existing=Space.Check(s,s.Saved);
                var env=Runtime.Plan(s,h.Render("auto"),null,false).EnvironmentVariables;
                Check(env["LARP_DATA_DIR"]==Path.Combine(story,"data") && env["LARP_CACHE_DIR"]==Path.Combine(story,"cache")
                    && existing.Target<=space.Target,"Story path and active cache credit (read only)");
                s.Install.Remove("Location");
                Check(s.DataRoot==own,"switching back restores the original isolated storage");
            }
            string scratch=Path.Combine(Output,"pack "+Files.Id());
            Directory.CreateDirectory(scratch);
            foreach(var file in Directory.GetFiles(Pack))File.Copy(file,Path.Combine(scratch,Path.GetFileName(file)));
            Package.CheckManifest(scratch,"pack",true);
            var view=Directory.GetFiles(scratch,"*.views").First();
            File.Delete(view);
            Reject(()=>Package.CheckManifest(scratch,"pack",true),"missingSidecar");
            File.WriteAllText(view,"bad sidecar");
            Reject(()=>Package.CheckManifest(scratch,"pack",true),"badShaders");
            File.Copy(Path.Combine(Pack,Path.GetFileName(view)),view,true);
            File.WriteAllText(Path.Combine(scratch,"stale.bindings"),"");
            Reject(()=>Package.CheckManifest(scratch,"pack",true),"badShaders");
            foreach(string path in Directory.GetFiles(scratch))File.Delete(path);
            Directory.Delete(scratch);
            s.Install["Game"]=Path.Combine(Output,"missing");Reject(()=>Package.Inputs(s),"badGame");
            s.Install["Game"]=Game;s.Install["Shaders"]="";Reject(()=>Package.Inputs(s),"badShaders");
            s.Install["Location"]=Game;Reject(()=>Space.Check(s,s.Saved),"unsafePath");
            string engine=Path.Combine(Output,"engine "+Files.Id());
            foreach(var file in Directory.GetFiles(Package.Engine,"*",SearchOption.AllDirectories))
            {
                string dest=Path.Combine(engine,file.Substring(Package.Engine.Length+1));
                Directory.CreateDirectory(Path.GetDirectoryName(dest));File.Copy(file,dest);
            }
            Package.CheckManifest(engine,"engine",true);
            string stale=Path.Combine(engine,"old.dll");
            File.WriteAllText(stale,"old");Reject(()=>Package.CheckManifest(engine,"engine",true),"staleRuntime");
            File.Delete(stale);
            string dll=Path.Combine(engine,"SDL3.dll");
            File.Delete(dll);Reject(()=>Package.CheckManifest(engine,"engine",true),"badRuntime");
            File.WriteAllText(dll,"incomplete");Reject(()=>Package.CheckManifest(engine,"engine",true),"badRuntime");
            Directory.Delete(engine,true);
        }
        static void VerifyMorePresets(Bag p,Bag a,Bag b)
        {
            var sample=p.Copy();
            sample["Generation"]="2x";sample["Scale"]="native";sample["Queries"]="1";
            sample["FullPrecompile"]="1";sample["GpuTrial"]="dxcache";sample["Texture"]="1";
            sample["Cache"]="4";sample["Layout"]="Stock";sample["Panel"]="1";
            var original=sample.Copy();
            var rtx=new Gpu{Vendor=0x10de,Name="RTX 5060",Shader=0x66,Dxr=11,Supported=true,Vram=8*Space.GiB};
            var menu=MorePresets.Choices(rtx,sample);
            Check(menu["ram"]["DecodeRam"]=="repeat" && menu["ram"].On("FullPrecompile") &&
                menu["ram"]["Generation"]=="2x" && menu["ram"]["Scale"]=="native" &&
                menu["vram"]["Texture"]=="2" && sample.Same(original),"memory drafts keep rendering and source");
            foreach(var id in new[]{"noQueries","noFg","noRt","modelK","vram","fsr","xess"})
                Check(menu[id].Count(x=>sample[x.Key]!=x.Value)==1,"one difference "+id);
            Check(menu["assist"]["Generation"]=="off" && !menu["assist"].On("FullPrecompile") &&
                menu["compact"]["Generation"]=="off" && menu["compact"]["GpuTrial"]=="compact","native experiment conflicts");
            var older=new Gpu{Vendor=0x10de,Name="RTX 3070",Shader=0x66,Supported=true,Dxr=11};
            var amd=new Gpu{Vendor=0x1002,Name="Radeon",Shader=0x66,Supported=true,Uma=1};
            Check(!MorePresets.Choices(older,p).ContainsKey("2x") && MorePresets.Choices(older,p).ContainsKey("xess") &&
                MorePresets.Choices(null,p).Count==0,"generation hardware limits");
            foreach(var device in new[]{rtx,older,amd})
                foreach(var tier in Profiles.Presets)
                {
                    var card=Profiles.ForCard(sample,tier,device);
                    Profiles.Validate(card);
                    Check(Profiles.CardTier(card,device)==tier && card["Generation"]=="off" && card["Cap"]=="30" &&
                        (device.Rtx ? card.Same(Profiles.Preset(sample,tier)) :
                        card["Upscaler"]==(tier=="Balanced"?"off":"fsr") && card["Ray"]=="off" && card["Reflex"]=="off"),
                        device.Name+" card "+tier);
                }
            var otherMenu=MorePresets.Choices(amd,p);
            Check(!otherMenu.ContainsKey("compact") && !otherMenu.ContainsKey("dxcache") &&
                otherMenu["xess"]["Upscaler"]=="fsr" && otherMenu["xess"]["Reflex"]=="off","integrated Radeon choices");
            foreach(var pair in menu.Concat(MorePresets.Choices(rtx,p)).Concat(otherMenu))
            {
                Profiles.Validate(pair.Value);
                Check(a.ContainsKey("more."+pair.Key) && b.ContainsKey("more."+pair.Key),"preset label "+pair.Key);
            }
            Check(menu.Values.All(x=>x["Cache"]=="4" && x["Layout"]=="Stock" && x.On("Panel")),"personal preferences preserved");
            var legacyProfile=Profiles.Export(p);legacyProfile.Remove("DecodeRam");
            Check(Profiles.Import(legacyProfile).Same(p),"legacy automatic RAM cache");
            var measured=new Session();
            measured.Sample(21500,6000*Space.MiB,12000*Space.MiB,15300);
            measured.Sample(22000,5800*Space.MiB,11800*Space.MiB,15000);
            var row=Session.Numeric(measured.Finish(0,menu["ram"],"17"));
            Check(row.Number("PeakWorkingSetMiB")==15300 && row.Number("PeakRam")==22000 &&
                row.Number("TextureLevel")==1 && row.On("DecodeRepeat") &&
                !Session.Confirmed(new Bag{["Clean"]="1",["DecodeRepeat"]="1"}) &&
                !Session.Confirmed(new Bag{["Clean"]="1",["DecodeCacheOff"]="1"}),"resident peak, cache and recovery");
        }
    }
}
