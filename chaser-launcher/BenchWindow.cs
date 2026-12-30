using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    internal sealed partial class Shell
    {
        CancellationTokenSource benchStop;
        bool benchLow,benchCloseSent;
        string benchFile=>Path.Combine(store.InstanceDir,"benchmark-latest.ini");

        [DllImport("kernel32.dll")]
        static extern bool GetSystemTimes(out long idle,out long kernel,out long user);

        // Low sustained host FPS is a result. Focus loss or three samples of
        // competing CPU load are labelled separately from the frame times.
        void BenchmarkTick()
        {
            if(benchStop==null || game==null || game.HasExited || metrics?.Benchmark==null)return;
            if(hw.AvailableRam>=0 && hw.AvailableRam<5100*Space.MiB ||
                hw.Commit>=0 && hw.Commit<9200*Space.MiB)benchLow=true;
            bool finished;
            lock(metrics)
            {
                try
                {
                    if(GetSystemTimes(out long idle,out long kernel,out long user))
                        metrics.Benchmark.Cpu(kernel+user,idle,game.TotalProcessorTime.Ticks);
                    else metrics.Benchmark.Cpu(0,0,0);
                }
                catch(Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException)
                { metrics.Benchmark.Cpu(0,0,0); }
                finished=metrics.Benchmark.Record!=null || metrics.Benchmark.Limit;
            }
            if(!finished && !benchStop.IsCancellationRequested && !benchLow)return;
            if(!benchCloseSent && !game.HasExited)benchCloseSent=game.CloseMainWindow();
        }

        string BenchSummary(Bag row,BenchMeasure live=null)
        {
            if(row==null || !BenchMeasure.Valid(row))return T("benchIncomplete");
            string n(string key)=>Num(row,key,1000," ms");
            string ram(string key)=>row.Number(key)>0?Num(row,key,1," MiB"):"—";
            string up=Metric("Upscaler",row["Upscaler"]);
            if(row["Upscaler"]!="off")up+=" "+Metric("Scale",row["Scale"]);
            if(row["Upscaler"]=="dlss")up+=" "+Metric("Model",row["Model"]);
            string result=Metric("Output",row["Output"])+"   ·   "+up+"   ·   "+Metric("Cap",row["Cap"])+"   ·   "+
                T(row.On("Reused")?"benchReused":"benchNew")+"\n"+
                T("benchTiming",BenchMeasure.Fps(row).ToString("0.00",PerformanceCulture),n("P50"),n("P95"),n("P99"))+"\n"+
                T("benchHitches",row.Number("Over50"),row.Number("Over100"),n("HitchUs"),n("Worst"))+"\n"+
                T("benchWaits",row.Number("Waits"),row.Number("WorstWait"),row.Number("Pressure"))+"\n"+
                T("benchMemory",ram("Ram"),ram("Local"),ram("Shared"));
            result+=DriverReport(row);
            if(!row.On("Disturbed") && !row.On("Background"))
                result+="\n"+T("benchDelta",n("Delta"),n("Delta95"),row.Number("Jumps"),row.Number("Pairs"));
            string warning=live?.Warning(lang)??"";
            if(warning!="")result+="\n\n"+warning;
            if(row.ContainsKey("PortWatchMode"))result+="\n\nPortWatch\n"+EvaluatedSize(row);
            return result;
        }

        FrameworkElement BenchmarkSection()
        {
            var start=Act(T("benchStart"),async()=>await RunBenchmark(),false,"Speed");
            start.IsEnabled=false;
            var lines=V(Line(T("benchName"),T("stableTiming"),start,204));
            if(store.Global.Get("History","1")=="1" && File.Exists(benchFile))
            {
                try
                {
                    var previous=Bag.Read(benchFile,true);
                    if(BenchMeasure.Valid(previous) && !previous.On("Disturbed") && !previous.On("Background"))
                        lines.Children.Add(Line(T("benchLast"),T("benchScore",BenchMeasure.Fps(previous).ToString("0.00",PerformanceCulture),
                            Num(previous,"P99",1000," ms"),previous.Number("Over50")),
                            Act(T("details"),()=>Tell(T("benchName"),BenchSummary(previous))),204));
                }
                catch(Exception e) when (e is IOException || e is InvalidDataException ||
                    e is UnauthorizedAccessException || e is System.Text.DecoderFallbackException) {}
            }
            ((Border)lines.Children[lines.Children.Count-1]).BorderThickness=new Thickness(0);
            return Box(lines,Surface,0).Gap(0,0,0,16);
        }

        string IncompleteBenchmark(Bag profile,Bag session)=>T("benchIncomplete")+
            (PortWatch.Active(profile)?"\n\nPortWatch\n"+TestDimensions(profile,session):"");

        async Task RunBenchmark()
        {
            if(!StableHost.TimedBenchmark || busy || scanning || modal || !NoOtherGame())return;
            Bag profile;
            try {profile=Benchmark.Native(draft);}
            catch(Exception e){Explain(e);return;}
            if(!CheckTester(profile))return;
            if(!Confirm(T("benchName"),T("benchConfirm",Metric("Output",profile["Output"]),profile["Cap"]),T("benchStart")))return;

            benchStop=new CancellationTokenSource();
            var token=benchStop.Token;
            busy=true;statusOverride="";benchLow=false;benchCloseSent=false;
            Status();
            Benchmark run=null;
            string message="";
            Bag failed=null;
            try
            {
                // All game writes, including the dry binding check, use the
                // scratch store. No pending.ini, LastGood or learning changes.
                var gpu=Gpu;
                await Task.Run(()=>{
                    Package.Runtime();Package.Inputs(store);
                    hw=Hardware.Discover(store.Install.Get("Display"));
                    gpu=Gpu;
                    var issue=hw.Problem(gpu,profile);
                    if(issue!="")throw new InvalidDataException(issue);
                    if(Space.Check(store,profile).Blocked)throw new InvalidDataException("diskLow");
                });
                token.ThrowIfCancellationRequested();
                // Confirm on the UI thread, before copying any benchmark data.
                if(!ConfirmMemory(gpu,profile,benchmark:true))return;
                token.ThrowIfCancellationRequested();
                await Task.Run(()=>{
                    run=new Benchmark(store,profile,token);
                    if(Space.Check(run.Test,profile).Warn)throw new InvalidDataException("diskLow");
                    token.ThrowIfCancellationRequested();
                    Runtime.Check(run.Test,gpu);
                });
                token.ThrowIfCancellationRequested();
                if(!NoOtherGame())return;
                metrics=new Session{Benchmark=new BenchMeasure()};
                var plan=await Task.Run(()=>run.Plan(gpu,metrics));
                token.ThrowIfCancellationRequested();
                if(PortWatch.Active(profile))
                {
                    // The desktop or memory situation can change during setup.
                    hw.Screen(store.Install.Get("Display"));
                    hw.Memory();
                    string issue=hw.Problem(gpu,profile);
                    if(issue!="")throw new InvalidDataException(issue);
                }
                Runtime.Start(plan,metrics,child=>game=child);
                playing=true;minimized=false;diskAlert=false;pulses=0;Status();
                await Task.Run(()=>game.WaitForExit());
                playing=false;
                var session=metrics.Finish(game.ExitCode,profile,gpu.Id,gpu,nvState);
                if(benchLow)message=T("lowRam");
                else if(token.IsCancellationRequested)message=T("attemptCancel");
                else if(!session.On("Clean"))failed=session;
                else if(session.On("Unverified") || session.On("Fallback") || metrics.Benchmark.Record==null)
                    message=IncompleteBenchmark(profile,session);
                else
                {
                    var result=metrics.Benchmark.Finish(profile,run.WasPrepared,gpu.Id,session);
                    foreach(var key in new[]{"DriverLimit","CachePolicy","CacheAction","SrHint"})result[key]=session[key];
                    bool valid=BenchMeasure.Valid(result);
                    message=valid?BenchSummary(result,metrics.Benchmark):IncompleteBenchmark(profile,session);
                    run.MarkPrepared();
                    if(valid && metrics.Benchmark.Comparable && store.Global.Get("History","1")=="1")
                        result.Save(benchFile);
                }
            }
            catch(OperationCanceledException){message=T("attemptCancel");}
            catch(Exception ex){message=T(Error(ex));}
            finally
            {
                if(game!=null)
                {
                    if(!game.HasExited)
                    {
                        benchStop.Cancel();
                        playing=true;
                        await Task.Run(()=>game.WaitForExit());
                    }
                    game.Dispose();game=null;
                }
                playing=false;
                try {if(run!=null)await Task.Run(()=>run.Dispose());}
                catch(Exception){message+="\n"+T("benchCleanup");}
                benchStop.Dispose();benchStop=null;
                busy=false;metrics=null;
                if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
                Render(true);
            }
            if(failed!=null)ShowFailure(failed,false);
            if(message!="")Tell(T("benchName"),message);
        }
    }
}
