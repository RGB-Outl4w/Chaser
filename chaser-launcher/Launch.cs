using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace Chaser
{
    internal sealed partial class Shell
    {
        Process game;
        Session metrics;
        bool minimized;
        int pulses;
        Stopwatch closeRequested;
        bool ClosingGame
        {
            get
            {
                if(!playing || benchStop!=null)return false;
                if(closeRequested!=null && closeRequested.Elapsed < TimeSpan.FromSeconds(15))return true;
                if(metrics!=null)lock(metrics) return metrics.Suspended;
                return false;
            }
        }
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr handle);

        // Unlike installation failures, a capability error belongs to one
        // draft and must be recalculated after changing the active profile.
        string hardwareProblem="";
        async Task Scan(bool first,bool retain=false,bool verify=false)
        {
            if(busy || scanning)return;
            scanning=true;statusOverride="";Status();
            try
            {
                problem=hardwareProblem="";space=null;
                await Task.Run(()=>{
                    Package.Runtime();
                    hw=Hardware.Discover(store.Install.Get("Display"));
                    nvState=Gpu?.Vendor==0x10de?NvidiaProfile.State():"nvUnknown";
                    if(first)
                    {
                        if(store.Install.Get("Shaders")=="")store.Install["Shaders"]=Package.FindPack();
                        if(store.Install.Get("Game")=="")store.Install["Game"]=Package.FindGame(store.Install.Get("Shaders"));
                        store.SaveInstall();
                    }
                    space=Space.Check(store,draft);
                    Package.Inputs(store);
                    if(space.Blocked)throw new InvalidDataException("diskLow");
                    string reason=hardwareProblem=hw.Problem(Gpu,Universal.Resolve(draft,Gpu));
                    if(reason!="")throw new InvalidDataException(reason);
                    if(first || verify) Runtime.Check(store,Gpu);
                });
            }
            catch(Exception e){problem=Error(e);}
            finally {scanning=false;Render(retain);}
        }

        bool NoOtherGame()
        {
            int me=Process.GetCurrentProcess().Id;
            foreach(string name in new[]{"ChaserHost",Package.DiagnosticName,"chaser","chaser-portable","vodka"})
            foreach(var p in Process.GetProcessesByName(name))
            using(p)if(p.Id!=me && !p.HasExited){Tell(T("attention"),T("alreadyPlaying"));return false;}
            return true;
        }

        internal static bool RtssRunning()
        {
            // An installed copy, a registry entry or another overlay is not
            // evidence that RTSS is currently running.
            try
            {
                var processes=Process.GetProcessesByName("RTSS");
                try {return processes.Any(p=>!p.HasExited);}
                finally {foreach(var process in processes)process.Dispose();}
            }
            catch(Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException)
            {return false;}
        }
        void RecoverBindingFile()
        {
            try
            {
                var old=Bag.Read(store.Pending);
                if(old.Get("Profile")==store.ProfileId && old.Get("Layout")==store.Saved.Get("Layout"))
                {
                    if(store.ReadBindings())statusOverride=T("bindingRecovery");
                    draft=store.Saved.Copy();
                }
            }
            catch(Exception e) {failure=Error(e);}
        }
        void RequestClose()
        {
            var child=game;
            if(child==null || !playing || modal || ClosingGame || benchStop!=null)return;
            try
            {
                if(child.HasExited || !Confirm(T("closeGame"),T("closeExplain"),T("closeGame")))return;
                // The session may finish inside ShowDialog's nested dispatcher.
                if(child!=game || !playing || ClosingGame || child.HasExited)return;
                child.Refresh();
                if(!child.CloseMainWindow())
                {
                    if(!child.HasExited)Tell(T("attention"),T("altF4"));
                    return;
                }
                closeRequested=Stopwatch.StartNew();
                Status();
            }
            catch(Exception e) when (e is Win32Exception || e is InvalidOperationException)
            {
                if(child==game && playing)Tell(T("attention"),T("altF4"));
            }
        }
        void Pulse()
        {
            if(!playing || game==null || metrics==null)return;
            try
            {
                if(game.HasExited)return;
                game.Refresh();hw.Memory();
                metrics.Sample((int)(game.PrivateMemorySize64/Space.MiB),hw.AvailableRam,hw.Commit,
                    game.PeakWorkingSet64/Space.MiB,metrics.Timings==null?-1:game.WorkingSet64/Space.MiB);
                if(benchStop!=null)BenchmarkTick();
                if(!minimized && closeRequested==null && !modal && metrics.LastFrame>0 && store.Global.Get("Minimize","1")=="1")
                {
                    minimized=true;WindowState=WindowState.Minimized;
                }
                if(++pulses%10==0)
                {
                    long free=Space.Available(store.DataRoot,out _);
                    if(free<2*Space.GiB)
                    {
                        if(benchStop!=null){benchStop.Cancel();return;}
                        lock(metrics)metrics.Notify("diskLow",metrics.Clock.ElapsedMilliseconds/1000);
                        if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
                        if(!modal && !diskAlert)
                        {
                            diskAlert=true;Tell(T("diskLow"),T("diskDuring",Space.Size(free)));
                        }
                    }
                }
                Status();
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || ex is IOException || ex is InvalidDataException) {}
        }
        bool diskAlert;
        partial void ConfigureCheck(ProcessStartInfo plan);
        bool ConfirmMemory(Gpu gpu,Bag profile,bool benchmark=false)=>
            hw.ConfirmMemory(gpu,profile,benchmark,key=>Confirm(T(key),key=="lowRam"?
                T("ramWarning",Space.Size(hw.AvailableRam),Space.Size(hw.Commit)):T("overBudget"),T("continue")));
        string HardwareNotice(Bag prepared)
        {
            if(Gpu==null)return T("noDevice");
            if(Gpu.MeshShaders==false)return T("meshWarning");
            if(PortWatch.Active(prepared) || Universal.Effective(prepared,Gpu))return "";
            if(!Gpu.Name.Contains("RTX 5060") || Gpu.Uma!=0 || Profiles.Classify(prepared)=="Custom")
                return T("customExplain");
            return "";
        }
        async Task Launch(bool withMods=false,bool diagnostic=false,bool native=false)
        {
#if NATIVE_VIEW
            string nativeSession=null;
            if(native && (diagnostic || withMods || benchStop!=null || playing || building!=null))return;
#else
            if(native)return;
#endif
            if(diagnostic && (withMods || benchStop!=null || building!=null || playing))return;
            if(benchStop!=null){benchStop.Cancel();Status();return;}
            if(building!=null){building.Cancel();return;}
            if(playing){RequestClose();return;}
            if(busy || scanning || modal)return;
            statusOverride="";
            if((problem=="badGame" || problem=="badShaders" || problem=="missingSidecar" || problem=="bindFailed" ||
                problem=="badRuntime" || problem=="staleRuntime" || problem=="diskLow") && page!="Settings")
            {Navigate("Settings");return;}
            if(page=="Settings" && space?.Blocked!=true)
            {
                if(problem=="badGame"){ChooseGame();return;}
                if(NeedsShaders){FindShaders();return;}
            }
            if(!NoOtherGame())return;
#if NATIVE_VIEW
            if(native)
            {
                if(!NativeView.Supports(Gpu) || draft.Get("Ray")!="hardware" ||
                    draft.Get("Generation")!="3x" || draft.Get("Upscaler")!="dlss")
                {Tell(T("nativeButton"),T("nativeBlocked"));return;}
                if(!Confirm(T("nativeButton"),T("nativeConsent"),T("nativeButton")))return;
            }
#endif
            if(diagnostic)
            {
                if(store.Global.Get("History","1")!="1" || draft.Get("Generation")=="opti")
                {Tell(T("diagnosticPlay"),T("diagnosticHistory"));return;}
                if(!Confirm(T("diagnosticPlay"),T("diagnosticConsent"),T("diagnosticPlay")))return;
            }
            if(Dirty && !Confirm(T("savePlay"),Changes(store.Saved,draft),T("savePlay")))return;
            busy=true;Status();
            ModSelection selection=null;
            var state=Attempts.Result.Cancelled;
            string incident="";
            string time=DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff",System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                var prepared=draft.Copy();
                await Task.Run(()=>{
                    Profiles.Validate(prepared);
                    Package.Runtime();
                    Package.Inputs(store);
                    hw=Hardware.Discover(store.Install.Get("Display"));
                    prepared=Universal.Resolve(prepared,Gpu);
                    string reason=hardwareProblem=hw.Problem(Gpu,prepared);
                    if(reason!="")throw new InvalidDataException(reason);
                    space=Space.Check(store,prepared);
                    if(space.Blocked)throw new InvalidDataException("diskLow");
                });
                problem="";
                if(!prepared.Same(draft) && !Confirm(T("adapter"),Changes(draft,prepared),T("continue")))return;
                ResolvePresets();
                if(space.Warn && !Confirm(T("lowSpace"),T("warnPlan",space.Volume,Space.Size(space.Free),Space.Size(space.Target),
                    space.SettingsVolume,Space.Size(space.SettingsFree)),T("continue")))return;
                if(!ConfirmMemory(Gpu,prepared))return;
                string hardwareNotice=HardwareNotice(prepared);
                if(hardwareNotice!="" && !Confirm(T("customHardware"),hardwareNotice,T("continue")))return;
                if(failure!="" && !Confirm(T("recovery"),T(failure)+"\n\n"+T("tryAgainHint"),T("retry")))return;
                if(withMods && prepared["Generation"]=="opti"){Tell(T("Mods"),T("modsOpti"));return;}
                string extraReason=Generation.ExtraReason(Gpu,prepared);
                if(extraReason!=""){Navigate("Advanced");Tell(T("extraSetup"),T(extraReason));return;}
                var extra=await Task.Run(()=>Generation.Extra(prepared).FirstOrDefault(c=>!c.Verified(store.User)));
                if(extra!=null){Navigate("Advanced");Tell(T("extraSetup"),T("fgNeed",extra.Version)+"\n"+T("extraMissing"));return;}
                if(prepared["Upscaler"]=="fsr" && !await Task.Run(()=>Generation.Amd.Verified(store.User)))
                {
                    Navigate("Advanced");Tell(T("value.fsr"),T("fsrMissing"));return;
                }
                if(!CheckTester(prepared))return;
                bool approved=false;
                if(Generation.Requested(prepared))
                {
                    string reason=Generation.Reason(Gpu,prepared);
                    var missing=reason=="" ? await Task.Run(()=>MissingComponent(prepared)) : null;
                    approved=reason=="" && missing==null;
                    string notice=approved ? T("fgWarning") : (reason!="" ? T(reason) : T("fgNeed",missing.Version))+"\n\n"+T("fgMissing");
                    if(approved && Generation.Dlss(prepared) && RtssRunning())notice+="\n\n"+T("rtssWarning");
                    if(approved && prepared["Generation"]=="opti")notice+="\n\n"+T("fgThirdParty");
                    if(approved && Generation.Xe(Generation.Id(prepared)))notice+="\n\n"+T("fgXeLL");
                    if(!Confirm(Metric("Generation",prepared["Generation"]),notice,T(approved?"continue":"fgNative")))return;
                }
                if(!NoOtherGame())return;
                if(withMods)
                {
                    try{selection=await Task.Run(()=>new ModSelection(store.User));}
                    catch(Exception ex){state=Attempts.Result.Failed;incident=Error(ex);ModError(ex);return;}
                    var backup=new System.Windows.Controls.CheckBox{Content=T("modBackup"),Foreground=Design.Paint(Design.Ink)};
                    if(!Dialog(T("modsPlay"),T("modsTrust")+"\n\n"+selection.Summary,T("modsRun"),backup))return;
                    if(backup.IsChecked==true)
                    {
                        var root=store.DataRoot;var backups=Path.Combine(store.User,"Backups");
                        await Task.Run(()=>Saves.Backup(root,backups));
                    }
                }
                if(Dirty)CommitChoice(prepared);
                undo=null;
                bool repairedBindings=false;
                await Task.Run(()=>{
                    Space.CheckWrites(store);
                    repairedBindings=store.WriteBindings();
                    if(diagnostic || native)Runtime.DiagnosticCheck(store,Gpu);else Runtime.Check(store,Gpu);
                    // Probe and user dialogs can take time. Recheck the actual volumes.
                    space=Space.Check(store,prepared);
                    if(space.Blocked)throw new InvalidDataException("diskLow");
                });
                metrics=new Session();
                var plan=await Task.Run(()=>Runtime.Plan(store,Gpu,metrics,true,approved));
                if(selection!=null){selection.Apply(plan);metrics.Mods=true;}
                metrics.EnableTimings(store.Global,prepared,plan);
                string witness=null;
                if(diagnostic)
                {
                    if(!await Task.Run(()=>DiagnosticPlay.Ready(store.User,space.Free,Gpu)))
                    {Tell(T("diagnosticPlay"),T("diagnosticBusy"));return;}
                    await Task.Run(()=>Runtime.DiagnosticPlan(plan));
                    witness=await Task.Run(()=>DiagnosticPlay.Reserve(store.User,store.Metrics,time));
                }
                metrics.EnableDiscovery(store.Global,prepared,plan,witness);
                if(diagnostic && metrics.Discovery==null)
                {Tell(T("diagnosticPlay"),T("diagnosticFull"));return;}
#if NATIVE_VIEW
                if(native)
                {
                    if(!await Task.Run(()=>DiagnosticPlay.Ready(store.User,space.Free,Gpu)))
                    {Tell(T("nativeButton"),T("diagnosticBusy"));return;}
                    await Task.Run(()=>Runtime.DiagnosticPlan(plan));
                    nativeSession=await Task.Run(()=>NativeView.Arm(plan,store.User,Gpu));
                }
#endif
                if(PortWatch.Active(prepared))
                {
                    hw.Screen(store.Install.Get("Display"));
                    if(!hw.TestDisplay)throw new InvalidDataException("pwDisplay");
                }
                ConfigureCheck(plan);
                new Bag {["Profile"]=store.ProfileId,["Layout"]=prepared["Layout"]}.Save(store.Pending);
                game=Runtime.Start(plan,metrics);
                closeRequested=null;playing=true;failure="";minimized=false;diskAlert=false;pulses=0;Status();
                var child=game;
                await Task.Run(()=>child.WaitForExit());
                playing=false;
                var row=metrics.Finish(child.ExitCode,prepared,Gpu.Id,Gpu,(diagnostic || native)?"nvActive":nvState);
#if NATIVE_VIEW
                if(native)
                {
                    row["Renderer"]="legacy+native-view";
                    bool recorded=NativeView.Recorded(nativeSession);
                    row["NativeView"]=recorded?"1":"0";
                    if(child.ExitCode==0)Tell(T("nativeButton"),recorded?T("nativeSaved",nativeSession):T("nativeEmpty"));
                }
#endif
                try { if(row.Number("Frames")>0)AddPlayed(Math.Max(0,row.Number("Duration")-Math.Max(0,row.Number("StartMs")))); }
                catch(Exception){statusOverride=T("timeWarning");}
                failure=metrics.FirstFailure;
                state=failure==""?Attempts.Result.Succeeded:Attempts.Result.Failed;
                incident=failure;
                child.Dispose();game=null;
                var timings=metrics.TakeTimings();
                if(store.Global.Get("History","1")=="1")
                {
                    row.Save(Path.Combine(store.Metrics,time+".ini"));
                    if(metrics.Discovery!=null && !await Task.Run(()=>DiagnosticPlay.Save(metrics.Discovery,store.Metrics,time,plan.FileName)))
                        statusOverride=T("discoveryWarning");
                    if(timings!=null && !await Task.Run(()=>timings.Save(store.Metrics,time)))
                        statusOverride=T("timingsWarning");
                }
                repairedBindings|=store.ReadBindings();draft=store.Saved.Copy();
                if(row.On("Clean"))
                {
                    // A sampled session must not replace a known-good normal
                    // profile or teach the pipeline warm-up policy new waits.
                    if(!native && !diagnostic && !PortWatch.Active(prepared) && Session.Confirmed(row))store.RecordGood();
                    else if(row.On("Unverified") || row.On("Fallback") || row.On("ModeUnknown") || row.On("Incomplete"))
                        statusOverride=T(row.On("Unverified")?"notEvaluated":row.On("Fallback")?"fallbackStatus":"modePending");
                    try { if(!native && !withMods && !diagnostic)await Task.Run(()=>Runtime.Learn(store,metrics)); }
                    catch(Exception) {statusOverride=T("historyWarning");}
                }
                if(repairedBindings)statusOverride=T("bindingRecovery");
                File.Delete(store.Pending);
                space=await Task.Run(()=>Space.Check(store,draft));
                if(PortWatch.Active(prepared) && row.On("Clean"))
                {
                    if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
                    Tell("PortWatch",TestDimensions(prepared,row));
                }
                if(failure!="")
                {
                    if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
                    Navigate("Settings");
                    ShowFailure(row,true);
                }
            }
            catch(Exception ex)
            {
                problem=Error(ex);
                state=Attempts.Result.Failed;
                if(incident=="")incident=problem;
                if(File.Exists(store.Pending))failure="interrupted";
                Navigate("Settings");
                Tell(T("attention"),T(problem)+(problem=="diskLow" && space!=null ?
                    "\n\n"+T("needSpace",space.Volume,Space.Size(space.Free),Space.Size(space.Hard)):""));
            }
            finally
            {
                Remember(Attempts.Operation.Play,state,incident);
                selection?.Dispose();
                closeRequested=null;playing=false;busy=false;
                if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
                Render(true);
            }
        }
    }
}
