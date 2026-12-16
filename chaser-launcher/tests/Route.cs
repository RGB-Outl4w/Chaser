using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Chaser
{
    internal static partial class Checks
    {
        static int Route(string[] args,Hardware h,Application app)
        {
            if((args[0]!="fg-route" && args[0]!="route" && args[0]!="setup-only") || args.Length!=5 || !Profiles.Presets.Contains(args[2]))
                throw new Exception("route requires a tier, script and duration");
            string dir=Path.Combine(Output,"Gameplay");
            if(!File.Exists(Path.Combine(dir,"isolated.txt")) || File.ReadAllText(Path.Combine(dir,"isolated.txt")).Trim()!="Chaser isolated QA")
                throw new Exception("No isolated QA directory.");
            var s=Fresh(dir);
            if(!Files.Nested(s.DataRoot,dir) || !Directory.Exists(Path.Combine(dir,"isolated","data")))throw new Exception("Missing fixture");
            s.Install["Location"]=Path.Combine(dir,"isolated");s.SaveInstall();
            Files.Plain(s.DataRoot);Files.Plain(s.Data);Files.Plain(s.Cache);
            var p=Profiles.Preset(s.Saved,args[2]);
            if(args[0]=="fg-route")
            {
                p["Generation"]="2x";
                if(!Generation.Ready(h.Render("auto"),p,s.User))throw new Exception("Missing verified Streamline");
            }
            s.Save(p);
            h.Memory();
            if(h.AvailableRam<18500*Space.MiB || h.Commit<29*Space.GiB)throw new Exception("Guard: wait for memory.");
            var guard = new Shell(s,new Locale("en"));
            guard.PrepareRoute(h,args[3],int.Parse(args[4]),args[0]=="setup-only");
            return app.Run(guard);
        }
    }

    internal sealed partial class Shell
    {
        bool testRoute;
        string input;
        partial void ConfigureCheck(ProcessStartInfo plan)
        {
            if (!testRoute)return;
            plan.EnvironmentVariables["LARP_INPUT_SCRIPT"]=input;
            Console.WriteLine("Plan "+string.Join(" ",new[]{"LARP_FRAME_RATE","LARP_FRAME_GENERATION","LARP_RT","LARP_UPSCALER_SCALE","LARP_DLSS_PRESET","CHASER_QUERY_POOL","CHASER_ADAPTER_LUID"}.Select(k=>k+"="+plan.EnvironmentVariables[k])));
        }
        internal void PrepareRoute(Hardware h,string script,int seconds,bool setupOnly)
        {
            if(!File.Exists(script) || seconds<45 || seconds>300)throw new Exception("Invalid route");
            input=script;testRoute=true;
            loaded=true;hw=h;Package.Inputs(store);
            problem=hw.Problem(Gpu,draft);space=Space.Check(store,draft);
            if(problem!="" || space.Warn)throw new Exception("Guard: "+problem+"/"+space.Free);
            var check=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(500)};
            var timer=Stopwatch.StartNew();
            var own=Process.GetCurrentProcess();
            int peak=0;bool closed=false;string reason="";long enter=0;
            TimeSpan cost=TimeSpan.Zero;
            ShowInTaskbar=false; ShowActivated=false;WindowStartupLocation=WindowStartupLocation.Manual;Left=-5000;Top=-4200;
            check.Tick+=(s,e)=>{
                own.Refresh();peak=Math.Max(peak,(int)(own.PrivateMemorySize64/Space.MiB));
                if(game!=null && !game.HasExited)
                {
                    if(enter==0){enter=timer.ElapsedMilliseconds;cost=own.TotalProcessorTime;}
                    hw.Memory();long elapsed=timer.ElapsedMilliseconds-enter;
                    if(elapsed>=seconds*1000 || hw.AvailableRam<5100*Space.MiB || hw.Commit<9200*Space.MiB)
                    {
                        if(!closed)
                        {
                            reason=elapsed>=seconds*1000?"time":"memory";
                            game.Refresh();closed=game.CloseMainWindow();
                            Console.WriteLine("Close "+reason+" after "+elapsed+" ms, requested "+closed);
                        }
                    }
                    if(elapsed>0 && elapsed%15000<515)Console.WriteLine("T "+elapsed+" frame "+metrics.LastFrame+" card "+metrics.PeakCard+" UI "+peak+" MiB");
                }
                if(!busy && !scanning)
                {
                    check.Stop();
                    var row=Session.Recent(store.Metrics).FirstOrDefault();
                    Console.WriteLine("Exit "+problem+" "+failure+" UI peak "+peak+" MiB, CPU "+(own.TotalProcessorTime-cost).TotalMilliseconds+" ms");
                    if(row!=null)Console.WriteLine(row.Encode());
                    bool ok=closed && reason=="time" && failure=="" && problem=="" && row!=null && row.On("Clean")
                        && row.Number("Frames")>=900 && metrics.Suspended && metrics.Idle && metrics.Ended && metrics.RenderId==Gpu.Id;
                    string tier=Profiles.Classify(store.Saved);
                    string measured=row?.Get("RenderW")+"x"+row?.Get("RenderH");
                    string expected=tier=="Quality"?"1472x832":tier=="Performance"?"1120x624":"1280x720";
                    ok=ok && (setupOnly
                        ? row.On("Unverified") && !row.On("Dlss") && !File.Exists(store.LastGood)
                        : row.On("Dlss") && measured==expected && row.Number("OutputW")==1920 && row.Number("OutputH")==1080
                            && (store.Saved.Get("Generation")=="2x" ? row.On("FgReported") && !File.Exists(store.LastGood) : File.Exists(store.LastGood)));
                    Console.WriteLine($"Verified={ok} setupOnly={setupOnly} render={metrics.RenderId} suspend={metrics.Suspended} end={metrics.Ended} idle={metrics.Idle}");
                    Application.Current.Shutdown(ok?0:1);
                }
            };
            Loaded+=(s,e)=>{
                Status();tick.Start();check.Start();
                play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
        }
    }
}
