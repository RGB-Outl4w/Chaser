using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using static Chaser.Design;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
[assembly: AssemblyTitle("Chaser")]
[assembly: AssemblyProduct("Chaser")]
[assembly: AssemblyVersion("1.0.6.1")]
[assembly: AssemblyFileVersion("1.0.6.1")]
[assembly: AssemblyInformationalVersion("1.0.6.1")]

namespace Chaser
{
    internal static class Program
    {
        // VODKA 1b58668 / b6eba2c. Apply to this process only. The host
        // still needs normal app-local lookup in Engine.
        [DllImport("kernel32.dll", ExactSpelling=true, SetLastError=true)]
        static extern bool SetDefaultDllDirectories(uint flags);

        internal static void RestrictDllSearch()
        {
            const uint System32Only=0x800;
            if(!SetDefaultDllDirectories(System32Only))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        [STAThread]
        public static int Main(string[] args)
        {
            RestrictDllSearch();
            if(args.Length==1 && args[0]=="--finish-update")return PlayerUpdate.Finish();
            return Run(args);
        }

        // Adapted from VODKA 79b659ef (skuzadev). Only startup waits.
        // On owner death Windows transfers the mutex to the waiting thread.
        internal static bool AcquireStartup(Mutex guard,int timeoutMs)
        {
            try { return guard.WaitOne(timeoutMs); }
            catch(AbandonedMutexException) { return true; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int Run(string[] args)
        {
            string code=CultureInfo.CurrentUICulture.TwoLetterISOLanguageName=="ru" ? "ru":"en";
            var language=new Locale(code);
            try
            {
                using(var guard=new Mutex(false,@"Local\ChaserLauncher-v1"))
                {
                    if(!AcquireStartup(guard,2000)) { MessageBox.Show(language.T("alreadyOpen"),"Chaser");return 2; }
                    try
                    {
                        var app=new Application { Resources=Theme(), ShutdownMode=ShutdownMode.OnMainWindowClose };
                        var store=new Store(Files.Root,code,(saved,good)=>{
                            language.Load(saved);
                            return MessageBox.Show(language.T(good?"repairGood":"repairDefaults"),"Chaser",
                                MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;
                        },()=>MessageBox.Show(language.T("repairState"),"Chaser",
                            MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes,
                            (saved,name)=>{
                                language.Load(saved);
                                return MessageBox.Show(language.T("repairValues",name),"Chaser",
                                    MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;
                            });
                        language.Load(store.Global.Get("Language",code));
                        var w=new Shell(store,language,args.Contains("--play"),args.Contains("--setup"));
                        app.DispatcherUnhandledException+=(s,e)=> {
                            if (e.Exception is IOException || e.Exception is InvalidDataException || e.Exception is UnauthorizedAccessException ||
                                e.Exception is System.ComponentModel.Win32Exception || e.Exception is ArgumentException)
                            { e.Handled=true; w.Explain(e.Exception); }
                        };
                        return app.Run(w);
                    }
                    finally { guard.ReleaseMutex(); }
                }
            }
            catch(Exception e)
            {
                MessageBox.Show(language.T(e is InvalidDataException ? e.Message : "bootFail"),"Chaser",MessageBoxButton.OK,MessageBoxImage.Error);
                return 1;
            }
        }
    }

    internal sealed partial class Shell : Window
    {
        readonly Store store;
        readonly Locale lang;
        readonly BitmapSource art=Art("Valley"), juice=Art("Juice");
        readonly Grid view=Rows(68,-1,0,86,42);
        readonly ContentControl pane=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
        readonly DispatcherTimer tick=new DispatcherTimer(), controller=new DispatcherTimer();
        readonly string[] pages={"Presets","Advanced","Controls","Performance","Mods","Settings"};
        readonly Dictionary<string,Button> nav=new Dictionary<string,Button>();
        readonly bool quick, setup;
        TextBlock title,subtitle,status,stateName,gpuName,cpuName,displayName;
        Border light,progress,track;
        Border dock,landscape;
        ContentControl switcher;
        Grid pageHeader;
        Border compactHeader;
        ComboBox sectionJump;
        StackPanel indexLinks;
        Button diagnosticEntry;
        Button recoveryLink,stopRecording;
        Button play,maximize;
        Bag draft, undo;
        string page="Presets", problem="detecting", failure="", group="general", statusOverride="";
        bool loaded, busy, playing, scanning, modal;
        Hardware hw;
        Space space;
        Gpu Gpu => hw?.Render(store.Install.Get("Adapter","auto"));
        bool Dirty => !draft.Same(store.Saved);
        string T(string key, params object[] values) => lang.T(key,values);
        string Error(Exception e) => e is InvalidDataException && e.Message.Length<50 && e.Message.All(char.IsLetterOrDigit)
            ? e.Message : e is UnauthorizedAccessException ? "writeFail" : e is IOException ? "ioFail" : "operationFailed";
        public void Explain(Exception ex) => Tell(T("attention"),T(Error(ex)));

        static double ViewScale(double width,double height) =>
            Math.Max(0.55,Math.Min(1.55,Math.Min((width-2)/1158,(height-2)/726)));

        public Shell(Store state,Locale locale,bool direct=false,bool config=false)
        {
            store=state;lang=locale;draft=store.Saved.Copy();quick=direct;setup=config;
            Title="Chaser";Icon=juice;Background=Paint(Bg);Foreground=Paint(Ink);
            FontFamily=Design.Typeface;FontSize=15;
            WindowStyle=WindowStyle.None;
            SourceInitialized+=(s,e)=>FitCaptionlessWindow();
            WindowStartupLocation=WindowStartupLocation.CenterScreen;
            var work=SystemParameters.WorkArea;
            Width=Math.Min(1160,work.Width*0.95);Height=Math.Min(728,work.Height*0.94);
            MinWidth=Math.Min(840,work.Width*0.87); MinHeight=Math.Min(530,work.Height*0.85);
            UseLayoutRounding=true; SnapsToDevicePixels=true;
            TextOptions.SetTextFormattingMode(this,TextFormattingMode.Display);
            WindowChrome.SetWindowChrome(this,new WindowChrome {CaptionHeight=0,ResizeBorderThickness=new Thickness(6),
                GlassFrameThickness=new Thickness(0), UseAeroCaptionButtons=false,CornerRadius=new CornerRadius(0)});
            var shell=new Border {Child=view,BorderBrush=Paint(Edge),BorderThickness=new Thickness(1),Background=Paint(Bg)};
            Content=shell;
            shell.SizeChanged+=(s,e)=>ArrangeSections();
            SizeChanged+=(s,e)=> {
                double scale=ViewScale(ActualWidth,ActualHeight);
                view.LayoutTransform=new ScaleTransform(scale,scale);
            };
            StateChanged+=(s,e)=> {
                if(WindowState==WindowState.Maximized)QueueRefit();
                if(maximize!=null)maximize.Content=Icon(WindowState==WindowState.Maximized?"Restore":"Max",21);
            };
            BuildShell();
            PreviewKeyDown+=Shortcuts;
            Closing+=(s,e)=>{
                if(busy)
                {
                    e.Cancel=true;
                    if(benchStop!=null){benchStop.Cancel();return;}
                    if(building!=null)building.Cancel();
                    if(playing)RequestClose();
                    return;
                }
                if(Dirty && !Confirm(T("unsaved"),T("discardExplain"),T("discard")))e.Cancel=true;
            };
            Closed+=(s,e)=>{tick.Stop();controller.Stop();};
            tick.Interval=TimeSpan.FromSeconds(1); tick.Tick+=(s,e)=>{if(building!=null)Status();else Pulse();};
            controller.Interval=TimeSpan.FromMilliseconds(70);controller.Tick+=(s,e)=>PollPad();
            Loaded+=async(s,e)=>{
                if(loaded)return;
                loaded=true;
                tick.Start();controller.Start();
                if (File.Exists(store.Pending)) { failure="interrupted"; RecoverBindingFile(); }
                await Scan(true);
                await CheckProfileOffer();
                if(setup || store.Recovered) Navigate("Settings");
                else if (failure!="") { Navigate("Settings"); Tell(T("recovery"),T(failure)+"\n\n"+T("recoverHint")); }
                else if(problem=="badGame" || NeedsShaders) Navigate("Settings");
                else if((quick || store.Global.On("Direct")) && (Keyboard.Modifiers & ModifierKeys.Shift)==0) await Launch();
            };
        }

        void BuildShell()
        {
            view.Children.Clear();nav.Clear();
            // The wordmark doubles as a drag handle. Leave the tabs, language
            // picker and caption buttons in the normal keyboard sequence.
            var rail=Cols(178,-1,135,132);
            var logo=H(new Image{Source=juice,Width=40,Height=44}.Gap(0,0,7),new TextBlock{
                Text="CHASER",VerticalAlignment=VerticalAlignment.Center,Foreground=Paint(Ink),FontSize=26,
                FontFamily=new FontFamily("Segoe UI Black"), FontStyle=FontStyles.Italic, FontWeight=FontWeights.Black});
            rail.Place(Handle(logo.Gap(18,0)));
            var menu=Cols(0,0,0,0,0,0);
            menu.HorizontalAlignment=HorizontalAlignment.Center;
            int column=0;
            foreach(string name in pages)
            {
                var tab=Act(T(name=="Presets"?"nav.home":name),()=>Navigate(name));
                tab.SetResourceReference(FocusVisualStyleProperty,"SidebarFocus");
                tab.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                tab.VerticalContentAlignment=VerticalAlignment.Stretch;
                tab.Padding=new Thickness(0);tab.BorderThickness=new Thickness(0);
                nav[name]=tab;menu.Place(tab,column++);
            }
            rail.Place(menu,1);
            var langRow=Cols(24,-1);
            langRow.Place(Icon("Globe",18,Muted));
            var picker=Pick(T("language"),new[]{new Item("en","English"),new Item("ru","Русский")},lang.Code,id=>{
                store.Global["Language"]=id;store.SaveGlobal();lang.Load(id);statusOverride="";BuildShell();
                Dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(()=>nav[page].Focus()));
            });
            picker.Background=picker.BorderBrush=Paint(Transparent);
            langRow.Place(picker,1);
            rail.Place(langRow.Gap(0,0,5),2);
            var top=H();
            foreach(string id in new[]{"Min","Max","Close"})
            {
                var b=Act(T(id),()=>{ if(id=="Close")Close();else if(id=="Max")ToggleMax();else WindowState=WindowState.Minimized; });
                b.Content=Icon(id=="Max" && WindowState==WindowState.Maximized?"Restore":id,21);
                b.Width=44;b.Height=38;b.Padding=new Thickness(0);b.BorderThickness=new Thickness(0);
                b.Background=Paint("#00000000");b.ToolTip=T(id);
                if(id=="Max")maximize=b;
                top.Children.Add(b);
            }
            top.VerticalAlignment=VerticalAlignment.Center;
            rail.Place(top,3);
            view.Place(new Border{Child=rail,Background=Paint(Field),BorderThickness=new Thickness(0,0,0,1),BorderBrush=Paint(Edge)});
            pageHeader=Rows(0,-1);
            pageHeader.HorizontalAlignment=HorizontalAlignment.Left;
            pageHeader.Width=246;
            title=Text("",30,Ink,true);title.FontWeight=FontWeights.Bold;
            title.FontFamily=DisplayFace;title.FontStyle=FontStyles.Italic;
            subtitle=Text("",14,Muted,false,true);
            pageHeader.Place(Handle(V(title,subtitle.Gap(0,7)).Gap(24,18,16,19)));
            indexLinks=V();
            pageHeader.Place(Scroll(indexLinks.Gap(16,0,8,16)),0,1);
            view.Place(pageHeader,0,1);
            compactHeader=Handle(null);
            compactHeader.VerticalAlignment=VerticalAlignment.Top;
            compactHeader.Height=60;
            view.Place(compactHeader,0,1);
            if(pane.Parent is Grid previous)previous.Children.Remove(pane);
            landscape=view.Place(Landscape(),0,1);
            view.Place(pane,0,1);
            switcher=view.Place(new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch},0,2);

            // Never disable the entire dock. Close, cancel and stop recording
            // must remain independently reachable during a long operation.
            var footer=Cols(18,-1,0,0,220);
            light=Box(null,Quiet,0,8,Quiet);light.Height=10;light.Width=10;
            footer.Place(light);
            stateName=Kicker("");
            status=Text("",16,Ink,true,true);status.MaxHeight=46;
            var summary=V(stateName,status.Gap(0,2));summary.VerticalAlignment=VerticalAlignment.Center;
            footer.Place(summary.Gap(6,0,16),1);
            progress=new Border {Background=Paint(Amber),CornerRadius=new CornerRadius(2)};
            track=Box(progress,Edge,0,2,Edge);track.Height=6;track.VerticalAlignment=VerticalAlignment.Bottom;
            footer.Place(track.Gap(6,0,24,3),1);
            recoveryLink=Act(T("recovery"),()=>Navigate("Settings"));
            footer.Place(recoveryLink.Gap(0,0,12),2);recoveryLink.Height=42;
            stopRecording=Act(T("diagnosticStop"),()=>{
                if(!playing || game==null || metrics?.DiagnosticSession!=true)return;
                metrics.StopRecording();
                Status();
            });
            footer.Place(stopRecording.Gap(0,0,12),2);stopRecording.Height=42;
            diagnosticEntry=Act(T("diagnosticPlay"),async()=>await Launch(diagnostic:true),false,"Pulse");
            diagnosticEntry.Height=52;
            diagnosticEntry.ToolTip=T("diagnosticHint");
            AutomationProperties.SetHelpText(diagnosticEntry,T("diagnosticHint"));
            footer.Place(diagnosticEntry.Gap(0,0,12),3);
            play=Act(T("play"),async()=>await Launch(),true);play.Height=52;
            play.SetResourceReference(TemplateProperty,"LaunchKey");
            footer.Place(play,4);
            dock=view.Place(new Border{Child=footer.Gap(28,0,28),Background=Paint(Field),
                BorderBrush=Paint(Edge),BorderThickness=new Thickness(0,1,0,1)},0,3);
            var hardware=Cols(0,0,-1,0,0,-1.2,0,0,0);
            hardware.Place(Icon("Adapter",18,Quiet));
            hardware.Place(Kicker("GPU").Gap(8,0,9),1);
            hardware.Place(gpuName=Text("",13,Muted,true),2);
            hardware.Place(Icon("Chip",18,Quiet).Gap(20,0),3);
            hardware.Place(Kicker("CPU").Gap(8,0,9),4);
            hardware.Place(cpuName=Text("",13,Muted,true),5);
            hardware.Place(Icon("Monitor",18,Quiet).Gap(18,0,9),6);
            hardware.Place(displayName=Text("",13,Muted,true),7);
            hardware.Place(ReleaseButton().Gap(24,0),8);
            view.Place(hardware.Gap(28,0,28),0,4);
            Navigate(page);
        }
        Border Handle(FrameworkElement child)
        {
            var handle=new Border{Child=child,Background=Paint(Transparent)};
            handle.MouseLeftButtonDown+=(s,e)=>{
                if(e.ClickCount==2)ToggleMax();
                else if(e.LeftButton==MouseButtonState.Pressed)DragMove();
            };
            return handle;
        }
        void ToggleMax() => WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;
        void Navigate(string target)
        {
            page=target;title.Text=T(page=="Presets"?"nav.home":page);subtitle.Text=T("page."+page);
            foreach(var pair in nav)
            {
                bool on=pair.Key==page;
                string color=on?Amber:Muted;
                var tab=new Grid();
                var label=Text(T(pair.Key=="Presets"?"nav.home":pair.Key),15,color,true);
                var item=H(Icon(pair.Key,20,color),label.Gap(8,0));
                item.HorizontalAlignment=HorizontalAlignment.Center;
                tab.Place(item.Gap(12,0,12));
                tab.Place(new Border{Background=Paint(on?Amber:Transparent),Height=3,
                    VerticalAlignment=VerticalAlignment.Bottom}.Gap(10,0,10));
                AutomationProperties.SetItemStatus(pair.Value,on?T("selected"):"");
                pair.Value.Content=tab; pair.Value.Background=Paint(Transparent);
            }
            Render();
            if(IsVisible && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
            {
                var appear=new System.Windows.Media.Animation.DoubleAnimation(0.82,1,TimeSpan.FromMilliseconds(140))
                    {FillBehavior=System.Windows.Media.Animation.FillBehavior.Stop};
                pane.BeginAnimation(OpacityProperty,appear);
            }
        }
        void ResolvePresets()
        {
            if(hw==null)return;
            store.Saved=Universal.Resolve(store.Saved,Gpu);
            draft=Universal.Resolve(draft,Gpu);
            if(undo!=null)undo=Universal.Resolve(undo,Gpu);
        }
        void Render(bool retain=false)
        {
            ResolvePresets();
            space?.UpdateCap(draft.Number("Cache",8));
            if(problem=="diskLow" && space!=null && !space.Blocked)problem="";
            double pos=retain && pane.Content is ScrollViewer old ? old.VerticalOffset:0;
            string field=retain && pane.IsKeyboardFocusWithin && Keyboard.FocusedElement is ComboBox box
                ? AutomationProperties.GetName(box) : "";
            if(page!="Mods")browsing=false;
            bool home=page=="Presets";
            releaseButton.Visibility=home?Visibility.Visible:Visibility.Collapsed;
            landscape.Visibility=switcher.Visibility=home?Visibility.Visible:Visibility.Collapsed;
            sectionJump=null;
            if(!home)switcher.Content=null;
            switch(page)
            {
                case "Advanced": pane.Content=Advanced();break;
                case "Controls": pane.Content=Controls();break;
                case "Mods": pane.Content=ModsPage();break;
                case "Settings": pane.Content=Settings();break;
                case "Performance": pane.Content=Performance();break;
                default: pane.Content=Presets();break;
            }
            BuildSectionIndex();
            ArrangeSections();
            if(pos>0 && pane.Content is ScrollViewer scroll)scroll.ScrollToVerticalOffset(pos);
            Status();
            if(field!="")
            {
                var content=pane.Content;
                Dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(()=>{
                    if(pane.Content!=content || !IsActive || busy || scanning || modal)return;
                    FindField(pane,field)?.Focus();
                }));
            }
        }
        static ComboBox FindField(DependencyObject node,string field)
        {
            if(node is ComboBox box)return AutomationProperties.GetName(box)==field && box.IsEnabled?box:null;
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
            {
                var found=FindField(VisualTreeHelper.GetChild(node,i),field);
                if(found!=null)return found;
            }
            return null;
        }
        void Status()
        {
            bool running=playing && game!=null;
            bool pending=busy || scanning;
            releaseButton.IsEnabled=!pending;
            string issue=problem;
            if(hw!=null && (issue=="" || issue==hardwareProblem || issue==hw.Problem(Gpu,store.Saved)))issue=hw.Problem(Gpu,draft);
            if(space!=null && space.Blocked)issue="diskLow";
            string msg=issue==""?T("ready"):T(issue);
            if(Dirty)statusOverride="";
            if(Dirty && issue=="")msg=T("changed");
            if(statusOverride!="" && issue=="")msg=statusOverride;
            if(issue=="" && space!=null && space.Warn)msg=T("lowSpace");
            if(failure!="")msg=T(failure);
            if(pending && !running)msg=T(scanning?"detecting":"checking");
            if(updating)msg=T("updateWorking");
            if(building!=null)msg=buildStatus+"   "+preparationClock.Elapsed.ToString(@"hh\:mm\:ss");
            double percent=building!=null?buildFraction:0;
            if(running && metrics!=null)
            {
                lock(metrics)
                {
                    msg=T("stage."+metrics.Stage);
                    if(metrics.Total>0 && metrics.Stage!="playing")
                    {
                        msg+="   "+metrics.Done+" / "+metrics.Total;
                        percent=(double)metrics.Done/metrics.Total;
                    }
                    if(metrics.ActiveNotice!="" && store.Global.Get("Alerts","1")=="1")msg+="  ·  "+T(metrics.ActiveNotice);
                }
            }
            if(benchStop!=null)
            {
                if(benchStop.IsCancellationRequested || benchCloseSent)msg=T("benchStopping");
                else if(running && metrics!=null)
                {
                    lock(metrics)
                        if(metrics.Benchmark.Started)msg=T("benchRunning");
                        else if(metrics.Benchmark.Ready)msg=T("benchWaiting");
                }
            }
            bool closing=running && ClosingGame;
            if(closing)msg=T("stage.closing");
            else if(running && benchStop==null && closeRequested!=null)msg=T("altF4");
            bool attention=issue!="" || failure!="" || space?.Warn==true;
            bool diagnostic=running && metrics?.DiagnosticSession==true;
            string state=benchStop!=null?"benchName":diagnostic?
                (metrics.StopRequested?"diagnosticStopping":metrics.Discovery==null?"diagnosticRetry":"diagnosticPlay"):
                running?"state.game":building!=null?"state.preparing":
                pending?"state.checking":failure!=""?"recovery":attention?"attention":Dirty?"unsaved":"state.launch";
            stateName.Text=T(state).ToUpperInvariant();
            track.Visibility=percent>0?Visibility.Visible:Visibility.Collapsed;
            progress.RenderTransform=new ScaleTransform(Math.Max(0,Math.Min(1,percent)),1);
            recoveryLink.Visibility=failure!="" && !pending && page!="Settings"?Visibility.Visible:Visibility.Collapsed;
            stopRecording.Visibility=diagnostic && !metrics.StopRequested?Visibility.Visible:Visibility.Collapsed;
            AutomationProperties.SetHelpText(play,msg);
            status.Text=msg;status.ToolTip=msg;
            light.Background=Paint(pending || attention || Dirty?Amber:Green);
            light.BorderBrush=light.Background;
            gpuName.Text=Gpu?.Name ?? T("gpuUnknown");
            cpuName.Text=hw?.Cpu ?? T("detecting");
            displayName.Text=DisplayLabel();
            gpuName.ToolTip=gpuName.Text;cpuName.ToolTip=cpuName.Text;
            string caption=building!=null || benchStop!=null?T("cancel"):running?T(closing?"closingGame":"closeGame"):issue!="" && !pending?T(page=="Settings" && issue=="badGame"?"locate":page=="Settings" && NeedsShaders && issue==problem?"prepare": "setup"):T("play");
            if(AutomationProperties.GetName(play)!=caption || !(play.Content is StackPanel))
            {
                string symbol=running || building!=null || benchStop!=null?"Close":issue!="" && !pending?"Settings":"Play";
                play.Content=H(Icon(symbol,22,"#110E0C").Gap(0,0,11),Text(caption,caption.Length>12?17:22,"#110E0C",true));
                AutomationProperties.SetName(play,caption);
            }
            play.IsEnabled=!closing && (running || !pending || building!=null || benchStop!=null);
            diagnosticEntry.Visibility=page=="Presets" && Package.WithDiagnosticHost && !running?
                Visibility.Visible:Visibility.Collapsed;
            diagnosticEntry.IsEnabled=!pending;
            pageHeader.IsEnabled=pane.IsEnabled=switcher.IsEnabled=!pending;
            foreach(var button in nav.Values)button.IsEnabled=!pending;
        }
    }
}
