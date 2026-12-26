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
[assembly: AssemblyVersion("1.0.5.0")]
[assembly: AssemblyFileVersion("1.0.5.0")]
[assembly: AssemblyInformationalVersion("1.0.5")]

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
            return Run(args);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int Run(string[] args)
        {
            string code=CultureInfo.CurrentUICulture.TwoLetterISOLanguageName=="ru" ? "ru":"en";
            var language=new Locale(code);
            try
            {
                using(var guard=new Mutex(true,@"Local\ChaserLauncher-v1",out var owner))
                {
                    if(!owner) { MessageBox.Show(language.T("alreadyOpen"),"Chaser");return 2; }
                    var app=new Application { Resources=Theme(), ShutdownMode=ShutdownMode.OnMainWindowClose };
                    var store=new Store(Files.Root,code,(saved,good)=>{
                        language.Load(saved);
                        return MessageBox.Show(language.T(good?"repairGood":"repairDefaults"),"Chaser",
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
        readonly Grid view=Cols(230,-1);
        readonly ContentControl pane=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
        readonly DispatcherTimer tick=new DispatcherTimer(), controller=new DispatcherTimer();
        readonly string[] pages={"Presets","Advanced","Controls","Performance","Mods","Settings"};
        readonly Dictionary<string,Button> nav=new Dictionary<string,Button>();
        readonly bool quick, setup;
        TextBlock title,status,gpuName,cpuName;
        Border light, progress;
        Grid footer;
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

        public Shell(Store state,Locale locale,bool direct=false,bool config=false)
        {
            store=state;lang=locale;draft=store.Saved.Copy();quick=direct;setup=config;
            Title="Chaser";Icon=juice;Background=Paint(Bg);Foreground=Paint(Ink);
            FontFamily=new FontFamily("Segoe UI");FontSize=15;
            WindowStyle=WindowStyle.None;
            WindowStartupLocation=WindowStartupLocation.CenterScreen;
            var work=SystemParameters.WorkArea;
            Width=Math.Min(1160,work.Width*0.95);Height=Math.Min(728,work.Height*0.94);
            MinWidth=Math.Min(840,work.Width*0.87); MinHeight=Math.Min(530,work.Height*0.85);
            UseLayoutRounding=true; SnapsToDevicePixels=true;
            TextOptions.SetTextFormattingMode(this,TextFormattingMode.Display);
            WindowChrome.SetWindowChrome(this,new WindowChrome {CaptionHeight=0,ResizeBorderThickness=new Thickness(6),
                GlassFrameThickness=new Thickness(0), UseAeroCaptionButtons=false,CornerRadius=new CornerRadius(0)});
            var shell=new Border {Child=view,BorderBrush=Paint(Edge),BorderThickness=new Thickness(1),Background=Fade("#101728","#0D121F",100)};
            Content=shell;
            SizeChanged+=(s,e)=> {
                double scale=Math.Max(0.55,Math.Min(1.55,Math.Min((ActualWidth-2)/1158,(ActualHeight-2)/726)));
                view.LayoutTransform=new ScaleTransform(scale,scale);
            };
            StateChanged+=(s,e)=> {
                shell.Padding=WindowState==WindowState.Maximized?new Thickness(7):new Thickness(0);
                if(maximize!=null)maximize.Content=Icon(WindowState==WindowState.Maximized?"Restore":"Max",21);
            };
            BuildShell();
            PreviewKeyDown+=Shortcuts;
            Closing+=(s,e)=>{
                if(busy)
                {
                    e.Cancel=true;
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
            var rail=Rows(100,-1,73);
            var logo=H(new Image{Source=juice,Width=47,Height=50}.Gap(0,0,9),new TextBlock{
                Text="CHASER",VerticalAlignment=VerticalAlignment.Center,Foreground=Paint(Ink),FontSize=29,
                FontFamily=new FontFamily("Segoe UI Black"), FontStyle=FontStyles.Italic, FontWeight=FontWeights.Black});
            rail.Place(logo.Gap(17,0));
            var menu=V();
            foreach(string name in pages)
            {
                var tab=Act(T(name),()=>Navigate(name));
                tab.SetResourceReference(FocusVisualStyleProperty,"SidebarFocus");
                tab.HorizontalContentAlignment=HorizontalAlignment.Stretch;tab.Padding=new Thickness(0);
                tab.BorderThickness=new Thickness(0);tab.Height=53;
                nav[name]=tab;menu.Children.Add(tab.Gap(10,2,10,2));
            }
            rail.Place(menu,0,1);
            var langRow=Cols(35,-1);
            langRow.Place(Icon("Globe",23));
            var picker=Pick(T("language"),new[]{new Item("en","English"),new Item("ru","Русский")},lang.Code,id=>{
                store.Global["Language"]=id;store.SaveGlobal();lang.Load(id);statusOverride="";BuildShell();
                Dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(()=>nav[page].Focus()));
            });
            picker.Background=Paint("#00111111");picker.BorderBrush=Paint("#00111111");picker.FontSize=16;
            langRow.Place(picker,1);
            rail.Place(V(Divider(),langRow.Gap(3,14)).Gap(19,3,17),0,2);
            view.Place(new Border{Child=rail,Background=Fade("#0D1220","#0B101B",90),BorderThickness=new Thickness(0,0,1,0),BorderBrush=Paint(Edge)});
            var body=Rows(99,-1,63,76);
            view.Place(body.Gap(21,0,21,5),1);
            var header=new Grid{Background=Paint("#01000000")};
            header.MouseLeftButtonDown+=(s,e)=>{ if(e.ClickCount==2)ToggleMax();else if(e.LeftButton==MouseButtonState.Pressed)DragMove(); };
            title=Text("",38,Ink,true);title.FontWeight=FontWeights.Bold;title.VerticalAlignment=VerticalAlignment.Bottom;
            header.Place(title.Gap(7,0,0,17));
            var top=H();
            foreach(string id in new[]{"Min","Max","Close"})
            {
                var b=Act(T(id),()=>{ if(id=="Close")Close();else if(id=="Max")ToggleMax();else WindowState=WindowState.Minimized; });
                b.Content=Icon(id=="Max" && WindowState==WindowState.Maximized?"Restore":id,21);
                b.Width=50;b.Height=36;b.Padding=new Thickness(0);b.BorderThickness=new Thickness(0);
                b.Background=Paint("#00000000");b.ToolTip=T(id);
                if(id=="Max")maximize=b;
                top.Children.Add(b);
            }
            top.HorizontalAlignment=HorizontalAlignment.Right;top.VerticalAlignment=VerticalAlignment.Top;
            header.Place(top.Gap(0,2,-14));
            body.Place(header);
            if(pane.Parent is Grid previous)previous.Children.Remove(pane);
            body.Place(pane,0,1);
            var hardware=Cols(28,-1,28,-1.4);
            hardware.Place(Icon("Chip",22));hardware.Place(gpuName=Text("",15),1).Gap(8,0,14);
            hardware.Place(Icon("Chip",22),2);hardware.Place(cpuName=Text("",15),3).Gap(8,0);
            body.Place(new Border {Child=hardware,BorderBrush=Paint("#3A465F"),BorderThickness=new Thickness(0,1,0,0),Padding=new Thickness(6,0,2,0)}.Gap(0,11),0,2);
            footer=Cols(27,-1,224);
            light=Box(null,Quiet,0,8,Quiet);light.Height=12;light.Width=12;
            footer.Place(light);
            status=Text("",15,Ink,false,true);status.MaxHeight=48;
            footer.Place(status.Gap(5,0,12),1);
            progress=new Border {Background=Paint(Amber),Height=3,HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Bottom};
            footer.Place(progress,1).Gap(5,0,0,6);
            play=Act(T("play"),async()=>await Launch(),true);play.Height=56;
            footer.Place(play,2);
            body.Place(footer,0,3);
            Navigate(page);
        }
        void ToggleMax() => WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;
        void Navigate(string target)
        {
            page=target; title.Text=T(page);
            foreach(var pair in nav)
            {
                bool on=pair.Key==page;
                string color=on?Amber:Ink;
                var tab=Cols(5,56,-1);
                var edge=Box(null,on?Amber:"#00000000",0,3,"#00000000");tab.Place(edge.Gap(0,1,0,1));
                tab.Place(Icon(pair.Key,27,color),1);tab.Place(Text(T(pair.Key),lang.Code=="ru"?15.2:17,color,on),2);
                pair.Value.Content=tab; pair.Value.Background=on?(Brush)Fade("#49301D","#272324"):Paint("#00000000");
            }
            Render();
        }
        void Render(bool retain=false)
        {
            space?.UpdateCap(draft.Number("Cache",8));
            if(problem=="diskLow" && space!=null && !space.Blocked)problem="";
            double pos=retain && pane.Content is ScrollViewer old ? old.VerticalOffset:0;
            string field=retain && pane.IsKeyboardFocusWithin && Keyboard.FocusedElement is ComboBox box
                ? AutomationProperties.GetName(box) : "";
            switch(page)
            {
                case "Advanced": pane.Content=Advanced();break;
                case "Controls": pane.Content=Controls();break;
                case "Mods": pane.Content=ModsPage();break;
                case "Settings": pane.Content=Settings();break;
                case "Performance": pane.Content=Performance();break;
                default: pane.Content=Presets();break;
            }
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
            string issue=problem;
            if(hw!=null && (issue=="" || issue==hw.Problem(Gpu,store.Saved)))issue=hw.Problem(Gpu,draft);
            if(space!=null && space.Blocked)issue="diskLow";
            string msg=issue==""?T("ready"):T(issue);
            if(Dirty)statusOverride="";
            if(Dirty && issue=="")msg=T("changed");
            if(statusOverride!="" && issue=="")msg=statusOverride;
            if(issue=="" && space!=null && space.Warn)msg=T("lowSpace");
            if(failure!="")msg=T(failure);
            if(pending && !running)msg=T(scanning?"detecting":"checking");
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
            progress.Width=Math.Max(0,Math.Min(1,percent)) * Math.Max(0,footer.ActualWidth-280);
            status.Text=msg;status.ToolTip=msg;
            light.Background=Paint(pending || issue!="" || failure!="" || space?.Warn==true?Amber:Green);
            light.BorderBrush=light.Background;
            gpuName.Text=Gpu?.Name ?? T("gpuUnknown");
            cpuName.Text=hw?.Cpu ?? T("detecting");
            gpuName.ToolTip=gpuName.Text;cpuName.ToolTip=cpuName.Text;
            string caption=building!=null?T("cancel"):running?T("returnGame"):issue!="" && !pending?T(page=="Settings" && issue=="badGame"?"locate":page=="Settings" && NeedsShaders && issue==problem?"prepare": "setup"):T("play");
            if(AutomationProperties.GetName(play)!=caption || !(play.Content is StackPanel))
            {
                play.Content=H(Icon(building!=null?"Close":"Play",22,"#110E0C").Gap(0,0,11),Text(caption,caption.Length>12?17:23,"#110E0C",true));
                AutomationProperties.SetName(play,caption);
            }
            play.IsEnabled=running || !pending || building!=null;
            pane.IsEnabled=!pending;
            foreach(var button in nav.Values)button.IsEnabled=!pending;
        }
    }
}
