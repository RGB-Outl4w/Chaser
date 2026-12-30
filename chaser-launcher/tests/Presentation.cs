using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Chaser
{
    internal static partial class Checks
    {
        internal static void DeliveryCoverageChecks()
        {
            foreach(var code in new[]{"en","ru"})
            {
                var lang=new Locale(code);
                var row=new Bag {["Frames"]="1800",["SdkIntervals"]="1260",["SdkOutputs"]="3340",
                    ["DxgiIntervals"]="1740",["DxgiPresents"]="4191",["FgRequested"]="1",["DlssActive"]="3"};
                var sdk=new DeliveryCoverage(row,lang,true);
                var dxgi=new DeliveryCoverage(row,lang,false);
                Check(sdk.Share=="70%" && dxgi.Share==(code=="en"?"96.7%":"96,7%") &&
                    sdk.Detail.Contains("3340") && !sdk.Detail.Contains("4191") &&
                    dxgi.Detail.Contains("4191") && !dxgi.Detail.Contains("3340") &&
                    !sdk.Detail.Contains("FPS") && !dxgi.Detail.Contains("FPS") &&
                    !sdk.Caption.Contains("{") && !dxgi.Intervals.Contains("{"),
                    code+" delivery sources keep their own intervals and outputs");
                foreach(var denominator in new[]{"","0","-1","bad","1100","4294967295"})
                {
                    row["Frames"]=denominator;
                    var unknown=new DeliveryCoverage(row,lang,true);
                    Check(unknown.Share==null && unknown.Detail=="\n"+lang.T("sdkCounts",3340,1260),
                        code+" retain counts without an eligible session total "+denominator);
                }
                row["Frames"]="1260";
                row["SdkOutputs"]="0";
                Check(new DeliveryCoverage(row,lang,true).Share=="100%" &&
                    new DeliveryCoverage(row,lang,false).Share==null,code+" zero SDK outputs can have full measurement coverage");
                row.Remove("SdkOutputs");
                row["DxgiPresents"]="0";
                row["Frames"]="1800";
                Check(new DeliveryCoverage(row,lang,true).Detail==null && new DeliveryCoverage(row,lang,false).Detail==null &&
                    new DeliveryCoverage(new Bag(),lang,true).Share==null,code+" missing pairs and legacy rows stay unknown");
                row["Frames"]="2147483647";
                row["SdkIntervals"]="1";
                row["SdkOutputs"]="2";
                row["DxgiIntervals"]="2147483646";
                row["DxgiPresents"]="2147483647";
                Check(new DeliveryCoverage(row,lang,true).Share.StartsWith("<") &&
                    new DeliveryCoverage(row,lang,false).Share.StartsWith(">"),code+" rounding preserves partial interval coverage");
            }
        }

        // Detached visuals only. Do not initialize the host, look for a game or
        // shader pack, show a window, or run Shell's live Loaded event.
        static void Presentation(bool screenshots=true)
        {
            DeliveryCoverageChecks();
            RenderOptions.ProcessRenderMode=RenderMode.SoftwareOnly;
            var app=new Application {Resources=Design.Theme(),ShutdownMode=ShutdownMode.OnExplicitShutdown};
            Pack=Game="";
            var store=Fresh(Path.Combine(Output,"fixture-"+Files.Id()));
            var shell=new Shell(store,new Locale("en"));
            shell.VerifyPresentation(screenshots);
            UniversalChecks();
            var presets=new Shell(Fresh(Path.Combine(Output,"presets-"+Files.Id())),new Locale("en"));
            presets.VerifyUniversal();
            PortWatchPolicy();
            new Shell(Fresh(Path.Combine(Output,"pw-home-"+Files.Id())),new Locale("en")).VerifyPortWatch();
            app.Shutdown();
        }
    }

    internal sealed partial class Shell
    {
        internal void VerifyPresentation(bool screenshots)
        {
            loaded=true;
            var popup=new ComboBox();
            var option=new ComboBoxItem{Content="01"};
            popup.Items.Add(option);
            Checks.Check(FocusedPicker(popup)==popup && FocusedPicker(option)==popup && FocusedPicker(new Button())==null,
                "Escape identifies both popup focus targets");
            hw=new Hardware{Cpu="AMD Ryzen 7 9800X3D 8-Core Processor",Width=1920,Height=1080,Hertz=144,
                Display="DISPLAY1",Avx2=true,TotalRam=32*Space.GiB,AvailableRam=18*Space.GiB,Commit=28*Space.GiB};
            hw.Parse("gpu|17|4318|11525|8589934592|7340032000|0|1|12|102|1|NVIDIA GeForce RTX 5060");
            hw.Parse("output|17|DISPLAY1|0");
            problem=hw.Problem(Gpu,draft);
            space=Space.Plan(80*Space.GiB,80*Space.GiB,0,0,0,0,8);
            space.Volume=space.SettingsVolume=@"D:\";
            var root=(FrameworkElement)Content;
            foreach(string code in new[]{"en","ru"})
            {
                lang.Load(code);BuildShell();
                foreach(int width in new[]{1160,840,1490,1920})
                {
                    int height=width==1160?728:width==840?530:width==1920?1080:880;
                    double scale=ViewScale(width,height);
                    view.LayoutTransform=new ScaleTransform(scale,scale);
                    string prefix=code+" "+width+" ";
                    void Layout()
                    {
                        root.Measure(new Size(width,height));
                        root.Arrange(new Rect(0,0,width,height));root.UpdateLayout();Pump();
                    }
                    void Capture(string name)
                    {
                        Layout();Layout();
                        if(screenshots)Shot(code+"-"+name+"-"+width,root);
                    }
                    bool Fits(FrameworkElement control,FrameworkElement region)
                    {
                        var at=control.TranslatePoint(new Point(),region);
                        return control.ActualWidth>0 && control.ActualHeight>0 && at.X>=-1 && at.Y>=-1 &&
                            at.X+control.ActualWidth<=region.ActualWidth+1 && at.Y+control.ActualHeight<=region.ActualHeight+1;
                    }
                    string Name(Button action)=>AutomationProperties.GetName(action);
                    foreach(string key in pages)
                    {
                        nav[key].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Capture(key);
                        Checks.Check(page==key && pane.ActualWidth>=720 && pane.ActualHeight>=400 &&
                            nav[key].FocusVisualStyle!=null && AutomationProperties.GetItemStatus(nav[key])==T("selected") &&
                            title.Text==T(key=="Presets"?"nav.home":key) && !subtitle.Text.StartsWith("page.") &&
                            status.Text==T("ready") && status.ActualWidth>=550 && play.IsEnabled &&
                            Name(play)==T("play") && Fits(play,view) && Fits(status,view) && Fits(pane,view),prefix+key+" navigation and launch controls");
                        Checks.Check(nav.Values.All(b=>Fits(b,view) && b.Focusable) &&
                            Fits(gpuName,view) && Fits(cpuName,view) && Fits(displayName,view) &&
                            displayName.Text==DisplayLabel() && play.Template.FindName("focus",play)!=null,
                            prefix+key+" navigation, display and keyboard focus");
                        if(key=="Presets")
                        {
                            Checks.Check(Descendants<TextBlock>(pane).Any(t=>t.Text==T("active")+"  "+store.Saved.Get("Name")
                                && Fits(t,pane)),prefix+"active profile on home");
                            var diagnostic=Descendants<Button>(dock).Single(x=>Name(x)==T("diagnosticPlay"));
                            Checks.Check(diagnostic.Visibility==(Package.WithDiagnosticHost?Visibility.Visible:Visibility.Collapsed) &&
                                diagnostic.IsEnabled && diagnostic.Focusable && AutomationProperties.GetHelpText(diagnostic)==T("diagnosticHint") &&
                                (!Package.WithDiagnosticHost || Fits(diagnostic,dock)),prefix+"one-session diagnostic action");
#if NATIVE_VIEW
                            if(Package.WithDiagnosticHost)
                            {
                                var preview=Descendants<Button>(switcher).Single(x=>Name(x)==T("nativeButton"));
                                Checks.Check(preview.Focusable && Fits(preview,switcher) &&
                                    AutomationProperties.GetHelpText(preview)==T("nativeConsent"),prefix+"native preview");
                            }
                            int buttons=Package.WithDiagnosticHost?4:3;
#else
                            const int buttons=3;
#endif
                            Checks.Check(Fits(switcher,view) && Descendants<Button>(switcher).Count()==buttons &&
                                Descendants<Button>(switcher).All(b=>Fits(b,switcher)) &&
                                Fits(FindField(pane,T("morePresets")),pane),prefix+"preset switcher");
                        }
                        else Checks.Check(switcher.Visibility==Visibility.Collapsed && landscape.Visibility==Visibility.Collapsed && diagnosticEntry.Visibility==Visibility.Collapsed,
                            prefix+key+" standard launch dock");
                        if(key=="Advanced")
                        {
                            var links=indexLinks.Children.Cast<Button>().ToArray();
                            var scroller=(ScrollViewer)pane.Content;
                            var jump=FindField(pane,T("jumpTo"));
                            bool compact=width==840;
                            Checks.Check(links.Length==8 && (jump.Visibility==Visibility.Visible)==compact &&
                                (pageHeader.Visibility==Visibility.Visible)!=compact &&
                                (compact ? Fits(jump,pane) && Fits(compactHeader,view) : links.All(b=>Fits(b,pageHeader) && b.Focusable)) &&
                                links.Select(Name).Distinct().Count()==8,prefix+"graphics index fits");
                            if(compact)jump.SelectedItem=jump.Items.Cast<Item>().Single(item=>item.Id=="latency");
                            else links[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Layout();Layout();
                            Checks.Check(scroller.VerticalOffset>0 && AutomationProperties.GetItemStatus(links[3])==T("selected") &&
                                links.Count(b=>AutomationProperties.GetItemStatus(b)==T("selected"))==1,prefix+"follow generation section");
                            if(compact)scroller.ScrollToHome();
                            else links[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Layout();Layout();
                            Checks.Check(scroller.VerticalOffset==0 && AutomationProperties.GetItemStatus(links[0])==T("selected"),
                                prefix+"return to graphics toolbar");
                            if(compact)jump.SelectedItem=jump.Items.Cast<Item>().Single(item=>item.Id=="detail");
                            else links[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Layout();Layout();
                            Checks.Check(jump.SelectedIndex==0 && scroller.VerticalOffset>0 &&
                                AutomationProperties.GetItemStatus(links[2])==T("selected"),prefix+"picker and index agree");
                        }
                        if(key=="Mods" && width==1160)
                        {
                            void Click(string id)=>Descendants<Button>(pane).Single(x=>Name(x)==T(id))
                                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            Click("browseTitle");Layout();Layout();
                            var boxes=Descendants<CheckBox>(pane).ToArray();
                            if(boxes.Length>0)
                            {
                                var child=boxes.Single(b=>AutomationProperties.GetName(b)==ModRecipe.Catalog[0].File);
                                var hook=boxes.Single(b=>AutomationProperties.GetName(b)==ModRecipe.Hook.File);
                                child.IsChecked=true;child.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));Layout();
                                var review=Descendants<Button>(pane).Single(b=>Name(b)==T("browseReview"));
                                Checks.Check(hook.IsChecked==true && !hook.IsEnabled && review.IsEnabled &&
                                    Fits(review,pane),prefix+"review includes required mod dependency");
                                child.IsChecked=false;child.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));Layout();
                                Checks.Check(hook.IsChecked==false && hook.IsEnabled && !review.IsEnabled,
                                    prefix+"remove mod dependency");
                            }
                            Click("browseBack");Layout();
                            Checks.Check(page=="Mods" && !browsing && indexLinks.Children.Count>=2,prefix+"return to mods");
                        }
                        if(width==1160 && pane.Content is ScrollViewer scroll)
                        {
                            scroll.ScrollToEnd();Capture(key+"-end");
                        }
                    }
                    Navigate("Advanced");Layout();
                    if(width==1160)
                    {
                        var saved=store.Saved.Copy();
                        var texture=FindField(pane,Label("Texture"));
                        texture.SelectedItem=texture.Items.Cast<Item>().Single(x=>x.Id=="1");Layout();
                        Checks.Check(Dirty && draft["Texture"]=="1" && store.Saved.Same(saved) && status.Text==T("changed"),
                            prefix+"texture edit stays in the draft");
                        Descendants<Button>(pane).Single(b=>Name(b)==T("undo")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Layout();
                        Checks.Check(!Dirty && draft.Same(saved),prefix+"undo preserves profile");
                    }
                    var manage=Descendants<Button>(pane).Single(x=>Name(x)==T("manage"));
                    manage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Capture("Profiles");
                    Checks.Check(page=="Settings" && ((ScrollViewer)pane.Content).VerticalOffset>0 &&
                        Fits(FindField(pane,T("profile")),pane),prefix+"Manage opens profiles directly");
                    Navigate("Presets");problem="badGame";Status();Capture("setup");
                    Checks.Check(Name(play)==T("setup"),prefix+"missing installation action");
                    play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Capture("locate");
                    Checks.Check(page=="Settings" && Name(play)==T("locate") && !busy && game==null,prefix+"route to setup");
                    problem="badShaders";Navigate("Settings");Layout();
                    Checks.Check(Name(play)==T("prepare") && play.IsEnabled && Fits(play,view),prefix+"shader setup action");
                    problem="";Navigate("Presets");
                    busy=true;
                    using(game=new System.Diagnostics.Process())
                    {
                        playing=true;metrics=new Session();Status();
                        Checks.Check(stopRecording.Visibility==Visibility.Collapsed,prefix+"no stop action on normal play");
                        string user=Directory.CreateDirectory(Path.Combine(Checks.Output,Files.Id())).FullName;
                        var plan=new System.Diagnostics.ProcessStartInfo();
                        plan.EnvironmentVariables["LARP_NO_MODS"]="1";
                        string grant=DiagnosticPlay.TakeSlot(user,Path.Combine(user,"Sessions"),"20261001-000000-001");
                        metrics.EnableDiscovery(new Bag(),Profiles.Defaults(),plan,grant);
                        Status();Layout();
                        Checks.Check(stopRecording.Visibility==Visibility.Visible && Fits(stopRecording,dock) &&
                            diagnosticEntry.Visibility==Visibility.Collapsed && Name(stopRecording)==T("diagnosticStop") && stopRecording.IsEnabled,prefix+"accessible recording stop");
                        stopRecording.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Checks.Check(playing && metrics.StopRequested && metrics.Discovery==null && closeRequested==null &&
                            File.Exists(Path.ChangeExtension(grant,".stop")) && stopRecording.Visibility==Visibility.Collapsed &&
                            Name(play)==T("closeGame") && play.IsEnabled,prefix+"stop signals only recording and leaves game running");
                        playing=false;metrics=null;
                    }
                    game=null;
                    using(building=new CancellationTokenSource())
                    {
                        buildStatus=T("compileSource",5,12);buildFraction=5.0/12;Status();Capture("progress");
                        Checks.Check(!pane.IsEnabled && !switcher.IsEnabled && !diagnosticEntry.IsEnabled && !pageHeader.IsEnabled && play.IsEnabled && Name(play)==T("cancel") &&
                            track.Visibility==Visibility.Visible && Fits(track,dock) &&
                            Math.Abs(progress.RenderTransform.Value.M11-buildFraction)<0.001,prefix+"progress and cancellation");
                        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Checks.Check(building.IsCancellationRequested,prefix+"real cancel handler");
                    }
                    building=null;buildFraction=0;
                    using(benchStop=new CancellationTokenSource())
                    {
                        Status();Layout();
                        Checks.Check(play.IsEnabled && Name(play)==T("cancel") && !pane.IsEnabled,prefix+"benchmark cancellation");
                        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Checks.Check(benchStop.IsCancellationRequested && status.Text==T("benchStopping"),prefix+"benchmark stopping");
                    }
                    benchStop=null;busy=false;
                    failure="interrupted";Status();Capture("recovery");
                    Checks.Check(recoveryLink.Visibility==Visibility.Visible && Fits(recoveryLink,dock) &&
                        track.Visibility==Visibility.Collapsed && status.Text==T(failure),prefix+"recovery link");
                    recoveryLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Capture("RecoverySettings");
                    Checks.Check(page=="Settings" && recoveryLink.Visibility==Visibility.Collapsed,prefix+"recovery guidance");
                    failure="";Navigate("Presets");
                    draft["Scale"]="native";draft["Generation"]="2x";Render();Capture("generated");
                    Checks.Check(Fits(Descendants<Button>(pane).Single(x=>Name(x)==T("fgCheck")),pane) &&
                        status.Text==T("changed"),prefix+"generation action and draft");
                    draft=store.Saved.Copy();draft["Scale"]="near90";draft["Model"]="M";Render();
                    if(width==840)Capture("near90");else Layout();
                    var rendering=Descendants<TextBlock>(pane).Single(x=>x.Text=="DLSS "+T("scale.near90")+" M");
                    var full=Design.Text(rendering.Text,16,Design.Ink,true);
                    full.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
                    Checks.Check(rendering.ActualWidth+1>=full.DesiredSize.Width && Fits(rendering,pane),prefix+"untrimmed 90% model");
                    draft=store.Saved.Copy();Render();
                }
            }

            // Synthetic history and benchmark exercise the populated branch. No game is run.
            var sample=new BenchMeasure();
            sample.Observe(" INFO Chaser benchmark ready");
            sample.Observe(" INFO Chaser benchmark started");
            sample.Observe(" INFO Chaser benchmark complete frames=1800 elapsed_us=60000000 p50_us=33333 p95_us=33400 p99_us=39500 worst_us=120000 hitches=3 severe=1 hitch_us=230000 local_mb=6700 shared_mb=88 disturbed=0 pairs=1799 median_delta=200 p95_delta=5200 jumps=88");
            sample.Finish(Benchmark.Native(draft),false,Gpu.Id).Save(benchFile);
            for(int i=0;i<3;i++)
            {
                var row=new Bag {["Schema"]="1",["Tier"]=i.ToString(),["Frames"]="1800",["AverageUs"]="33333",
                    ["P99Us"]="39500",["PeakCard"]="6700",["Over50"]="3",["Clean"]=i==1?"0":"1",
                    ["Waits"]="2",["WorstWait"]="108",["Pressure"]="0"};
                if(i==2)
                {
                    row["FgRequested"]="1";
                    row["SdkIntervals"]="1260";row["SdkOutputs"]="3340";
                    row["DxgiIntervals"]="1740";row["DxgiPresents"]="4191";
                }
                else if(i==1){row["DxgiIntervals"]="1500";row["DxgiPresents"]="2910";}
                row.Save(Path.Combine(store.Metrics,"20260101-12"+i+"000-000.ini"));
            }
            foreach(string code in new[]{"en","ru"})
            {
                var original=Thread.CurrentThread.CurrentCulture;
                try
                {
                    Thread.CurrentThread.CurrentCulture=CultureInfo.GetCultureInfo(code=="en"?"ru-RU":"en-US");
                    lang.Load(code);BuildShell();Navigate("Performance");
                    view.LayoutTransform=Transform.Identity;
                    root.Measure(new Size(1160,728));root.Arrange(new Rect(0,0,1160,728));root.UpdateLayout();
                    string rate=code=="en"?"30.00":"30,00", p99=code=="en"?"39.50":"39,50";
                    var visible=Descendants<TextBlock>(pane).Select(t=>t.Text).ToArray();
                    var session=Session.Recent(store.Metrics).First();
                    var benchmark=BenchSummary(Bag.Read(benchFile,true));
                    Checks.Check(visible.Contains(rate+" FPS") && visible.Contains(p99+" ms") &&
                        visible.Any(t=>t.StartsWith("p99 "+p99)) && Details(session).Contains(p99) &&
                        visible.Contains(code=="en"?"96.7%":"96,7%") && Num(new Bag(),"P99Us",1000," ms")=="—",
                        code+" session summary, coverage and details follow the launcher language");
                    Checks.Check(visible.Contains(T("benchScore",rate,p99+" ms",3)) &&
                        benchmark.Contains(rate) && benchmark.Contains(p99),code+" benchmark summary and details follow the launcher language");
                }
                finally{Thread.CurrentThread.CurrentCulture=original;}
                if(screenshots)Shot(code+"-history-1160",root);
                Checks.Check(Descendants<Button>(pane).Any(b=>AutomationProperties.GetName(b)==T("diagnose")) &&
                    Descendants<TextBlock>(pane).Any(t=>t.Text==T("benchLast")),code+" benchmark, history and diagnostics");
                var copy=Descendants<TextBlock>(pane).Select(t=>t.Text).ToArray();
                var latest=Session.Recent(store.Metrics).First();
                string hint(string key)=>AutomationProperties.GetHelpText(Descendants<Button>(pane)
                    .Single(b=>AutomationProperties.GetName(b)==T(key) &&
                        AutomationProperties.GetHelpText(b).StartsWith(T("sessionLine",Num(latest,"P99Us",1000),"2","108","0"))));
                Checks.Check(copy.Contains(T("fgCoverage")) && copy.Contains("70%") &&
                    copy.Contains(code=="en"?"96.7%":"96,7%") && hint("details").Contains("SDK 70%") &&
                    Details(latest).Contains(T("fgDisplayNA")),code+" latest and recent sessions separate coverage from display cadence");
                Checks.Check(!hint("diagnose").Contains("SDK") && hint("diagnose").Contains("DXGI") &&
                    !hint("compareLast").Contains("%"),code+" single-source coverage and legacy history");
                var failed=new Session{FgAttempt=true,Device=true,RenderId="17",Stage="playing"};
                failed.Observe(" ERROR device removed; device removed: test (0x887A0005)");
                var report=failed.Finish(unchecked((int)0x887A0005),draft,"17",Gpu,"nvMissing");
                foreach(double dpi in new[]{1.0,1.25,1.5,2.0})
                {
                    var actions=Design.H(Design.Act(T("cancel"),()=>{}),Design.Gap(Design.Act(T("reviewNative"),()=>{},true),9));
                    actions.HorizontalAlignment=HorizontalAlignment.Right;
                    var panel=DialogContent(T("recovery"),RecoveryText(report),DiagnosticActions(report),true,actions,660);
                    VisualTreeHelper.SetRootDpi(panel,new DpiScale(dpi,dpi));
                    panel.Measure(new Size(555,660));panel.Arrange(new Rect(0,0,555,660));
                    var details=Descendants<Expander>(panel).Single();details.IsExpanded=true;
                    panel.Measure(new Size(555,660));panel.Arrange(new Rect(0,0,555,660));panel.UpdateLayout();
                    var pt=actions.TranslatePoint(new Point(),panel);
                    Checks.Check(pt.X>=0 && pt.Y+actions.ActualHeight<=660 && details.IsExpanded &&
                        Descendants<Button>(panel).Any(b=>AutomationProperties.GetName(b)==T("copyReport")),
                        code+" detached diagnostics at "+dpi);
                    if(screenshots && dpi==1)Shot(code+"-diagnostics",panel);
                    var shortActions=Design.H(Design.Act(T("cancel"),()=>{}),Design.Gap(Design.Act(T("apply"),()=>{},true),9));
                    shortActions.HorizontalAlignment=HorizontalAlignment.Right;
                    var editor=DialogContent(T("remap"),new string('W',750),new TextBox{Height=190},false,shortActions,425);
                    VisualTreeHelper.SetRootDpi(editor,new DpiScale(dpi,dpi));
                    editor.Measure(new Size(465,425));editor.Arrange(new Rect(0,0,465,425));editor.UpdateLayout();
                    var ending=shortActions.TranslatePoint(new Point(shortActions.ActualWidth,shortActions.ActualHeight),editor);
                    Checks.Check(ending.Y<=425 && ending.X<=465 &&
                        Descendants<ScrollViewer>(editor).Any(s=>s.ScrollableHeight>0),code+" compact editor actions at "+dpi);
                }
            }
        }
    }
}
