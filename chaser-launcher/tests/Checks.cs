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
                if(args.Length<2)throw new Exception("Checks <unit|ui|presentation|route|setup-only|check|shaders|shader-recovery|tools> <external test folder>");
                Output=Path.GetFullPath(args[1]);
                if(Files.InCheckout(Output))throw new Exception("Checks require an external QA directory");
                Directory.CreateDirectory(Output);
                if(args[0]=="presentation"){Presentation();return Summary();}
#if NATIVE_VIEW
                if(args[0]=="native-view")
                {
                    var g=new Gpu{Vendor=0x10de,Supported=true,Shader=0x66,Dxr=11,MeshShaders=true};
                    Check(NativeView.Supports(g),"native capability minimum");
                    g.MeshShaders=null;
                    Check(!NativeView.Supports(g),"unknown mesh capability");
                    g.MeshShaders=true;g.Dxr=10;
                    Check(!NativeView.Supports(g),"insufficient DXR tier");
                    g.Dxr=11;g.Shader=0x65;
                    Check(!NativeView.Supports(g),"insufficient shader model");
                    g.Shader=0x66;g.Vendor=0x1002;
                    Check(!NativeView.Supports(g),"untested vendor");
                    Check(!NativeView.Recorded(Output),"no success from empty preparation");
                    CheckTimings();
                    Presentation(false);
                    return Summary();
                }
#endif
                if(args[0]=="diagnostic-play"){CheckTimings();Presentation(false);return Summary();}
                if(args[0]=="close-child")
                {
                    var child=new System.Windows.Window{Title="Chaser QA",Width=80,Height=50,ShowActivated=false,
                        WindowStartupLocation=System.Windows.WindowStartupLocation.Manual,Left=-10000,Top=-10000};
                    var timeout=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(15)};
                    bool expired=false;
                    timeout.Tick+=(s,e)=>{expired=true;child.Close();};
                    child.Closing+=(s,e)=>{
                        if(!expired)File.WriteAllText(Path.Combine(Output,"normal-exit"),"closed");
                    };
                    timeout.Start();
                    new System.Windows.Application().Run(child);
                    return expired?2:0;
                }
                if(args[0]=="remote")
                {
                    var assets=Downloads.Latest("RGB-Outl4w/Chaser");
                    Check(assets.assets.Length>0,"GitHub release API read and ZIP filtering");
                    foreach(var part in Generation.Catalog.Where(p=>p.Folder=="Streamline" || p.Folder=="Latewarp"))
                    {
                        part.Download(Output);
                        Check(part.Verified(Output),"verified download "+part.Version);
                    }
                    return Summary();
                }
                if(args[0]=="downloadRR")
                {
                    var rr=Generation.Catalog.Single(x=>x.Folder=="RayReconstruction");
                    rr.Download(Output);
                    Check(rr.Verified(Output),"official RR download and pin");
                    return Summary();
                }
                if(args[0]=="search-live"){SearchLive();return Summary();}
                if(args[0]=="unit"){Browser();Rc3();Unit();return Summary();}
                if(args[0]=="components" && (args.Length==3 || args.Length==4)){CheckComponents(args[2],args.Length==4?args[3]:null);return Summary();}
                if(args[0]=="recovery" || args[0]=="offline-recovery")
                {
                    RenderOptions.ProcessRenderMode=System.Windows.Interop.RenderMode.SoftwareOnly;
                    var testApp=new Application {Resources=Design.Theme(),ShutdownMode=ShutdownMode.OnExplicitShutdown};
                    ShaderRecovery(args[2],args.Length>3?args[3]:null);
                    testApp.Shutdown();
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
                Pack=Environment.GetEnvironmentVariable("CHASER_QA_SHADER_PACK")??Package.FindPack();
                Game=Package.FindGame(Pack);
                if(args[0]=="bounds"){Maximized();app.Shutdown();return Summary();}
                if(args[0]=="ui") {Ui(h);app.Shutdown();return Summary();}
                if(args[0]=="check") {Preflight(h);app.Shutdown();return Summary();}
                return Route(args,h,app);
            }
            catch(Exception e){Console.Error.WriteLine(e);return 1;}
        }
        public static int Summary(){Console.WriteLine("Checks passed "+passed);return 0;}
        internal static void FrontierMigration()
        {
            var portable=new Bag { ["Format"]="Chaser-1", ["Layout"]="Rdr2",
                ["bind.Rdr2.Y"]="J", ["bind.Rdr2.Sensitivity"]="0.12", ["bind.Standard.X"]="K" };
            var imported=Profiles.Import(portable);
            Check(imported["Layout"]=="Frontier" && Profiles.Map(imported)["Y"]=="J" &&
                Profiles.Map(imported)["Sensitivity"]=="0.12" && imported["bind.Standard.X"]=="K" &&
                portable["Layout"]=="Rdr2" && Profiles.Import(Profiles.Export(imported)).Same(imported),
                "legacy layout import and canonical round trip");
            portable["Layout"]="Hybrid";
            Check(Profiles.Import(portable)["bind.Frontier.Y"]=="J","inactive legacy overrides retained");
            portable["bind.Frontier.Y"]="U";
            Reject(()=>Profiles.Import(portable),"invalidProfile");
            portable.Remove("bind.Frontier.Y");
            portable["bind.Rdr2.Y"]="not-a-key";
            Reject(()=>Profiles.Import(portable),"invalidBinding");

            var store=new Store(Path.Combine(Output,"Frontier "+Files.Id()),"en");
            var old=store.Saved.Copy();
            old["Layout"]="Rdr2";
            old["bind.Rdr2.Y"]="U";
            old["Future.Option"]="keep";
            old.Save(store.ProfileFile);
            var original=Files.Hash(store.ProfileFile);
            string legacy=Path.Combine(store.InstanceDir,"Bindings",store.ProfileId+"-Rdr2.ini");
            new Bag { ["Y"]="N", ["Future"]="keep" }.Save(legacy);
            store=new Store(store.Root,"en");
            Check(!store.Recovered && store.Saved["Layout"]=="Frontier" && Profiles.Map(store.Saved)["Y"]=="U" &&
                Files.Hash(store.ProfileFile)==original,"open legacy profile without rewriting it");
            store.ReadBindings();
            store.WriteBindings();
            var saved=Bag.Read(store.ProfileFile);
            Check(saved["Layout"]=="Frontier" && saved["bind.Frontier.Y"]=="N" && !saved.ContainsKey("bind.Rdr2.Y") &&
                saved["Future.Option"]=="keep" && Bag.Read(store.Bindings)["Future"]=="keep","F10 edits and unknown keys survive migration");
            string current=Path.Combine(store.InstanceDir,"Bindings",store.ProfileId+"-Frontier.ini");
            new Bag { ["Y"]="Z" }.Save(current);
            store.ReadBindings();
            Check(Profiles.Map(store.Saved)["Y"]=="Z" && Bag.Read(legacy)["Y"]=="N","current layout file takes priority");
        }
        static void CheckUpdates()
        {
            var asset=new Downloads.Asset{name="Chaser-1.10.0-win-x64.zip",size=500,digest="sha256:"+new string('b',64)};
            var release=new Downloads.Release{tag_name="v1.10.0",assets=new[]{asset}};
            Check(PlayerUpdate.Select(new Downloads.Release{tag_name="v1.0.6.1",assets=new[]{new Downloads.Asset{
                name="Chaser-1.0.6.1-win-x64.zip",size=500,digest=asset.digest}}},"1.0.6").Version=="1.0.6.1","four-part update");
            Check(PlayerUpdate.Select(release,"1.9.9.1").Version=="1.10.0","numeric update ordering");
            Check(PlayerUpdate.Select(release,"1.10.0")==null &&
                  PlayerUpdate.Select(release,"1.10.0-preview.19")==null &&
                  PlayerUpdate.Select(release,"1.10.0.1")==null,"no downgrade or same-line preview replacement");
            release.tag_name="v1.10.0-rc.3";
            Reject(()=>PlayerUpdate.Select(release,"1.9.0"),"updateFailed");
            release.tag_name="v1.10.0";
            asset.name="Chaser-1.10.0-source.zip";
            Reject(()=>PlayerUpdate.Select(release,"1.9.0"),"updateFailed");
            asset.name="Chaser-1.10.0-win-x64.zip";
            asset.digest=null;
            Reject(()=>PlayerUpdate.Select(release,"1.9.0"),"updateFailed");
            var fixture=Path.Combine(Output,"update-"+Files.Id());
            Directory.CreateDirectory(fixture);
            var archive=Path.Combine(fixture,"player.zip");
            using(var zip=System.IO.Compression.ZipFile.Open(archive,System.IO.Compression.ZipArchiveMode.Create))
            {
                for(int i=0;i<17;i++)
                    using(var s=zip.CreateEntry("Chaser-win-x64/../User/"+i).Open())s.WriteByte(42);
            }
            var dest=Path.Combine(fixture,"next");
            Reject(()=>PlayerUpdate.Extract(archive,dest,"1.10.0",new string('0',64)),"updateFailed");
            Reject(()=>PlayerUpdate.Extract(archive,dest,"1.10.0",Files.Hash(archive)),"updateFailed");
            Check(!Directory.Exists(dest) && !Directory.Exists(Path.Combine(fixture,"User")),"update cannot escape");
        }

        static void Unit()
        {
            CheckUpdates();
            CheckTimings();
            string dummy=Path.Combine(Output,"game-check-"+Files.Id());
            Directory.CreateDirectory(dummy);
            foreach(string name in Package.GameFiles.Where(x=>x!="MicrosoftGame.config"))
                File.WriteAllText(Path.Combine(dummy,name),"synthetic");
            Check(Package.MissingGameFiles(dummy).SequenceEqual(new[]{"MicrosoftGame.config"}),"identify missing manifest");
            File.WriteAllText(Path.Combine(dummy,"microsoftgame.Config.TXT"),"<Game/>");
            Check(Package.MissingGameFiles(dummy).Length==0,"case-insensitive text manifest");
            File.WriteAllBytes(Path.Combine(dummy,"MicrosoftGame.config"),new byte[0]);
            File.WriteAllBytes(Path.Combine(dummy,"audio.rpf"),new byte[0]);
            Check(Package.MissingGameFiles(dummy).SequenceEqual(new[]{"MicrosoftGame.config","audio.rpf"}),"bad primary wins and failed file names survive");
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
            var stablePlan=new System.Diagnostics.ProcessStartInfo();
            stablePlan.EnvironmentVariables["LARP_FRAME_GENERATION"]="3";
            stablePlan.EnvironmentVariables["LARP_ANISO_16"]="1";
            stablePlan.EnvironmentVariables["LARP_FRAME_PACING"]="1";
            stablePlan.EnvironmentVariables["LARP_SECONDARY_MIP_BIAS"]="soft";
            stablePlan.EnvironmentVariables["LARP_RR_RAW"]="1";
            StableHost.Filter(stablePlan);
            Check(stablePlan.EnvironmentVariables["LARP_FRAME_GENERATION"]=="3" &&
                stablePlan.EnvironmentVariables["LARP_ANISO_16"]=="1" &&
                stablePlan.EnvironmentVariables["LARP_FRAME_PACING"]=="1" &&
                stablePlan.EnvironmentVariables["LARP_SECONDARY_MIP_BIAS"]=="soft" &&
                stablePlan.EnvironmentVariables["LARP_RR_RAW"]==null &&
                StableHost.Supports("Aniso") && StableHost.Supports("Surface") && StableHost.Supports("Pacing") && !StableHost.Supports("RawReflections") && !StableHost.TimedBenchmark,"stable engine capabilities");
            Console.WriteLine("Driver readback "+NvidiaProfile.State());
            var staging=Path.Combine(Output,"cancel-"+Files.Id());
            using(var cancel=new CancellationTokenSource())
            {
                cancel.Cancel();
                try { Package.Prepare(null,staging,(k,n,t)=>{throw new Exception("unexpected request");},cancel.Token);throw new Exception("not cancelled"); }
                catch(OperationCanceledException) {Check(!Directory.Exists(staging),"cancel before network");}
            }
            Reject(()=>Package.Prepare(null,staging,(k,n,t)=>{throw new Exception("unexpected request");},
                CancellationToken.None),"sourceMismatch");
            var a=Bag.Parse(Files.Asset("English"),true);var b=Bag.Parse(Files.Asset("Russian"),true);
            Check(a.Keys.SequenceEqual(b.Keys) && a.Count>400,"locale parity");
            Check(a.Keys.All(k=>Regex.Matches(a[k],@"\{\d+\}").Cast<Match>().Select(m=>m.Value).OrderBy(x=>x)
                .SequenceEqual(Regex.Matches(b[k],@"\{\d+\}").Cast<Match>().Select(m=>m.Value).OrderBy(x=>x))),"locale placeholders");
            Check(Profiles.Options.Concat(Profiles.Controls).All(o=>a.ContainsKey("hint."+o.Key)&&a.ContainsKey("option."+o.Key)),"option captions");
            Check(Profiles.Actions.All(k=>a.ContainsKey("key."+k) && Bindings.Groups.Values.Any(g=>g.Contains(k))),"all keys visible and contextual");
            FrontierMigration();
            foreach(string k in Profiles.Layouts)
            {
                var layout=Profiles.Builtins[k];
                Check(layout.Keys.SequenceEqual(Profiles.Builtins["Hybrid"].Keys),k+" map coverage");
                foreach(var kv in layout)if(kv.Key!="Prompts" && !Profiles.ValidBinding(kv.Key,kv.Value))throw new Exception(k+" invalid "+kv.Key+"="+kv.Value);
            }
            Check(new Pad.State{LX=20480,LY=-20480,Buttons=4096}.Navigation==4106,"controller axes and confirm");
            Check(Bindings.KeyName(Key.D2)=="2" && Bindings.KeyName(Key.LeftShift)=="Shift","keyboard capture");
            // VODKA fdbe3290 (rodziggy). WPF already reports the layout-specific VK.
            foreach(int vk in new[]{0xBA,0xBB,0xBC,0xBD,0xBE,0xBF,0xC0,0xDB,0xDC,0xDD,0xDE,0xE2})
            {
                string captured=Bindings.KeyName(KeyInterop.KeyFromVirtualKey(vk));
                Check(captured=="0x"+vk.ToString("X2") && Profiles.ValidBinding("MoveUp",captured),
                    "OEM virtual key "+vk);
            }
            Check(Bindings.Normal("0xBA")==Bindings.Normal("Semicolon"),"OEM conflict alias");
            using(var guard=new Mutex(false))
            using(var ready=new ManualResetEvent(false))
            using(var finish=new ManualResetEvent(false))
            {
                var owner=new Thread(()=>{guard.WaitOne();ready.Set();finish.WaitOne();guard.ReleaseMutex();});
                owner.Start();
                try { Check(ready.WaitOne(2000) && !Program.AcquireStartup(guard,10),"busy startup excluded"); }
                finally { finish.Set();owner.Join(); }
                Check(Program.AcquireStartup(guard,2000),"startup after release");
                guard.ReleaseMutex();
                var abandoned=new Thread(()=>guard.WaitOne());
                abandoned.Start();abandoned.Join();
                Check(Program.AcquireStartup(guard,2000),"startup after owner death");
                guard.ReleaseMutex();
            }
            var p=Profiles.Defaults();
            Check(Profiles.Classify(p)=="Balanced","native reference");
            VerifyMorePresets(p,a,b);
            foreach(string tier in Profiles.Presets)Check(Profiles.Classify(Profiles.Preset(p,tier))==tier,"classify "+tier);
            Check(Profiles.Map(p)["MoveUp"]=="W" && Profiles.Map(p)["A"]=="Enter","Hybrid keyboard and boat");
            Check(!Bindings.Conflicts(p,"AircraftYawLeft","Q").Any(),"context overrides");
            Check(Bindings.Conflicts(p,"MoveUp","S").Any(x=>x.EndsWith("boat")),"boat conflict");
            var pilot=p.Copy();
            Check(!Bindings.ActiveKeys("air",Profiles.Map(pilot)).Contains("AircraftFire"),"flight actions opt-in");
            Profiles.SetBinding(pilot,"AircraftBumperYaw","1");
            Profiles.SetBinding(pilot,"AircraftFire","Space");
            Profiles.SetBinding(pilot,"Walk","LAlt");
            var flight=Profiles.Map(Profiles.Import(Profiles.Export(pilot)));
            Check(Bindings.ActiveKeys("air",flight).Contains("AircraftFire") && flight["Walk"]=="LAlt" && flight["AircraftFire"]=="Space","flight and walk survive portable profiles");
            var boat=Profiles.Map(p);
            Check(Bindings.ActiveKeys("boat",boat).Contains("X") && !Bindings.ActiveKeys("boat",boat).Contains("Handbrake"),"boat jump uses X independently of land handbrake");
            boat["KeyboardDriving"]="0";
            Check(Bindings.ActiveKeys("boat",boat).Contains("RT") && Bindings.ActiveKeys("drive",boat).Contains("LT") &&
                !Bindings.ActiveKeys("air",boat).Contains("AircraftYawLeft"),"direct trigger and yaw context");
            Check(!Profiles.ValidBinding("A","0x01,Mouse1") && !Profiles.ValidBinding("A","WheelUp,0xe") &&
                !Profiles.ValidBinding("A","Num9,0x69") && !Profiles.ValidBinding("A","0x0") &&
                Profiles.ValidBinding("A","LCtrl,RCtrl") && !Profiles.ValidBinding("A","LCtrl,0xa2"),"alias validation preserves independent modifier sides");
            var collision=p.Copy();
            Profiles.SetBinding(collision,"MoveDown","RCtrl, 0x01, 0x71");
            Check(Bindings.PanelConflicts(collision,"F2").Contains("MoveDown") &&
                Bindings.Conflicts(collision,"MoveUp","Ctrl").Any(x=>x.Contains("|MoveDown|")) &&
                Bindings.Conflicts(collision,"MoveUp","Mouse1").Any(x=>x.Contains("|MoveDown|")) &&
                !Bindings.Conflicts(collision,"MoveUp","LCtrl").Any(x=>x.Contains("|MoveDown|")),
                "panel, mouse and generic modifiers compare by virtual key");
            Check(Bindings.Conflicts(p,"MoveUp","F10").Any(x=>x.Contains("hotkey")),"reserved key collision");
            Check(!Profiles.ValidBinding("RightStickMouse","A, B") && !Profiles.ValidBinding("A","X, X") &&
                !Profiles.ValidBinding("A","Q\nname=bad") && Profiles.ValidBinding("A","Mouse1, X"),"parser limits");
            string folder=Path.Combine(Output,"проверка "+Files.Id());
            var s=new Store(folder,"ru");
            {
                string root=Path.Combine(Output,Files.Id()),backups=Path.Combine(Output,Files.Id());
                string slot=Path.Combine(root,"data","7952987A","saves","user","guid","SARC0000~f3a9b4e1a0576c96");
                string v=Path.Combine(slot,"v1");
                Directory.CreateDirectory(v);
                using(var writer=new BinaryWriter(File.Create(Path.Combine(v,"manifest"))))
                    foreach(var text in new[]{"SARC0000","display","slot"}){writer.Write(text.Length);writer.Write(Encoding.UTF8.GetBytes(text));}
                Check(Saves.Count(root)==0,"missing story blob");
                File.WriteAllText(Path.Combine(v,"0"),"progress");
                Directory.CreateDirectory(Path.Combine(slot,"v2"));
                File.WriteAllText(Path.Combine(slot,"v2","manifest"),"torn");
                Directory.CreateDirectory(Path.Combine(slot,"v3.new"));
                Check(Saves.Count(root)==1,"discover intact older story version");
                Reject(()=>Saves.Backup(root,Path.Combine(root,"data")),"unsafePath");
                var first=Saves.Backup(root,backups);
                var second=Saves.Backup(root,backups);
                Check(first!=second && Saves.Count(first)==1 && Saves.Count(second)==1 &&
                      File.ReadAllText(first+v.Substring(root.Length)+"\\0")=="progress" &&
                      File.Exists(Path.Combine(slot,"v2","manifest")),"independent verified save backups retain source");
            }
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
            var hybrid=new Hardware{Avx2=true,AvailableRam=18*G,Commit=28*G};
            hybrid.Parse("gpu|17|4318|11525|8589934592|7340032000|0|1|12|102|0|NVIDIA RTX 5060");
            hybrid.Parse("gpu|9|4098|5710|512000000|18000000000|1|1|11|102|1|Radeon");
            hybrid.Parse("output|9|DISPLAY2|0");
            var chosen=hybrid.Render("auto");
            Check(hybrid.DedicatedChoice("auto",p)?.Id=="17" && chosen.Id=="9" && chosen==hybrid.Render("auto") &&
                chosen==hybrid.Owner("DISPLAY2"),"hybrid hint preserves the Windows default and display");
            Check(hybrid.DedicatedChoice(chosen.Key,p)==null && h.DedicatedChoice("auto",p)==null,
                "no hint for manual choice or default discrete adapter");
            var arcOnly=p.Copy();arcOnly["Generation"]="xess3";
            Check(hybrid.DedicatedChoice("auto",arcOnly)==null,"adapter hint verifies the requested generation mode");
            hybrid.Adapters[0].Supported=false;
            Check(hybrid.DedicatedChoice("auto",p)==null,"unsupported discrete adapter is not offered");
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
            string[] lab={"LARP_CUT_PSO_PRELOAD","LARP_WARM_SIBLINGS","LARP_LAZY_DRAWN_REPLAY","LARP_STREAM_SCORE","LARP_STREAM_SPEED_RULE","CHASER_SPLIT_LIGHTING","LARP_FRAME_CATCH_UP","CHASER_WARM_BURST",
                "CHASER_TRIAL_MODE","CHASER_TRIAL_WARM","CHASER_FLIGHT_PREFIX","CHASER_TEMPORAL_GI",
                "CHASER_TILE_TRACE","CHASER_RT_LIFETIME","CHASER_FRAME_LINKS","CHASER_WARP_COVERAGE"};
            foreach(string k in lab) Environment.SetEnvironmentVariable(k,"1");
            Environment.SetEnvironmentVariable("LARP_LAZY_PIPELINES","0");
            var info=Runtime.Plan(s,g,m,true);var e=info.EnvironmentVariables;
            Check(e["LARP_LAZY_PIPELINES"]=="1","selective startup by default");
            Check(e["LARP_PANEL_KEY"]==null && e["LARP_FRAME_PACING"]==null && e["LARP_DUALSENSE"]==null,"preserve live F10 choices and controller auto");
            Check(e["LARP_STREAM_SPEED_RULE"]==null && e["LARP_STREAM_SCORE"]==null,"default leaves the driving rule untouched");
            foreach(string rule in new[]{"soft","off"})
            {
                s.Saved["DrivingDetail"]=rule;
                var driving=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
                Check(driving["LARP_STREAM_SPEED_RULE"]==rule && driving["LARP_STREAM_SCORE"]==null &&
                    driving["LARP_TEXTURE_DETAIL"]==e["LARP_TEXTURE_DETAIL"] && driving["LARP_NO_MODS"]=="1","driving detail "+rule);
            }
            s.Saved["DrivingDetail"]="auto";
            var old092=s.Saved.Copy();
            s.Saved["ControllerOnly"]="1";s.Saved["Throttle"]="300";s.Saved["SonyInput"]="off";s.Saved["SonySpeaker"]="1";
            s.Install["Display"]="primary";
            var padOnly=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(padOnly["LARP_MNK"]=="0" && padOnly["LARP_GAS_RISE_MS"]==null && padOnly["LARP_DS_SPEAKER"]=="0" &&
                padOnly["LARP_DISPLAY"]=="primary" && padOnly["LARP_NO_MODS"]=="1","controller-only launch");
            s.Saved["ControllerOnly"]="0";s.Install["Display"]="missing-monitor";
            var mixedPlan=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(mixedPlan["LARP_MNK"]==null && mixedPlan["LARP_GAS_RISE_MS"]=="300" && mixedPlan["LARP_DISPLAY"]==null,"restore bindings and ignore missing display");
            s.Install.Remove("Display");s.Saved=old092.Copy();
            s.Saved["Model"]="K";s.Saved["RrPreset"]="E";s.Saved["Reconstruct"]="1";
            var rrCheck=Runtime.Plan(s,g,null,false).EnvironmentVariables;
            s.Saved["Reconstruct"]="0";
            var srCheck=Runtime.Plan(s,g,null,false).EnvironmentVariables;
            Check(rrCheck["LARP_DLSS_PRESET"]=="K" && rrCheck["LARP_RR_PRESET"]=="E" &&
                srCheck["LARP_DLSS_PRESET"]=="K" && srCheck["LARP_RR_PRESET"]==null && s.Saved["RrPreset"]=="E","independent RR and SR model requests");
            s.Saved=old092;
            s.Saved["Meters"]="full";s.Saved["SteadyAudio"]="1";s.Saved["MouseBatch"]="1";
            s.Saved["MenuKey"]="F1";s.Saved["CameraKey"]="F3";
            s.Saved["PanelKey"]="F2";s.Saved["SonyInput"]="native";s.Saved["Pacing"]="1";
            var panelPlan=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(panelPlan["LARP_PANEL_KEY"]=="F2" && panelPlan["LARP_FRAME_PACING"]=="1" && panelPlan["LARP_DUALSENSE"]=="native","pacing, panel and HID reach the host");
            Check(Bindings.Conflicts(s.Saved,"MoveUp","0x71").Any(x=>x.Contains("hotkey")) &&
                !Bindings.Conflicts(s.Saved,"MoveUp","F9").Any(x=>x.Contains("hotkey")),"selected hotkey replaces F9 and respects numeric aliases");
            Check(panelPlan["LARP_AUDIO_BUFFER_MS"]=="150" && panelPlan["LARP_AUDIO_MMCSS"]=="1","audio buffer opt-in");
            Check(panelPlan["LARP_PERF_OVERLAY"]=="full" && panelPlan["LARP_SETTINGS_KEY"]=="F1" &&
                panelPlan["LARP_CAMERA_KEY"]=="F3" && panelPlan["LARP_MOUSE_RAW_BATCH"]=="1","shortcut and overlay plan");
            s.Saved["CameraKey"]="F1";Check(Profiles.DuplicateShortcut(s.Saved),"duplicate hotkey");
            s.Saved["MenuKey"]="F10";s.Saved["CameraKey"]="F7";s.Saved["Meters"]="off";
            s.Saved["SteadyAudio"]="0";s.Saved["MouseBatch"]="0";
            s.Saved["PanelKey"]="auto";s.Saved["SonyInput"]="auto";s.Saved["Pacing"]="auto";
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
            var outputs=Profiles.Options.Single(o=>o.Key=="Output").Values;
            Check(outputs.Length==14 && outputs.Distinct().Count()==14 && outputs[0]=="1920x1080" &&
                "1920x1080|1280x720|1664x936|1680x1050|1920x1200|2560x1440".Split('|').All(outputs.Contains),"all existing fixed output presets preserved");
            Check(string.Join("|",outputs.Select(Profiles.Aspect))==
                "16:9|16:9|16:9|16:9|16:9|16:10|16:10|16:10|16:10|21:9|3:2|4:3|4:3|4:3" &&
                Profiles.Aspect("3840x2160")=="" && !outputs.Contains("auto"),"output groups and limits");
            var oldSize=s.Saved["Output"];
            foreach(var size in outputs)
            {
                s.Saved["Output"]=size;
                var args=Runtime.Plan(s,g,new Session(),true);
                Check(args.EnvironmentVariables["LARP_RESOLUTION"]==size &&
                    args.EnvironmentVariables["LARP_ULTRAWIDE"]==null && args.Arguments.Contains("series-s"),"explicit output "+size);
            }
            s.Saved["Output"]=oldSize;
            string inherited=Environment.GetEnvironmentVariable("VICTORY_GAME_DIR");
            Environment.SetEnvironmentVariable("VICTORY_GAME_DIR",Output);
            System.Diagnostics.ProcessStartInfo child;
            try {child=Runtime.ProcessInfo("--version");}
            finally {Environment.SetEnvironmentVariable("VICTORY_GAME_DIR",inherited);}
            Check(child.EnvironmentVariables["VICTORY_GAME_DIR"]==null,"explicit output uses the selected game folder");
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
            s.Saved["Forecast"]="both";s.Saved["ReplayDrawn"]="1";
            var leanPlan=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(leanPlan["LARP_PRELOAD_NO_DEPTH"]=="drawn" && leanPlan["CHASER_RECENT_PRELOAD"]=="predictive" &&
                leanPlan["LARP_CUT_PSO_PRELOAD"]==null && leanPlan["LARP_WARM_SIBLINGS"]==null &&
                leanPlan["LARP_LAZY_DRAWN_REPLAY"]==null,"preserve predictive retention budget");
            s.Saved["LeanPreload"]="0";
            var complete=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(complete["LARP_LAZY_DRAWN_REPLAY"]==null && complete["LARP_CUT_PSO_PRELOAD"]=="1" &&
                complete["LARP_WARM_SIBLINGS"]=="1" && complete["LARP_PRELOAD_NO_DEPTH"]==null,"full Auto predictions");
            s.Saved["FullPrecompile"]="0";
            foreach(string pick in new[]{"cuts","siblings","both","off"})
            {
                s.Saved["Forecast"]=pick;
                var lazy=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
                var probe=Runtime.Plan(s,g,null,false).EnvironmentVariables;
                Check(lazy["LARP_LAZY_DRAWN_REPLAY"]=="1" && lazy["LARP_LAZY_PIPELINES"]=="1" &&
                    lazy["LARP_CUT_PSO_PRELOAD"]==((pick=="both" || pick=="cuts")?"1":null) &&
                    lazy["LARP_WARM_SIBLINGS"]==((pick=="both" || pick=="siblings")?"1":null) &&
                    probe["LARP_CUT_PSO_PRELOAD"]==null && probe["LARP_WARM_SIBLINGS"]==null &&
                    probe["LARP_LAZY_DRAWN_REPLAY"]==null && Profiles.Nonstandard(s.Saved) &&
                    Profiles.Import(Profiles.Export(s.Saved)).Get("Forecast")==pick,"selective startup "+pick);
            }
            s.Saved["ReplayDrawn"]="0";s.Saved["FullPrecompile"]="1";
            s.Saved["KeptMips"]="cold";
            var coldMips=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(coldMips["CHASER_COLD_MIPS"]=="1" && coldMips["LARP_KEPT_MIPS_MB"]=="64" &&
                Runtime.Plan(s,g,null,false).EnvironmentVariables["CHASER_COLD_MIPS"]==null &&
                full["CHASER_COLD_MIPS"]==null && full["LARP_KEPT_MIPS_MB"]=="64" &&
                Profiles.Import(Profiles.Export(s.Saved)).Get("KeptMips")=="cold" &&
                Profiles.Nonstandard(s.Saved),"adaptive mip limit, profile round trip, preflight and isolation");
            s.Saved["KeptMips"]="64";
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
            VerifyImageControls(g,igpu);
            VerifyRecovery();
            VerifyIncidents();
            VerifyBenchmark(g);
            var nearStore=new Store(Path.Combine(Output,"Near "+Files.Id()),"en");
            nearStore.Install["Game"]=Output;nearStore.Install["Shaders"]=Output;
            var near=nearStore.Saved;
            near["Scale"]="near90";
            var nearPlan=Runtime.Plan(nearStore,g,new Session(),true).EnvironmentVariables;
            Check(nearPlan["LARP_UPSCALER_SCALE"]=="0.9" && nearPlan["LARP_RESOLUTION"]=="1920x1080" &&
                nearPlan["LARP_DLSS_PRESET"]=="M" && nearPlan["LARP_RT"]=="hardware" &&
                Profiles.Import(Profiles.Export(near))["Scale"]=="near90" && Profiles.Nonstandard(near) &&
                Profiles.Trim(near)["Scale"]=="quality","near-native DLSS plan and recovery");
            near["Upscaler"]="fsr";
            Reject(()=>Profiles.Validate(near),"invalidProfile");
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
            string legacyWide=Path.Combine(engine,"ultrawide");
            Directory.CreateDirectory(legacyWide);
            Package.CheckManifest(engine,"engine",true);
            Check(Directory.Exists(legacyWide),"old empty hosted directory tolerated without cleanup");
            string unlisted=Path.Combine(legacyWide,"unexpected.dll");
            File.WriteAllText(unlisted,"inert");
            Reject(()=>Package.CheckManifest(engine,"engine",true),"staleRuntime");
            File.Delete(unlisted);
            Directory.CreateDirectory(Path.Combine(legacyWide,"nested"));
            Reject(()=>Package.CheckManifest(engine,"engine",true),"staleRuntime");
            Directory.Delete(Path.Combine(legacyWide,"nested"));
            string stale=Path.Combine(engine,"old.dll");
            File.WriteAllText(stale,"old");Reject(()=>Package.CheckManifest(engine,"engine",true),"staleRuntime");
            File.Delete(stale);
            string dll=Path.Combine(engine,"SDL3.dll");
            File.Delete(dll);Reject(()=>Package.CheckManifest(engine,"engine",true),"badRuntime");
            File.WriteAllText(dll,"incomplete");Reject(()=>Package.CheckManifest(engine,"engine",true),"badRuntime");
            Directory.Delete(engine,true);
        }
        static void VerifyImageControls(Gpu g,Gpu other)
        {
            var s=new Store(Path.Combine(Output,"Images "+Files.Id()),"en");
            s.Install["Game"]=Output;
            s.Install["Shaders"]=Output;
            var bag=s.Saved;
            var basic=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(basic["LARP_DLSS_PRESET"]=="M" && basic["LARP_FRAME_GENERATION"]=="0" && basic["LARP_FRAME_RATE"]=="30" &&
                new[]{"LARP_COLOR_FILTER","LARP_ANISO_16","LARP_SECONDARY_MIP_BIAS","LARP_NO_LETTERBOX","LARP_FULL_REFLECTIONS",
                    "LARP_D3D12_BG_MODE","LARP_DRIVER_CACHE_TRIM","LARP_DRIVER_CACHE_WARM","LARP_RR_MENU_PLAIN","LARP_RR_HOLD_FRAMES"}
                    .All(name=>basic[name]==null),"new picture and driver controls preserve original launch defaults");
            var exported=Profiles.Export(bag);
            foreach(var o in Profiles.Options.Where(x=>x.NewControl))exported.Remove(o.Key);
            Check(Profiles.Export(Profiles.Import(exported)).Same(Profiles.Export(bag)),"pre-upgrade profiles retain all defaults");
            bag["Model"]="auto";bag["Surface"]="soft";bag["Aniso"]="1";bag["Letterbox"]="1";bag["Tint"]="50";
            bag["FullDetail"]="1";bag["Background"]="1";bag["DriverCache"]="pressure";bag["RrGaps"]="hold2";
            var applied=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
            Check(applied["LARP_DLSS_PRESET"]==null && applied["LARP_SECONDARY_MIP_BIAS"]=="soft" &&
                applied["LARP_ANISO_16"]=="1" && applied["LARP_NO_LETTERBOX"]=="1" &&
                applied["LARP_COLOR_FILTER"]=="50" && applied["LARP_FULL_REFLECTIONS"]=="1" &&
                applied["LARP_D3D12_BG_MODE"]=="no-work" && applied["LARP_DRIVER_CACHE_TRIM"]=="pressure" &&
                applied["LARP_DRIVER_CACHE_WARM"]=="0" && applied["LARP_RR_HOLD_FRAMES"]==null &&
                Profiles.Nonstandard(bag) && Profiles.Export(Profiles.Import(Profiles.Export(bag))).Same(Profiles.Export(bag)),"opt-in driver, model and scene controls");
            bag["Model"]="L";bag["Ray"]="off";bag["DriverCache"]="warm";
            var probe=Runtime.Plan(s,g,null,false).EnvironmentVariables;
            Check(probe["LARP_D3D12_BG_MODE"]==null && probe["LARP_DRIVER_CACHE_WARM"]==null &&
                probe["LARP_NO_LETTERBOX"]==null && probe["LARP_DLSS_PRESET"]=="L" &&
                probe["LARP_FULL_REFLECTIONS"]==null,"probes skip driver switches, explicit L preserved, RT off");
            var preview=Hardware.ForAdapter(other,bag);
            Check(preview["DriverCache"]=="off" && !preview.On("Background") && bag["DriverCache"]=="warm" &&
                Runtime.Plan(s,other,new Session(),true).EnvironmentVariables["LARP_D3D12_BG_MODE"]==null,
                "driver workaround is NVIDIA only and leaves saved profile intact");
            Check(Runtime.Plan(s,g,new Session(),true).EnvironmentVariables["LARP_DRIVER_CACHE_WARM"]=="auto",
                "driver cache probe requires explicit warm policy");
            bag["GpuTrial"]="dxcache";
            Check(Runtime.Plan(s,g,new Session(),true).EnvironmentVariables["LARP_DRIVER_CACHE_WARM"]==null,
                "Chaser early cache checks take precedence");
            var before=Profiles.Defaults();
            before["Scale"]="near90";before["Warp"]="1";before["Reconstruct"]="1";before["Generation"]="2x";
            var first=Profiles.Trim(before,true);
            var second=Profiles.Trim(first,true);
            var third=Profiles.Trim(second,true);
            Check(before.On("Reconstruct") && !first.On("Reconstruct") && first.On("Warp") &&
                !second.On("Warp") && second["Texture"]=="0" && third["Texture"]=="1" &&
                third["Scale"]=="near90" && third["Generation"]=="2x" && third["Ray"]=="hardware",
                "trim extras and textures before reducing scale without changing generation");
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
            Check(menu["proDetail"].On("FullDetail") && menu["proDetail"].On("ProDetail") &&
                menu["proDetail"]["Generation"]=="off","experimental detail is a separate native preset");
            Check(menu["ram"]["DecodeRam"]=="repeat" && menu["ram"].On("FullPrecompile") &&
                menu["ram"]["Generation"]=="2x" && menu["ram"]["Scale"]=="native" &&
                menu["vram"]["Texture"]=="2" && sample.Same(original),"memory drafts keep rendering and source");
            Check(menu["near90"]["Scale"]=="near90" && !MorePresets.Choices(rtx,menu["near90"]).ContainsKey("near90"),
                "90 percent comparison keeps the rest of the profile");
            foreach(var id in new[]{"noQueries","noFg","noRt","near90","modelK","vram","fsr","xess"})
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
                    var wanted=Profiles.Preset(sample,tier);
                    if(device==older)wanted["Model"]="auto";
                    Check(Profiles.CardTier(card,device)==tier && card["Generation"]=="off" && card["Cap"]=="30" &&
                        (device.Rtx ? card.Same(wanted) :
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
