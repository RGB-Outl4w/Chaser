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
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr handle);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr handle,int command);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr handle);

        async Task Scan(bool first,bool retain=false,bool verify=false)
        {
            if(busy || scanning)return;
            scanning=true;statusOverride="";Status();
            try
            {
                problem="";space=null;
                await Task.Run(()=>{
                    Package.Runtime();
                    hw=Hardware.Discover("");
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
                    string reason=hw.Problem(Gpu,draft);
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
            foreach(string name in new[]{"ChaserHost","chaser","chaser-portable","vodka"})
            foreach(var p in Process.GetProcessesByName(name))
            using(p)if(p.Id!=me && !p.HasExited){Tell(T("attention"),T("alreadyPlaying"));return false;}
            return true;
        }

        void RecoverBindingFile()
        {
            try
            {
                var old=Bag.Read(store.Pending);
                if(old.Get("Profile")==store.ProfileId && old.Get("Layout")==store.Saved.Get("Layout"))
                {
                    store.ReadBindings();
                    draft=store.Saved.Copy();
                }
            }
            catch(Exception e) {failure=Error(e);}
        }
        void RequestClose()
        {
            if(game==null || game.HasExited || modal)return;
            if(Confirm(T("closeGame"),T("closeExplain"),T("closeGame")) && !game.HasExited)
            {
                game.Refresh();
                if(!game.CloseMainWindow())Tell(T("attention"),T("altF4"));
            }
        }
        void ReturnGame()
        {
            if(game==null || game.HasExited)return;
            game.Refresh();
            if(game.MainWindowHandle!=IntPtr.Zero)
            {
                if(IsIconic(game.MainWindowHandle))ShowWindow(game.MainWindowHandle,9);
                SetForegroundWindow(game.MainWindowHandle);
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
                    game.PeakWorkingSet64/Space.MiB);
                if(!minimized && metrics.LastFrame>0 && store.Global.Get("Minimize","1")=="1")
                {
                    minimized=true;WindowState=WindowState.Minimized;
                }
                if(++pulses%10==0)
                {
                    long free=Space.Available(store.DataRoot,out _);
                    if(free<2*Space.GiB)
                    {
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
        string HardwareNotice(Bag prepared)
        {
            if(Gpu.MeshShaders==false)return T("meshWarning");
            if(!Gpu.Name.Contains("RTX 5060") || Gpu.Uma!=0 || Profiles.Classify(prepared)=="Custom")
                return T("customExplain");
            return "";
        }
        async Task Launch(bool withMods=false)
        {
            if(building!=null){building.Cancel();return;}
            if(playing){ReturnGame();return;}
            if(busy || scanning || modal)return;
            statusOverride="";
            if((problem=="badGame" || problem=="badShaders" || problem=="missingSidecar" || problem=="bindFailed" ||
                problem=="badRuntime" || problem=="staleRuntime" || problem=="diskLow") && page!="Settings")
            {Navigate("Settings");return;}
            if(page=="Settings" && space?.Blocked!=true)
            {
                if(problem=="badGame"){ChooseGame();return;}
                if(NeedsShaders){PrepareAutomatically();return;}
            }
            if(!NoOtherGame())return;
            if(Dirty && !Confirm(T("savePlay"),Changes(store.Saved,draft),T("savePlay")))return;
            busy=true;Status();
            ModSelection selection=null;
            string time=DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff",System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                var prepared=draft.Copy();
                await Task.Run(()=>{
                    Profiles.Validate(prepared);
                    Package.Runtime();
                    Package.Inputs(store);
                    hw=Hardware.Discover("");
                    string reason=hw.Problem(Gpu,prepared);
                    if(reason!="")throw new InvalidDataException(reason);
                    space=Space.Check(store,prepared);
                    if(space.Blocked)throw new InvalidDataException("diskLow");
                });
                problem="";
                if(space.Warn && !Confirm(T("lowSpace"),T("warnPlan",space.Volume,Space.Size(space.Free),Space.Size(space.Target),
                    space.SettingsVolume,Space.Size(space.SettingsFree)),T("continue")))return;
                if((hw.AvailableRam<18500*Space.MiB || hw.Commit<29*Space.GiB)
                    && !Confirm(T("lowRam"),T("ramWarning",Space.Size(hw.AvailableRam),Space.Size(hw.Commit)),T("continue")))return;
                if(Hardware.Estimate(Gpu,prepared)>Hardware.BudgetMiB(Gpu,prepared) && Hardware.BudgetMiB(Gpu,prepared)>0 &&
                    !Confirm(T("fit"),T("overBudget"),T("continue")))return;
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
                bool approved=false;
                if(Generation.Requested(prepared))
                {
                    string reason=Generation.Reason(Gpu,prepared);
                    var missing=reason=="" ? await Task.Run(()=>MissingComponent(prepared)) : null;
                    approved=reason=="" && missing==null;
                    string notice=approved ? T("fgWarning") : (reason!="" ? T(reason) : T("fgNeed",missing.Version))+"\n\n"+T("fgMissing");
                    if(approved && prepared["Generation"]=="opti")notice+="\n\n"+T("fgThirdParty");
                    if(approved && Generation.Xe(Generation.Id(prepared)))notice+="\n\n"+T("fgXeLL");
                    if(!Confirm(Metric("Generation",prepared["Generation"]),notice,T(approved?"continue":"fgNative")))return;
                }
                if(!NoOtherGame())return;
                if(withMods)
                {
                    try{selection=await Task.Run(()=>new ModSelection(store.User));}
                    catch(Exception){Tell(T("Mods"),T("modsInvalid"));return;}
                    if(!Confirm(T("modsPlay"),T("modsTrust")+"\n\n"+selection.Summary,T("modsRun")))return;
                }
                if(Dirty)store.Save(prepared);
                undo=null;
                await Task.Run(()=>{
                    Space.CheckWrites(store);
                    store.WriteBindings();
                    Runtime.Check(store,Gpu);
                    // Probe and user dialogs can take time. Recheck the actual volumes.
                    space=Space.Check(store,prepared);
                    if(space.Blocked)throw new InvalidDataException("diskLow");
                });
                metrics=new Session();
                var plan=await Task.Run(()=>Runtime.Plan(store,Gpu,metrics,true,approved));
                if(selection!=null){selection.Apply(plan);metrics.Mods=true;}
                ConfigureCheck(plan);
                new Bag {["Profile"]=store.ProfileId,["Layout"]=prepared["Layout"]}.Save(store.Pending);
                game=Runtime.Start(plan,metrics);
                playing=true;failure="";minimized=false;diskAlert=false;pulses=0;Status();
                var child=game;
                await Task.Run(()=>child.WaitForExit());
                playing=false;
                var row=metrics.Finish(child.ExitCode,prepared,Gpu.Id,Gpu,nvState);
                failure=metrics.FirstFailure;
                child.Dispose();game=null;
                if(store.Global.Get("History","1")=="1")row.Save(Path.Combine(store.Metrics,time+".ini"));
                store.ReadBindings();draft=store.Saved.Copy();
                if(row.On("Clean"))
                {
                    if(Session.Confirmed(row))store.RecordGood();
                    else if(row.On("Unverified") || row.On("Fallback") || row.On("ModeUnknown") || row.On("Incomplete"))
                        statusOverride=T(row.On("Unverified")?"notEvaluated":row.On("Fallback")?"fallbackStatus":"modePending");
                    try { if(!withMods)await Task.Run(()=>Runtime.Learn(store,metrics)); }
                    catch(Exception) {statusOverride=T("historyWarning");}
                }
                File.Delete(store.Pending);
                space=await Task.Run(()=>Space.Check(store,draft));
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
                if(File.Exists(store.Pending))failure="interrupted";
                Navigate("Settings");
                Tell(T("attention"),T(problem)+(problem=="diskLow" && space!=null ?
                    "\n\n"+T("needSpace",space.Volume,Space.Size(space.Free),Space.Size(space.Hard)):""));
            }
            finally
            {
                selection?.Dispose();
                playing=false;busy=false;
                if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
                Render(true);
            }
        }
    }
}
