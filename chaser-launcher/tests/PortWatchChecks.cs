using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    internal static partial class Checks
    {
        internal static void PortWatchMemory()
        {
            var h=new Hardware{Avx2=true,Width=3840,Height=2160,CurrentMode=true,
                AvailableRam=18500*Space.MiB,Commit=29*Space.GiB};
            var gpu=new Gpu{Vendor=0x10de,Name="RTX 5060",Dxr=11,Shader=0x66,Supported=true,
                Vram=8*Space.GiB,Budget=7127*Space.MiB};
            var standard=Profiles.Defaults();
            var tester=Benchmark.Native(PortWatch.Choose(standard,"dlss",gpu));
            void Verify(Bag profile,bool bench,string decline,string prompts,string title)
            {
                string seen="";
                var source=profile.Copy();
                bool ok=h.ConfirmMemory(gpu,profile,bench,k=>{
                    seen+=k+" ";
                    return k!=decline;
                });
                Check(ok==(decline=="") && seen.Trim()==prompts && profile.Same(source),title);
            }
            Check(h.Problem(gpu,tester)=="" && Hardware.Estimate(gpu,tester)==10095,
                "4K estimate above DXGI is a warning, not a hard failure");
            Verify(tester,true,"fit","fit","cancel oversized PortWatch benchmark without reducing detail");
            Verify(tester,true,"","fit","continue oversized PortWatch benchmark unchanged");
            Verify(tester,false,"fit","fit","Play keeps its VRAM warning");
            h.Commit--;
            Verify(tester,true,"lowRam","lowRam","commit cancellation precedes budget prompt");
            Verify(tester,true,"fit","lowRam fit","decline second warning");
            Verify(tester,true,"","lowRam fit","accept both warnings");
            Verify(standard,true,"","","ordinary benchmark keeps its flow");
            Verify(standard,false,"lowRam","lowRam","ordinary Play keeps its commit warning");
            h.Commit=29*Space.GiB;
            h.AvailableRam--;
            Verify(tester,true,"lowRam","lowRam","RAM warning just below threshold");
            h.AvailableRam=18500*Space.MiB;
            gpu.Name="RTX 4090";gpu.Vram=24*Space.GiB;gpu.Budget=10095*Space.MiB;
            Verify(tester,true,"","","no prompt at thresholds or solely due to GPU model");
            var tight=tester.Copy();tight["Card"]="7168";
            Verify(tight,true,"fit","fit","respect a tighter explicit card budget");
            gpu.Budget=0;
            Verify(tester,true,"","","unknown budget cannot imply a VRAM overrun");
            gpu.Budget=7127*Space.MiB;
            Verify(PortWatch.Choose(tester,"fsr",gpu),true,"","","no DLSS estimate for FSR");
            h.CurrentMode=false;
            Check(h.Problem(gpu,tester)=="pwDisplay","do not start after losing the selected 4K mode");
            h.CurrentMode=true;h.Commit=9200*Space.MiB-1;
            Check(h.Problem(gpu,tester)=="lowRam","consent cannot waive final commit floor");
            h.Commit=29*Space.GiB;h.AvailableRam=5100*Space.MiB-1;
            Check(h.Problem(gpu,tester)=="lowRam","consent cannot waive final RAM floor");
        }

        static void PortWatchPolicy()
        {
            PortWatchMemory();
            var h=new Hardware{Avx2=true,Width=3840,Height=2160,CurrentMode=true,
                Display="DISPLAY1",AvailableRam=24*Space.GiB,Commit=34*Space.GiB};
            h.Parse("gpu|17|4318|11525|12884901888|10737418240|0|1|12|102|1|NVIDIA RTX 5070");
            h.Parse("gpu|9|4098|5710|8589934592|7340032000|0|1|11|102|0|Radeon");
            var rtx=h.Adapters[0];var amd=h.Adapters[1];
            string root=Path.Combine(Output,"pw-"+Files.Id());
            var s=Fresh(root);
            var original=Profiles.Defaults();
            original["Name"]="RTX 5060 Headroom 3x";original["Generation"]="3x";
            original["Output"]="1680x1050";original["Texture"]="1";original["Warp"]="1";
            original["Reconstruct"]="1";original["RawReflections"]="1";original["Cache"]="4";
            original["DriverCache"]="warm";original["Background"]="1";
            original["bind.Hybrid.A"]="Q";original["bind.Stock.A"]="U";original["Panel"]="1";
            s.Save(original);
            string previous=s.ProfileId,hash=Files.Hash(s.ProfileFile),tester="";
            foreach(string id in new[]{"dlss","fsr","off"})
            {
                var g=id=="dlss"?rtx:amd;
                var p=PortWatch.Choose(s.Saved,id,g);
                Profiles.Validate(p);
                Check(PortWatch.Active(p) && Universal.Selected(p)=="" && !Universal.Optimized(p) &&
                    PortWatch.Reason(h,g,p,true)=="" && p["Upscaler"]==id,id+" distinct tester choice");
                Check(p["Texture"]=="1" && p["Panel"]=="1" && p["Cache"]=="4" && p["bind.Hybrid.A"]=="Q" &&
                    p["bind.Stock.A"]=="U" && p["DriverCache"]=="off" && !p.On("Background"),id+" preserve input/cache, no driver controls");
                Check(PortWatch.Active(Profiles.Import(Profiles.Export(p))),id+" explicit tester export round trip");
                s.SaveChoice(p,"PortWatch");
                if(tester=="")tester=s.ProfileId;
                s=new Store(root,"en");
                Check(tester==s.ProfileId && tester!=previous && s.ProfileList().Count==2 &&
                    s.Saved["Upscaler"]==id && PortWatch.Active(s.Saved),id+" separate profile reload");
                var env=Runtime.Plan(s,g,null,false).EnvironmentVariables;
                Check(env["LARP_RESOLUTION"]=="3840x2160" && env["LARP_RT"]=="hardware" &&
                    env["LARP_DISPLAY_MODE"]=="borderless" && env["LARP_UPSCALER"]==id &&
                    env["LARP_UPSCALER_SCALE"]==(id=="off"?null:"0.6666666666666666") &&
                    env["LARP_FRAME_GENERATION"]=="0" && env["LARP_XESS_FG"]=="0" &&
                    env["LARP_FRAME_WARP"]=="off" && env["LARP_RR"]=="off" &&
                    env["LARP_RR_RAW"]=="0" && env["CHASER_OPTISCALER"]==null,id+" exact dry runtime contract");
                if(id=="fsr")
                {
                    Check(PortWatch.Reason(h,g,p,false)=="pwFsrFiles","missing FidelityFX blocks choice");
                    Reject(()=>Runtime.Plan(s,g,new Session(),true),"fsrMissing");
                }
                else
                {
                    string display=id=="dlss"?"":"DISPLAY1";
                    s.Install["Display"]=display;
                    var actual=Runtime.Plan(s,g,new Session(),true).EnvironmentVariables;
                    Check(actual["LARP_DISPLAY"]==(display==""?"primary":display) && actual["LARP_WINDOW_MEMORY"]=="0" &&
                        actual["LARP_RESOLUTION"]=="3840x2160" && actual["LARP_RT"]=="hardware" &&
                        actual["LARP_FRAME_GENERATION"]=="0" && actual["LARP_XESS_FG"]=="0" &&
                        actual["LARP_DRIVER_CACHE_WARM"]==null && actual["LARP_D3D12_BG_MODE"]==null,
                        id+" real launch plan only, no execution");
                }
                if(id=="dlss")
                {
                    Reject(()=>Runtime.Plan(s,amd,null,false),"pwRtx");
                    var mixed=p.Copy();
                    mixed["UniversalPreset"]="Balanced";mixed["UniversalRenderer"]="M+RT";
                    Checks.Check(Universal.Selected(mixed)=="" && Universal.Resolve(mixed,amd).Same(mixed),
                        "stale tier metadata cannot change a tester mode");
                    Check(PortWatch.Reason(h,amd,p,true)=="pwRtx" && Universal.Resolve(p,amd).Same(p),
                        "no automatic DLSS substitution");
                }
                foreach(string k in new[]{"Ray","Generation","Scale","Warp","Mode","Output","Upscaler","DriverCache"})
                {
                    var bad=p.Copy();
                    bad[k]=k=="Ray"?"off":k=="Generation"?"2x":k=="Scale"?"ultra":k=="Warp"?"1":
                        k=="Mode"?"windowed":k=="Output"?"1920x1080":k=="DriverCache"?"warm":"xess";
                    Reject(()=>Profiles.Validate(bad),"invalidProfile");
                }
                var normal=Universal.Choose(p,"Quality",rtx);
                Check(!PortWatch.Marked(normal) && normal["Output"]=="1680x1050" && normal["Mode"]=="windowed",
                    id+" leave test for previous display");
                h.CurrentMode=false;
                Check(PortWatch.Reason(h,g,p,true)=="pwDisplay","mode query failed");
                h.CurrentMode=true;h.Width=1920;
                Check(PortWatch.Reason(h,g,p,true)=="pwDisplay","inactive DSR/VSR mode is insufficient");
                h.Width=3840;int tier=g.Dxr;g.Dxr=10;
                Check(PortWatch.Reason(h,g,p,true)=="pwRt","DXR 1.1 is mandatory");
                g.Dxr=tier;
                h.Commit=8*Space.GiB;
                Check(PortWatch.Reason(h,g,p,true)=="lowRam","pressure guard preserved");
                h.Commit=34*Space.GiB;
            }
            Reject(()=>PortWatch.Choose(original,"xess",rtx),"invalidProfile");
            var unmarked=original.Copy();unmarked["Output"]=PortWatch.Output;
            Reject(()=>Profiles.Validate(unmarked),"invalidProfile");
            s.SelectProfile(previous);
            Check(Files.Hash(s.ProfileFile)==hash && s.Saved.Same(original),"test leaves saved optimized profile unchanged");
        }
    }

    internal sealed partial class Shell
    {
        void VerifyPortWatchSave()
        {
            var source=Profiles.Defaults();
            source["Name"]="Source";source["Output"]="1920x1080";source["Mode"]="windowed";
            source["Ray"]="off";source["Generation"]="2x";
            store.Save(source);ResetDraft();
            string previous=store.ProfileId,file=store.ProfileFile,hash=Files.Hash(file);
            Change("Texture","1");
            StageChoice(PortWatch.Choose(draft,"dlss",Gpu));Revert();
            Checks.Check(!draft.SeparateDraft && draft["Texture"]=="1" && !PortWatch.Marked(draft) &&
                !Universal.Separate(store.Saved,draft),"undo tester restores edited source without a pending fork");
            StageChoice(PortWatch.Choose(draft,"dlss",Gpu));
            var changed=draft.Copy();changed["Scale"]="balanced";
            string about="",delta=PreviewChanges(changed,ref about);
            Checks.Check(about.Contains(T("home.separate")) && delta.Contains(Label("Ray")) && delta.Contains(Label("Generation")) &&
                changed["Mode"]=="windowed" && changed["Output"]=="1920x1080" && !PortWatch.Marked(changed),
                "exit preview includes inherited RT and FG changes against saved source");
            StageChoice(changed);
            var exported=Profiles.Import(Profiles.Export(draft));
            Checks.Check(!exported.SeparateDraft && !PortWatch.Marked(exported) && exported["Scale"]=="balanced" &&
                draft.SeparateDraft && Universal.Separate(store.Saved,Universal.Resolve(draft.Copy(),Gpu)),
                "export excludes transient intent, Play retains it");
            Revert();
            Checks.Check(PortWatch.Active(draft) && draft.SeparateDraft,"undo exit keeps pending tester fork");
            StageChoice(changed);Save();
            var reopened=new Store(store.Root,"en");
            Checks.Check(store.ProfileId!=previous && reopened.ProfileId==store.ProfileId && reopened.Saved["Scale"]=="balanced" &&
                reopened.Saved["Ray"]=="hardware" && reopened.Saved["Generation"]=="off" && reopened.Saved["Texture"]=="1" &&
                !reopened.Saved.SeparateDraft &&
                !PortWatch.Marked(reopened.Saved) && Files.Hash(file)==hash,"stage tester, edit mandatory setting and save separate custom profile");
            store.SelectProfile(previous);ResetDraft();
            StageChoice(Universal.Choose(draft,"Quality",Gpu));
            Change("Scale","balanced");Save();
            Checks.Check(store.ProfileId!=previous && Files.Hash(file)==hash && !draft.SeparateDraft &&
                Universal.Selected(draft)=="" && draft["Scale"]=="balanced","stage universal, edit and save preserves source");
        }
        void VerifyPortWatchBenchmark(Bag profile,Bag session)
        {
            var sample=new BenchMeasure();
            sample.Observe(" INFO Chaser benchmark ready");
            sample.Observe(" INFO Chaser benchmark started");
            sample.Observe(" INFO Chaser benchmark complete frames=1800 elapsed_us=60000000 p50_us=33333 p95_us=33400 p99_us=39500 worst_us=120000 hitches=3 severe=1 hitch_us=230000 local_mb=6700 shared_mb=88 disturbed=0 pairs=1799 median_delta=200 p95_delta=5200 jumps=88");
            var old=sample.Finish(Benchmark.Native(store.Saved),false,Gpu.Id);
            Checks.Check(BenchMeasure.Valid(old) && !old.ContainsKey("PortWatchMode") && BenchSummary(old)!=T("benchIncomplete"),
                "ordinary schema-2 history remains readable");
            old["Output"]=PortWatch.Output;
            Checks.Check(!BenchMeasure.Valid(old),"unmarked 4K rejected");
            var p=Benchmark.Native(profile);
            var row=Bag.Parse(sample.Finish(p,false,Gpu.Id,session).Encode(),true);
            Checks.Check(BenchMeasure.Valid(row) && BenchSummary(row).Contains(T("pw.review")) &&
                BenchSummary(row).Contains("2560 × 1440") && BenchSummary(row,sample).Contains("PortWatch"),
                "PortWatch "+p["Upscaler"]+" evaluated size in live and historical benchmark");
            var changed=session.Copy();changed["RenderW"]="2576";
            var mismatch=sample.Finish(p,false,Gpu.Id,changed);
            var unknown=sample.Finish(p,false,Gpu.Id);
            var missing=session.Copy();missing.Remove("OutputW");
            Checks.Check(IncompleteBenchmark(p,missing).Contains(T("pw.unknown")) &&
                IncompleteBenchmark(p,changed).Contains(T("pw.mismatch")) && !BenchMeasure.Valid(sample.Finish(p,false,Gpu.Id,missing)),
                "incomplete tester benchmark explains missing or mismatched frame");
            var fallback=session.Copy();fallback["Fallback"]="1";
            var game=PortWatch.Choose(p,"off",Gpu);
            Checks.Check(!BenchMeasure.Valid(sample.Finish(p,false,Gpu.Id,fallback)) &&
                !BenchMeasure.Valid(sample.Finish(game,false,Gpu.Id,session)),"fallback or game mode cannot certify a benchmark size");
            Checks.Check(mismatch["PortWatchFrame"]=="mismatch" && mismatch["RenderW"]=="2576" &&
                !BenchMeasure.Valid(mismatch) && BenchSummary(mismatch)==T("benchIncomplete") &&
                !BenchMeasure.Valid(unknown) && BenchSummary(unknown)==T("benchIncomplete"),
                "PortWatch unknown or wrong frame never receives a benchmark score");
            foreach(string k in new[]{"PortWatchMode","PortWatchFrame","RenderW","RenderH","OutputW","OutputH","Ray","Scale"})
            {
                var altered=row.Copy();altered.Remove(k);
                Checks.Check(!BenchMeasure.Valid(altered),"incomplete tester row rejected "+k);
            }
        }
        internal void VerifyPortWatch()
        {
            loaded=true;
            hw=new Hardware{Avx2=true,Width=3840,Height=2160,CurrentMode=true,
                Display="DISPLAY1",AvailableRam=24*Space.GiB,Commit=34*Space.GiB};
            hw.Parse("gpu|17|4318|11525|12884901888|10737418240|0|1|12|102|1|NVIDIA RTX 5070");
            problem="";
            var root=(FrameworkElement)Content;
            string Name(Button b)=>AutomationProperties.GetName(b);
            foreach(string code in new[]{"en","ru"})
            {
                lang.Load(code);BuildShell();
                foreach(int width in new[]{840,1160,1920})
                {
                    int height=width==840?530:width==1160?728:1080;
                    double factor=ViewScale(width,height);
                    view.LayoutTransform=new System.Windows.Media.ScaleTransform(factor,factor);
                    void Layout()
                    {
                        root.Measure(new Size(width,height));
                        root.Arrange(new Rect(0,0,width,height));root.UpdateLayout();Pump();
                    }
                    bool Fits(Button b)
                    {
                        var end=b.TranslatePoint(new Point(b.ActualWidth,b.ActualHeight),pane);
                        return b.Focusable && b.ActualWidth>0 && end.X<=pane.ActualWidth+1 && end.Y<=pane.ActualHeight+1;
                    }
                    Navigate("Presets");Layout();
                    string label=code+" "+width+" PortWatch ";
                    var button=Descendants<Button>(pane).Single(x=>Name(x)=="PortWatch");
                    Checks.Check(Fits(button) && AutomationProperties.GetHelpText(button)==T("pw.spec"),label+"keyboard entry");
                    string picked="";
                    var buttons=PortWatchChoices(true,id=>picked=id);
                    var actions=H(Act(T("cancel"),()=>{},true));
                    var dialogPanel=DialogContent("PortWatch",PortWatchIntro(),buttons,true,actions,510);
                    dialogPanel.Measure(new Size(500,510));dialogPanel.Arrange(new Rect(0,0,500,510));dialogPanel.UpdateLayout();
                    var choices=Descendants<Button>(buttons).ToArray();
                    Checks.Check(choices.Length==4 && choices.Take(3).All(b=>b.Focusable && b.IsEnabled && b.ActualWidth>0) &&
                        !choices[3].IsEnabled && AutomationProperties.GetHelpText(choices[3])==T("pw.xessMissing"),label+"three distinct modes, no XeSS SR");
                    choices[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var p=PortWatch.Choose(draft,picked,Gpu);
                    StageChoice(p);Layout();
                    Checks.Check(PortWatch.Active(draft) && HardwareNotice(draft)=="" &&
                        Descendants<Button>(pane).All(Fits) && Descendants<Button>(switcher).All(b=>AutomationProperties.GetItemStatus(b)!=T("selected")) &&
                        Descendants<TextBlock>(pane).Any(t=>t.Text=="3840 × 2160"),label+"active profile, separate selection and visible controls");
                    Gpu.MeshShaders=false;
                    Checks.Check(HardwareNotice(draft)==T("meshWarning"),label+"mesh warning preserved");
                    Gpu.MeshShaders=true;
                    var session=new Session{Device=true,RenderId="17",Ended=true,Idle=true};
                    session.Observe("Chaser present block first=2 intervals_us=[33000, 34000]");
                    session.Observe("DLSS: first frame evaluated input=2560x1440 output=3840x2160");
                    var row=session.Finish(0,p,"17");
                    Checks.Check(TestDimensions(p,row).Contains("2560 × 1440") && TestDimensions(p,row).Contains(T("pw.review")),
                        label+"first-frame dimensions only");
                    if(width==840)VerifyPortWatchBenchmark(p,row);
                    row["RenderW"]="2576";
                    Checks.Check(TestDimensions(p,row).Contains(T("pw.mismatch")) &&
                        !PortWatch.Observed(PortWatch.Choose(p,"off",Gpu),row),label+"reject rounded scale or unsupported TAAU proof");
                    row["Clean"]="0";
                    Checks.Check(!PortWatch.Observed(p,row),label+"no result from failed session");
                    row["Clean"]="1";row["Unverified"]="1";
                    Checks.Check(!PortWatch.Observed(p,row),label+"no result from unverified session");
                    var fsr=PortWatch.Choose(p,"fsr",Gpu);
                    var sizes=new Session{Device=true,RenderId="17",Ended=true,Idle=true};
                    sizes.Observe("Chaser present block first=2 intervals_us=[33000, 34000]");
                    sizes.Observe("upscaler=\"fsr\" max_render=2560x1440 max_upscale=3840x2160");
                    Checks.Check(TestDimensions(fsr,sizes.Finish(0,fsr,"17"))==T("pw.unknown"),
                        label+"allocation limits cannot verify an evaluated frame");
                    sizes.Observe("FSR: first frame evaluated input=2560x1440 output=3840x2160");
                    var observed=sizes.Finish(0,fsr,"17");
                    Checks.Check(PortWatch.Observed(fsr,observed) && !PortWatch.Observed(p,observed) &&
                        TestDimensions(PortWatch.Choose(p,"off",Gpu),observed)==T("pw.unknown"),label+"FSR only");
                    if(width==840)VerifyPortWatchBenchmark(fsr,observed);
                    observed["Dlss"]="1";
                    Checks.Check(!PortWatch.Observed(fsr,observed) && !PortWatch.Observed(p,observed),label+"mixed SDKs");
                    Revert();Layout();
                    Checks.Check(!Dirty && Universal.Selected(draft)=="Balanced" && !PortWatch.Marked(draft),label+"undo");
                }
            }
            VerifyPortWatchSave();
        }
    }
}
