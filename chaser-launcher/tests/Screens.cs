using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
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
        static void Ui(Hardware h)
        {
            var s=Fresh(Path.Combine(Output,"UI "+Files.Id()));
            var w=new Shell(s,new Locale("en"));
            w.VerifyScreens(h);
            w.Close();
        }
    }

    internal sealed partial class Shell
    {
        static IEnumerable<T> Descendants<T>(DependencyObject root) where T:DependencyObject
        {
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            {
                var kid=VisualTreeHelper.GetChild(root,i);
                if(kid is T matched)yield return matched;
                foreach(var child in Descendants<T>(kid))yield return child;
            }
        }
        void Pump()
        {
            UpdateLayout();
            Dispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(()=>{}));
            UpdateLayout();
        }
        void Shot(string file, FrameworkElement element=null)
        {
            Pump();
            if(element==null)element=(FrameworkElement)Content;
            var bmp=new RenderTargetBitmap((int)element.ActualWidth,(int)element.ActualHeight,96,96,PixelFormats.Pbgra32);
            bmp.Render(element);
            var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bmp));
            using(var f=File.Create(System.IO.Path.Combine(Checks.Output,file+".png")))enc.Save(f);
        }
        internal void VerifyRecoveryActions()
        {
            loaded=true;
            WindowStartupLocation=WindowStartupLocation.Manual;Left=-6000;Top=-5000;
            ShowInTaskbar=false;ShowActivated=false;Show();Pump();
            foreach(string code in new[]{"en","ru"})
            {
                lang.Load(code);BuildShell();
                foreach(bool missing in new[]{true,false})
                {
                    problem=missing?"badShaders":"";
                    Navigate("Settings");Pump();
                    bool Visible(string key)=>T(key)!=key && Descendants<Button>(pane).Any(b=>
                        b.IsVisible && b.IsEnabled && b.ActualWidth>0 && AutomationProperties.GetName(b)==T(key));
                    Checks.Check(Visible("buildPack") && Visible("prepareAuto")==missing &&
                        Visible("backupPack")!=missing,code+" offline actions, missing="+missing);
                }
            }
        }
        internal void VerifyScreens(Hardware h)
        {
            loaded=true;hw=h;Package.Inputs(store);space=Space.Check(store,draft);
            problem=hw.Problem(Gpu,draft);
            WindowStartupLocation=WindowStartupLocation.Manual;Left=-6000;Top=-5000;
            ShowInTaskbar=false; ShowActivated=false;
            Show();Pump();
            foreach(string code in new[]{"en","ru"})
            {
                lang.Load(code);BuildShell();
                var previousMesh=Gpu.MeshShaders;
                Gpu.MeshShaders=false;
                Checks.Check(RenderInfo().Contains(T("no")) && HardwareNotice(draft)==T("meshWarning") &&
                    T("meshWarning")!="meshWarning",code+" missing mesh support replaces the generic warning");
                Gpu.MeshShaders=true;
                Checks.Check(!RenderInfo().Contains("{3}") && HardwareNotice(draft)!=T("meshWarning"),
                    code+" supported hardware keeps the usual prompt");
                Gpu.MeshShaders=previousMesh;
                var row=new Bag { ["ReflexMode"]="4", ["HdrMode"]="2", ["Fallback"]="1", ["WarmMs"]="3840",
                    ["ObserverFrames"]="120", ["ObserverMeanNs"]="4521", ["Observer"]="1" };
                string diagnostic=Details(row);
                Checks.Check(diagnostic.Contains(T("reflexState4")) && diagnostic.Contains(T("hdrState2")) &&
                    diagnostic.Contains("3840") && diagnostic.Contains(T("fallbackHelp")) && diagnostic.Contains("120") &&
                    !diagnostic.Contains("{0}") && !diagnostic.Contains("reflexState") && ModeReport(new Bag())=="",
                    code+" measured mode and fallback details, legacy rows");
                row["Incomplete"]="1";
                Checks.Check(ModeReport(row).Contains(T("observerMissing")) && !ModeReport(row).Contains("120"),
                    code+" hides incomplete sample cost");
                var assist=new Bag { ["ReflexMode"]="1", ["Assist"]="1", ["AssistCode"]="4",
                    ["AssistResult"]="1", ["AssistWorkerUs"]="15000" };
                Checks.Check(ModeReport(assist).Contains(T("assistNoRequest")) &&
                    ModeReport(assist).Contains("15"),code+" worker duration without a draw");
                assist["AssistDemand"]="1";
                Checks.Check(ModeReport(assist).Contains(T("assistRequest1")),code+" ready at first draw");
                assist["AssistResult"]="2";
                Checks.Check(ModeReport(assist).Contains(T("assistResult2")) &&
                    !ModeReport(assist).Contains(T("assistRequest1")),code+" released warmup cannot earn a hit");
                var sound=new Bag { ["ReflexMode"]="1", ["VectorReverb"]="1", ["Queries"]="1", ["QueryServed"]="1" };
                for(int state=1;state<=3;state++)
                {
                    sound["ReverbMode"]=state.ToString();
                    string displayed=ModeReport(sound);
                    Checks.Check(displayed.Contains(T("queryServed")) && displayed.Contains(T("reverbState"+state))
                        && !displayed.Contains("reverbState"),code+" reverb processing and query activity "+state);
                }
                foreach(int width in new[]{1160,860,1490})
                {
                    Width=width;Height=width==860?540:width==1490?880:728;Pump();
                    foreach (string key in pages)
                    {
                        var tab=nav[key];
                        tab.Focus();tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Pump();
                        if(tab.FocusVisualStyle==null || !(tab.Template.FindName("focus",tab) is Border focus) ||
                            focus.BorderBrush!=null)
                            throw new Exception("Sidebar click focus outline "+key);
                        if(key!=page || pane.ActualWidth<720 || pane.ActualHeight<400 || !play.IsEnabled)
                            throw new Exception($"page {key} {pane.ActualWidth} {pane.ActualHeight} {problem}");
                        if(key=="Presets")
                        {
                            var more=Descendants<ComboBox>(pane).Single(x=>x.Text==T("morePresets"));
                            Checks.Check(more.Items.Count>3 && more.TranslatePoint(new Point(more.ActualWidth,more.ActualHeight),pane).X<=pane.ActualWidth,
                                code+" visible additional presets "+width);
                        }
                        if(status.ActualWidth<550 || status.ActualHeight>47 || Grid.GetColumn(status)!=1 || status.Text!=T("ready"))
                            throw new Exception("Unreadable status "+status.Text);
                        if(width==1160 || width==860 && code=="ru" && key=="Presets")
                            Shot(code+"-"+key+"-"+width);
                        foreach(var text in Descendants<TextBlock>(view))
                        {
                            if(!text.IsVisible || text.ActualWidth==0 || string.IsNullOrEmpty(text.Text)) continue;
                            if(text.Text.StartsWith("option.") || text.Text.StartsWith("hint.") || text.Text.StartsWith("context.") || text.Text.StartsWith("key."))
                                throw new Exception("missing translation "+text.Text);
                        }
                    }
                    Checks.Check(true,code+" "+width+" all tabs via clicks");
                    Navigate("Presets");Pump();
                    var originalCard=draft.Copy();
                    var currentCard=Profiles.CardTier(draft,Gpu);
                    if(currentCard!="Custom")ApplyPreset(currentCard);
                    Checks.Check(page=="Presets" && draft.Same(originalCard) &&
                        !Descendants<Button>(pane).Any(b=>AutomationProperties.GetName(b)==T("fgCheck")),
                        code+" native preset stays on home "+width);
                    draft=originalCard.Copy();draft["Scale"]="native";draft["Generation"]="2x";
                    Render(true);Pump();
                    var setupButton=Descendants<Button>(pane).Single(b=>AutomationProperties.GetName(b)==T("fgCheck"));
                    Checks.Check(setupButton.TranslatePoint(new Point(setupButton.ActualWidth,0),pane).X<=pane.ActualWidth &&
                        Descendants<TextBlock>(pane).Any(t=>t.Text.Contains(T("fg.2x"))) &&
                        Descendants<TextBlock>(pane).Any(t=>t.Text.Contains("DLAA M")),
                        code+" visible generation and setup on home "+width);
                    if(width==860)Shot(code+"-generated-home-"+width);
                    draft=originalCard;Render(true);Pump();
                    if(width<=1160)
                    {
                        Navigate("Advanced");Pump();
                        FindField(pane,T("jumpTo")).SelectedIndex=5;Pump();
                        Checks.Check(((ScrollViewer)pane.Content).VerticalOffset>0 && FindField(pane,T("jumpTo")).SelectedIndex==0,
                            code+" jump to experiments "+width);
                        FindField(pane,Label("Generation")).SelectedIndex=4;Pump();
                        Checks.Check(draft["Generation"]=="opti" && Descendants<Button>(pane).Any(b=>AutomationProperties.GetName(b)==T("fgCheck")),
                            code+" only show setup for the selected method");
                        Shot(code+"-fg-"+width);
                        var crash=new Session{FgAttempt=true,Device=true,RenderId="17",Stage="playing"};
                        crash.Sample(16600,5200*Space.MiB,13000*Space.MiB);
                        crash.Observe(" WARN swap chain: Present did not plainly succeed (said once per result) result=0x887a0005");
                        crash.Observe(" ERROR device removed; device removed: test (0x887A0006)");
                        var report=crash.Finish(unchecked((int)0x887A0005),draft,"17",Gpu,"nvMissing");
                        bool displayed=false;
                        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>{
                            if(dialog==null)return;
                            try
                            {
                                var more=Descendants<Expander>(dialog).Single();
                                more.IsExpanded=true;dialog.UpdateLayout();
                                displayed=Descendants<Button>(dialog).Any(b=>AutomationProperties.GetName(b)==T("copyReport")) &&
                                    RecoveryText(report).Contains("DXGI_ERROR_DEVICE_HUNG") && RecoveryText(report).Contains("Present 0x887A0005") &&
                                    !RecoveryText(report).Contains("{0}");
                                Shot(code+"-crash-"+width,(FrameworkElement)dialog.Content);
                            }
                            finally {dialog.DialogResult=false;}
                        }));
                        ShowFailure(report,true);
                        Checks.Check(displayed && draft["Generation"]=="opti" && !modal,code+" crash detail and cancel "+width);
                        Revert();Pump();
                        FindField(pane,Label("Upscaler")).SelectedIndex=2;Pump();
                        Checks.Check(draft["Upscaler"]=="fsr" && FindField(pane,Label("Scale")).Items.Count==4 &&
                            FindField(pane,Label("Model"))==null,code+" FSR hides DLAA and disables model");
                        Revert();Pump();
                        Checks.Check(!Dirty && !Descendants<Button>(pane).Any(b=>AutomationProperties.GetName(b)==T("fgCheck")),
                            code+" hide optional setup after undo");
                        Change("Scale","native");Pump();
                        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>{
                            if(dialog!=null)dialog.DialogResult=false;
                        }));
                        FindField(pane,Label("Upscaler")).SelectedIndex=2;Pump();
                        Checks.Check(draft["Upscaler"]=="dlss" && draft["Scale"]=="native" &&
                            FindField(pane,Label("Upscaler")).SelectedIndex==0 && !modal,
                            code+" cancel FSR conversion keeps DLAA and restores selection");
                        Revert();Pump();
                        Change("Generation","2x");Pump();
                        Change("FullPrecompile","1");Pump();
                        var selected=draft.Copy();
                        foreach(bool accept in new[]{false,true})
                        {
                            bool offered=false;
                            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>{
                                if(dialog!=null){offered=true;dialog.DialogResult=accept;}
                            }));
                            FindField(pane,Label("Adaptive")).SelectedIndex=2;Pump();
                            Checks.Check(offered && !modal && (accept ?
                                draft.Get("Adaptive")=="assist" && !draft.On("FullPrecompile") && draft.Get("Generation")=="off" :
                                draft.Same(selected) && FindField(pane,Label("Adaptive")).SelectedIndex==0),
                                code+" assist preview "+(accept?"accept":"cancel"));
                        }
                        Revert();Pump();
                        Checks.Check(draft.Same(selected),code+" undo restores generation and full preparation");
                        draft=store.Saved.Copy();undo=null;Render(true);Pump();
                    }
                    foreach(string issue in new[]{"badGame","badShaders"})
                    {
                        problem=issue;Navigate("Settings");Pump();
                        string action=T(issue=="badGame"?"locate":"prepareAuto");
                        var button=Descendants<Button>(pane).First(b=>AutomationProperties.GetName(b)==action);
                        Checks.Check(button.IsEnabled && button.IsVisible && button.ActualWidth>0 &&
                            AutomationProperties.GetName(play)==T(issue=="badGame"?"locate":"prepare"),
                            code+" setup "+issue+" "+width);
                        if(width==860 || width==1160)Shot(code+"-"+issue+"-"+width);
                        if(width==1160 && issue=="badShaders")
                        {
                            string before=Files.Hash(store.SettingsFile);
                            // The local pack check can finish asynchronously before
                            // the consent dialog opens. Raise the click in a real
                            // dispatcher context, then dismiss only the modal owned
                            // by this test window. Never approve a download.
                            var frame=new DispatcherFrame();
                            var timeout=DateTime.UtcNow.AddSeconds(30);
                            var poll=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(20)};
                            bool asked=false,clicked=false;
                            poll.Tick+=(sender,args)=>{
                                if(dialog!=null && dialog.IsVisible)
                                {
                                    asked=dialog.Title==T("prepareAuto");
                                    dialog.DialogResult=false;
                                }
                                if((clicked && !busy && !modal) || DateTime.UtcNow>timeout)frame.Continue=false;
                            };
                            Dispatcher.BeginInvoke(DispatcherPriority.Normal,new Action(()=>{
                                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                clicked=true;
                            }));
                            poll.Start();
                            try{Dispatcher.PushFrame(frame);}
                            finally{poll.Stop();}
                            Pump();
                            Checks.Check(asked && !busy && building==null && Files.Hash(store.SettingsFile)==before,
                                code+" declining setup keeps settings and starts no work");
                        }
                    }
                    problem="";Navigate("Presets");Pump();
                }
            }
            var measured=space;
            foreach(string issue in new[]{"badRuntime","badGame","badShaders","missingSidecar","diskLow"})
            {
                hw=issue=="badRuntime"?null:h;
                space=issue=="badRuntime"?null:issue=="diskLow"?Space.Plan(Space.GiB,Space.GiB,0,0,0,0,8):measured;
                problem=issue;
                Navigate("Presets");Pump();
                play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
                Checks.Check(page=="Settings" && !busy && game==null && status.Text==T(issue) &&
                    !File.Exists(store.Pending),issue+" routes to setup without starting a game");
            }
            hw=h;space=measured;problem="";
            Navigate("Presets");PadAction(0x200);
            Checks.Check(page=="Advanced","right shoulder navigation");
            PadAction(0x100);Checks.Check(page=="Presets","left shoulder navigation");
            var p=draft.Copy();Change("Scale","ultra");Revert();Checks.Check(p.Same(draft),"exact undo");
            group="boat";Navigate("Controls");Pump();
            var scroll=(ScrollViewer)pane.Content;scroll.ScrollToEnd();Pump();Shot("ru-boat");
            Checks.Check(Descendants<Button>(pane).Any(b=>b.Content as string=="W"),"boat key");
            var down=FindField(pane,T("context"));
            DispatchPad(0x1000,down);Pump();
            DispatchPad(2,down);Pump();
            Checks.Check(down.IsDropDownOpen && group=="boat","pad browsing does not apply a change");
            DispatchPad(0x2000,down);Pump();
            Checks.Check(!down.IsDropDownOpen && group=="boat","pad cancels selection");
            DispatchPad(0x1000,down);Pump();DispatchPad(2,down);DispatchPad(0x1000,down);Pump();
            Checks.Check(group=="air","pad confirm changes remapping context");
            var escape=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(this),0,Key.Escape)
                {RoutedEvent=Keyboard.PreviewKeyDownEvent};
            RaiseEvent(escape);Pump();
            Checks.Check(escape.Handled && page=="Presets","keyboard Escape returns to presets");
            var language=FindField(view,T("language"));
            language.SelectedIndex=0;Pump();
            Checks.Check(lang.Code=="en" && title.Text=="Presets" && store.Global.Get("Language")=="en","language picker persists and rebuilds");
            Navigate("Advanced");Pump();
            FindField(pane,Label("Generation")).SelectedIndex=1;Pump();
            Checks.Check(Dirty && draft.Get("Generation")=="2x","experimental 2x selection");
            Revert();Pump();
            Checks.Check(!Dirty && draft.Get("Generation")=="off","native by default");
            FindField(pane,Label("Warp")).SelectedIndex=1;Pump();
            FindField(pane,Label("WarpReach")).SelectedIndex=3;Pump();
            FindField(pane,Label("Reconstruct")).SelectedIndex=1;Pump();
            Checks.Check(draft.On("Warp") && draft["WarpReach"]=="2.5" && draft.On("Reconstruct") &&
                Descendants<Button>(pane).Any(b=>AutomationProperties.GetName(b)==T("fgCheck")),"visible Frame Warp reach and setup");
            Revert();Pump();
            Checks.Check(draft.On("Warp") && !draft.On("Reconstruct"),"undo only last experiment");
            ResetDraft();Pump();
            Navigate("Mods");Pump();
            var lib=new ModLibrary(store.User);
            System.IO.Directory.CreateDirectory(lib.Root);
            string testPath=lib.FileFor("Example.asi",true);
            Checks.TestPlugin(testPath,1);
            Render();Pump();
            Shot("en-Mods-active");
            var toggle=Descendants<Button>(pane).Single(b=>AutomationProperties.GetName(b)==T("modsDisable"));
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Pump();
            Checks.Check(lib.Entries(false).Single()=="Example.asi" &&
                !Descendants<Button>(pane).Single(b=>AutomationProperties.GetName(b)==T("modsPlay")).IsEnabled,"disable last mod disables modded play");
            lib.Remove("Example.asi",false);
            Render();Pump();
            Checks.Check(Descendants<Button>(pane).Any(b=>AutomationProperties.GetName(b)==T("modsRestore")),"restore button after removal");
            Navigate("Advanced");Pump();
            FindField(pane,Label("FullPrecompile")).SelectedIndex=1;Pump();
            Checks.Check(Dirty && draft.On("FullPrecompile"),"enable full preparation in Advanced");
            Revert();Pump();
            Checks.Check(!Dirty && !draft.On("FullPrecompile"),"undo full preparation");
            FindField(pane,Label("Adaptive")).SelectedIndex=2;Pump();
            Checks.Check(Dirty && draft.Get("Adaptive")=="assist","explicit pipeline assist");
            Revert();Pump();
            FindField(pane,Label("GpuTrial")).SelectedIndex=2;Pump();
            Checks.Check(Dirty && draft.Get("GpuTrial")=="indirect","explicit draw buffer reuse");
            Revert();Pump();
            FindField(pane,Label("GpuTrial")).SelectedIndex=4;Pump();
            Checks.Check(Dirty && draft.Get("GpuTrial")=="dxcache","early cache maintenance is opt-in");
            Revert();Pump();
            Checks.Check(!Dirty && !Experiments.Active(draft),"experiments reverted");
            var scale=FindField(pane,Label("Upscaler"));
            scale.SelectedIndex=1;Pump();
            Checks.Check(Dirty && FindField(pane,Label("Model"))==null && status.Text==T("changed"),"inapplicable model disabled");
            Revert();Pump();
            Checks.Check(!Dirty && FindField(pane,Label("Model"))!=null && status.Text==T("ready"),"dependencies restored by undo");
            var saved=store.Saved.Copy();
            store.RecordGood();
            new Bag{["Profile"]=store.ProfileId,["Layout"]=saved["Layout"]}.Save(store.Pending);
            store.WriteBindings();var file=Bag.Read(store.Bindings);file["A"]="J";file.Save(store.Bindings);
            RecoverBindingFile();
            Checks.Check(Profiles.Map(draft)["A"]=="J" && Store.LoadProfile(store.LastGood).Same(saved),"interrupted run picks up binding edits and preserves recovery");
            File.Delete(store.Pending);store.Save(saved);ResetDraft();
            Navigate("Presets");
        }
    }
}
