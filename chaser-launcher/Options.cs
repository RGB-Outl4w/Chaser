using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    // Each delivery counter samples its own subset of a session's native
    // intervals. Neither the requested multiplier nor output count measures
    // the fraction sampled. Missing coverage remains unknown.
    internal sealed class DeliveryCoverage
    {
        internal readonly string Summary,Detail,Caption,Intervals,Share;
        internal readonly double Fraction;

        internal DeliveryCoverage(Bag row,Locale lang,bool sdk)
        {
            int samples=row.Number(sdk?"SdkIntervals":"DxgiIntervals");
            int count=row.Number(sdk?"SdkOutputs":"DxgiPresents",-1);
            if(samples<=0 || count<(sdk?0:1))return;
            Detail="\n"+lang.T(sdk?"sdkCounts":"dxgiCounts",count,samples);
            int total=row.Number("Frames");
            if(total<samples)return;

            var culture=CultureInfo.GetCultureInfo(lang.Code);
            string number(int n)=>n.ToString("N0",culture);
            Fraction=(double)samples/total;
            double percent=100*Fraction;
            // Keep a small gap visible even if normal rounding would say 100%.
            Share=(percent<0.1?"<"+0.1.ToString("0.0",culture):
                percent>99.9 && samples<total?">"+99.9.ToString("0.0",culture):
                percent.ToString("0.#",culture))+"%";
            Summary=(sdk?"SDK ":"DXGI ")+Share;
            Caption=lang.T(sdk?"sdkDelivery":"dxgiDelivery",number(count));
            Intervals=lang.T("sampledIntervals",number(samples),number(total));
            Detail+=" "+lang.T("sampleShare",Share,number(total));
        }
    }

    internal sealed partial class Shell
    {
        FrameworkElement Choice(Option o,Bag bindings=null)
        {
            string key=o.Key, reason=o.Reason(draft);
            if(o.Group=="driver" && (Gpu==null || Gpu.Vendor!=0x10de))reason="needsNvidia";
            var active=bindings ?? draft;
            string current=active.Get(key);
            var values=o.Values.Contains(current)?o.Values:o.Values.Concat(new[]{current});
            if(key=="Generation")values=Generation.Choices(Gpu,current);
            if(key=="Scale" && draft.Get("Upscaler")=="fsr")values=values.Where(s=>!Profiles.DlssOnlyScale(s));
            var field=Pick(Label(key),values.Select(s=>new Item(s,key=="Output"?(s==PortWatch.Output?"PortWatch":Profiles.Aspect(s))+"   ·   "+Metric(key,s):Metric(key,s))),current,v=>{
                if(bindings==null)Change(key,v);
                else { undo=draft.Copy(); Profiles.SetBinding(draft,key,v); Render(true); }
            });
            if(!StableHost.Supports(key))reason="requiresHost";
            field.IsEnabled=reason=="";
            var saved=bindings==null?store.Saved:Profiles.Map(store.Saved);
            string hint=reason==""?T("hint."+key):T(reason);
            if(key=="Output" && PortWatch.Active(draft))hint=T("pw.exit");
            if(key=="Scale" && current=="near90" && reason=="")hint=T("near90Hint");
            if(key=="Workers" && current=="warm" && !draft.On("FullPrecompile"))hint=T("needsFull");
            if(key=="GpuTrial" || key=="Adaptive")
            {
                string problem=Experiments.Reason(Gpu,draft);
                if(problem!="" && current!="off")hint=T(problem);
                else if(key=="GpuTrial" && current!="off")hint=T("trial."+current);
                else if(current=="assist")hint=T("trial.assist");
            }
            if(key=="Model" && reason=="" && Generation.OlderRtx(Gpu))hint=T("fgModelK");
            if(reason=="" && (key=="Generation" || key=="Warp" || key=="Reconstruct" ||
                key=="RrPreset" || key=="ProDetail" || key=="DrivingDetail" || key=="GpuTrial" || key=="DriverCache" ||
                key=="ControllerOnly" || key=="Throttle" || key=="SonyInput" ||
                key=="ReplayDrawn" || key=="Forecast" || key=="FullPrecompile" || key=="LeanPreload" || key=="DecodeRam"))
                hint=T("labShort")+" · "+hint;
            if(!StableHost.Supports(key))hint=T("requiresHost");
            if(current!=saved.Get(key))hint+="   ·   "+T("was",Metric(key,saved.Get(key)));
            bool costly=(key=="Output" && (draft["Output"].StartsWith("2560") || draft["Output"]==PortWatch.Output)) ||
                (key=="Scale" && (Profiles.DlssOnlyScale(current) || current=="ultra")) || (key=="Ray" && current=="hardware") ||
                (key=="Texture" && current=="0");
            return Line(Label(key),hint,field,226,costly);
        }
        ComboBox SectionPicker(ScrollViewer scroll,StackPanel stack,IEnumerable<Item> links,
            Dictionary<string,FrameworkElement> sections)
        {
            ComboBox jump=null;
            jump=Pick(T("jumpTo"),new[]{new Item("",T("jumpTo"))}.Concat(links),"",key=>{
                if(!sections.TryGetValue(key,out var target))return;
                jump.SelectedIndex=0;
                scroll.ScrollToVerticalOffset(target.TranslatePoint(new Point(),stack).Y);
                target.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
            });
            return sectionJump=jump;
        }
        FrameworkElement Advanced()
        {
            string[] groups={"screen","image","detail","latency","tuning","lab","world","driver"};
            var sections=new Dictionary<string,FrameworkElement>();
            var row=Cols(-1,0);
            row.Place(Text(T("restart"),14,Muted,false,true).Gap(0,0,12));
            var stack=V(Toolbar(),row.Gap(0,0,0,15),Fit());
            var scroll=Scroll(stack.Gap(0,3,11,14));
            row.Place(SectionPicker(scroll,stack,groups.Select(k=>new Item(k,T("section."+k))),sections),1).Width=260;
            foreach(string key in groups)
            {
                var entries=new List<UIElement>();
                if(key=="screen")entries.Add(DisplayChoice());
                foreach(var option in Profiles.Options.Where(o=>o.Group==key))
                {
                    if((option.Key=="RrGaps" || option.Key=="RrPreset" || option.Key=="RawReflections") && !draft.On("Reconstruct"))continue;
                    if(option.Key=="WarpReach" && !draft.On("Warp"))continue;
                    entries.Add(Choice(option));
                    if((option.Key=="Reconstruct" && draft.On("Reconstruct")) ||
                        (option.Key=="Warp" && draft.On("Warp")))
                    {
                        string reason=Generation.SetupReason(Gpu,draft);
                        entries.Add(Line(T("extraSetup"),reason==""?string.Join(" + ",Generation.Extra(draft).Select(c=>c.Version)):T(reason),
                            Act(T("fgCheck"),()=>SetupGeneration(false))));
                    }
                    if(option.Key=="Generation" && Generation.Requested(draft))entries.Add(GenerationHelp());
                    if(option.Key=="Upscaler" && draft["Upscaler"]=="fsr")
                        entries.Add(Line(Generation.Amd.Version,T("fsrHelp"),Act(T("fgCheck"),()=>SetupGeneration(true))));
                }
                if (key=="screen")
                {
                    entries.Insert(0,Line(T("adapter"),AdapterHint(T("adapterHint")),AdapterPicker()));
                    entries.Insert(1,Line(T("monitor"),T("monitorHint"),Text(DisplayLabel(),14,Ink,true,true)));
                }
                if(key=="tuning")
                {
                    bool full=draft.On("FullPrecompile");
                    entries.Insert(0,Line(T("warmup"),T(full?"hint.FullPrecompile":"warmHint"),
                        Text(T(full?"fullWarmup":"hybrid"),14,Amber,true,true)));
                    entries.Add(Line(T("memoryGuard"),T("guardHint"),Text(T("managed"),14,Muted,true)));
                }
                sections[key]=SectionLink(T("section."+key),T("index."+key),entries.ToArray());
                stack.Children.Add(sections[key]);
            }
            stack.Children.Add(H(Act(T("revert"),()=>Preview(store.Saved,T("revert"),T("restoreHint"))).Gap(0,0,10),
                Act(T("restore"),RestoreDefaults)));
            return scroll;
        }
        FrameworkElement Fit()
        {
            string issue=hw?.Problem(Gpu,draft);
            if(issue=="noDlss" || issue=="noReflex" || issue=="noRt")
                return Box(Line(T("adapter"),AdapterHint(T(issue)),Act(T("fgAdjust"),()=>
                    Preview(Hardware.ForAdapter(Gpu,draft),T("adapter"),T("fgAdjustHint")))),pad:0).Gap(0,0,0,18);
            long budget=Hardware.BudgetMiB(Gpu,draft);
            int estimate=Hardware.Estimate(Gpu,draft);
            bool known=estimate>=0 && budget>0;
            bool extra=Profiles.UnmeasuredExtras(draft) || Generation.Requested(draft);
            string value=known?T("fitValue",estimate,budget):T("noEstimate");
            var header=Cols(-1,0);
            header.Place(H(Icon("Chip",20,Amber),Text(T("fit"),16,Ink,true).Gap(10)));
            header.Place(Text(value,15,known&&estimate>budget?Amber:Muted,true),1);
            var fit=new Grid { Height=10 };
            fit.Place(new Border{Background=Paint(Edge)});
            if(known)
            {
                string color=extra || estimate*100>budget*95?Amber:Green;
                var bar=new Border {Background=Paint(color),HorizontalAlignment=HorizontalAlignment.Left};
                fit.Place(bar);
                fit.SizeChanged+=(s,e)=>bar.Width=fit.ActualWidth*Math.Min(1,estimate/(double)budget);
            }
            var divisions=Cols(Enumerable.Repeat(-1.0,40).ToArray());
            for(int i=1;i<divisions.ColumnDefinitions.Count;i++)
                divisions.Place(new Border{Background=Paint(Field),Width=2,HorizontalAlignment=HorizontalAlignment.Left},i);
            fit.Place(divisions);
            var tail=Cols(-1,0);
            tail.Place(Text(T(!known?"fitUnknownHint":extra?"fitExtras":"fitHint"),13,Muted,false,true).Gap(0,0,12));
            var proposal=Profiles.Trim(draft,known && estimate>budget);
            var trim=Act(T("trim"),()=>Preview(proposal,T("trim"),T("trimExplain")));
            trim.IsEnabled=(known || Profiles.UnmeasuredExtras(draft)) && !proposal.Same(draft);
            tail.Place(trim,1);
            return Box(V(header,fit.Gap(0,12,0,12),tail),Field).Gap(0,0,0,18);
        }
        void RestoreDefaults() => Preview(store.Overlay(draft,Profiles.Defaults()),T("restore"),T("restoreHint"));
        string AdapterHint(string message)
        {
            var alternative=hw?.DedicatedChoice(store.Install.Get("Adapter","auto"),draft);
            return alternative==null?message:message+"\n"+T("dedicatedHint",alternative.Name);
        }
        FrameworkElement AdapterPicker()
        {
            var list=new List<Item>{new Item("auto",T("systemGpu"))};
            if(hw!=null)list.AddRange(hw.Adapters.Select(g=>new Item(g.Key,g.Name)));
            string id=store.Install.Get("Adapter","auto");
            if(!list.Any(x=>x.Id==id))list.Add(new Item(id,T("gpuUnknown")));
            return Pick(T("adapter"),list,id,async v=>{
                store.Install["Adapter"]=v;store.SaveInstall();
                await Scan(false,true);
            });
        }
        string DisplayLabel() => hw==null ? "—":hw.Width+" × "+hw.Height+"  ·  "+(hw.Hertz>1?hw.Hertz+" Hz":"—");
        string RenderInfo()
        {
            if(Gpu==null)return T("gpuUnknown");
            string mem=Gpu.Uma==1?T("shared"):Gpu.Uma==0?Space.Size(Gpu.Vram)+" VRAM":T("unknown");
            return Gpu.Name+"   ·   "+mem+"   ·   "+T("driver")+" "+Gpu.Driver+"\n"+
                T("support",Gpu.Supported?T("yes"):T("no"),(Gpu.Shader/16)+"."+(Gpu.Shader%16),(Gpu.Dxr/10)+"."+(Gpu.Dxr%10),
                    Gpu.MeshShaders.HasValue?T(Gpu.MeshShaders.Value?"yes":"no"):T("unknown"));
        }
        FrameworkElement SpaceView()
        {
            string line=space==null?T("unknownSpace"):T("spaceLabel",space.Volume,Space.Size(space.Free),Space.Size(space.Current));
            string detail=space==null?T("checkAgain"):T("spacePlan",Space.Size(space.Hard),Space.Size(space.Target),
                space.SettingsVolume,Space.Size(space.SettingsFree));
            string color=space==null||space.Blocked?Red:space.Warn?Amber:Green;
            return Box(V(Text(line,15,color,true,true),Text(detail,13,Muted,false,true).Gap(0,6),
                Text(T("spacePolicy"),13,Muted,false,true).Gap(0,4)),"#131D30").Gap(0,0,0,14);
        }
        CultureInfo PerformanceCulture=>CultureInfo.GetCultureInfo(lang.Code);
        string Num(Bag item,string key,double divisor=1,string suffix="")
        {
            int v=item.Number(key,-1);
            return v<0?"—":(v/divisor).ToString(divisor==1?"0":"0.00",PerformanceCulture)+suffix;
        }
        FrameworkElement CoveragePanel(Bag row)
        {
            var sdk=new DeliveryCoverage(row,lang,true);
            var dxgi=new DeliveryCoverage(row,lang,false);
            if(sdk.Share==null && dxgi.Share==null)return null;
            bool both=sdk.Share!=null && dxgi.Share!=null;
            var channels=both?Cols(-1,-1):Cols(-1);
            void Channel(DeliveryCoverage data,int col)
            {
                if(data.Share==null)return;
                var heading=Cols(-1,0);
                heading.Place(Text(data.Caption,14,Ink,true,true).Gap(0,0,8));
                heading.Place(Text(data.Share,17,Amber,true),1);
                var rule=Cols(-data.Fraction,data.Fraction-1);
                rule.Height=3;
                rule.Background=Paint(Edge);
                rule.Place(new Border{Background=Paint(Amber)});
                channels.Place(V(heading,rule.Gap(0,5,0,5),Text(data.Intervals,13,Muted,false,true))
                    .Gap(16,6,16),col);
            }
            Channel(sdk,0);
            Channel(dxgi,both?1:0);
            return new Border{
                Child=V(Text(T(row.On("FgRequested")?"fgCoverage":"deliveryCoverage"),15,Ink,true,true).Gap(16,10,16),
                    channels,Text(T("coverageHint"),13,Muted,false,true).Gap(16,7,16)),
                Margin=new Thickness(0,12,0,0),BorderBrush=Paint(Edge),BorderThickness=new Thickness(0,1,0,0)
            };
        }

        string CoverageLine(Bag row)
        {
            var sdk=new DeliveryCoverage(row,lang,true);
            var dxgi=new DeliveryCoverage(row,lang,false);
            if(sdk.Share==null && dxgi.Share==null)return "";
            return "\n"+T("coverageLine",string.Join("   ·   ",new[]{sdk.Summary,dxgi.Summary}.Where(x=>x!=null)));
        }
        FrameworkElement Performance()
        {
            var stack=V(Indexed(BenchmarkSection(),T("index.test")));
            if(store.Global.Get("History","1")=="1" && (attempts.LastFailure!=null || attempts.Last?.Warnings>0))
            {
                string message=attempts.Describe(attempts.Last,k=>T(k));
                if(attempts.LastFailure!=null && attempts.Last!=attempts.LastFailure)
                    message+="\n"+T("attemptPrevious")+"   "+attempts.Describe(attempts.LastFailure,k=>T(k));
                stack.Children.Add(Box(V(Text(T("attempts"),16,Ink,true),Text(message,14,Muted,false,true).Gap(0,6))).Gap(0,0,0,14));
            }
            var recent=Session.Recent(store.Metrics);
            if (recent.Count==0)
            {
                stack.Children.Add(Box(V(Heading(T("noSessions"),"Performance"),Text(T("sessionHint"),14,Muted,false,true).Gap(0,6)),Field));
            }
            else
            {
                var latest=recent[0];
                int avg=latest.Number("AverageUs");
                var top=Cols(-1,-1,-1,-1);
                string[] tags={"average","tail","hitches","peak"};
                string[] values={avg>0?(1000000.0/avg).ToString("0.00",PerformanceCulture)+" FPS":"—",
                    latest.Number("Frames")>0?Num(latest,"P99Us",1000," ms"):"—",Num(latest,"Over50"),
                    latest.Number("PeakCard")>0?Num(latest,"PeakCard",1," MiB"):"—"};
                string[] icons={"Speed","Pulse","Performance","Chip"};
                for(int i=0;i<tags.Length;i++)
                {
                    var value=Text(values[i],25,i==0?Amber:Ink,true);
                    value.FontFamily=DisplayFace;
                    var label=Cols(27,-1);
                    label.Place(Icon(icons[i],18,Muted));
                    label.Place(Text(T(tags[i]),14,Muted,true,true),1);
                    top.Place(new Border{Child=V(label,value.Gap(0,6)),Padding=new Thickness(16,0,10,0),
                        BorderBrush=Paint(Edge),BorderThickness=new Thickness(i==0?0:1,0,0,0)},i);
                }
                stack.Children.Add(Indexed(Heading(T("latest"),"Performance").Gap(0,2,0,12),T("latest")));
                stack.Children.Add(Box(V(top,CoveragePanel(latest)),Field,14));
                stack.Children.Add(Text(T("counterHint"),13,Muted,false,true).Gap(0,9,0,13));
                var rows=new List<UIElement>();
                foreach(var current in recent.Take(10))
                {
                    var r=current;
                    var tier=r.Number("Tier",-1);
                    string name=tier>=0 && tier<3?T("tier."+Profiles.Presets[tier]):T("tier.Custom");
                    if(DateTime.TryParseExact(r.Get("Time"),"yyyyMMdd-HHmmss-fff",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date))
                        name=date.ToLocalTime().ToString("dd MMM  HH:mm",PerformanceCulture)+"   ·   "+name;
                    var line=T("sessionLine",Num(r,"P99Us",1000),Num(r,"Waits"),Num(r,"WorstWait"),Num(r,"Pressure"))+CoverageLine(r);
                    var detail=!r.On("Clean") ? Act(T("diagnose"),()=>ShowFailure(r,false)) :
                        Act(T(r==latest?"details":"compareLast"),()=>Tell(name,Details(r)+(r==latest?"":"\n\n"+T("latest")+"\n"+Details(latest))));
                    string result=!r.On("Clean")?"incomplete":r.On("Unverified")?"unverified":r.On("Fallback")?"modeFallback":
                        r.On("ModeUnknown") || r.On("Incomplete")?"statusUnknown":"";
                    rows.Add(Line(name+(result==""?"":"   ·   "+T(result)),line,detail,195));
                }
                stack.Children.Add(Section(T("history"),rows.ToArray()));
                stack.Children.Add(Act(T("exportMetrics"),()=>ExportMetrics(recent)).Gap(0,0,0,12));
            }
            stack.Children.Add(Text(T("privacyNote"),13,Muted,false,true).Gap(0,12,0,8));
            stack.Children.Add(Indexed(Heading(T("section.resources"),"Chip").Gap(0,14,0,12),T("section.resources")));
            stack.Children.Add(Fit());
            stack.Children.Add(SpaceView());
            return Scroll(stack.Gap(0,4,11,10));
        }
        string DriverReport(Bag row)
        {
            string text="";
            int hint=row.Number("SrHint"),limit=row.Number("DriverLimit"),policy=row.Number("CachePolicy");
            if(hint>=11 && hint<=13)text+="\n"+T("srPresetHint",((char)('A'+hint-1)).ToString());
            if(limit>=1 && limit<=4)text+="\n"+T("option.Background")+" · "+T("driverLimit"+limit);
            if(policy==1 || policy==2)
            {
                int action=row.Number("CacheAction");
                text+="\n"+Metric("DriverCache",policy==1?"pressure":"warm")+" · "+
                    T(action>=1 && action<=6?"cacheAction"+action:"trialMissing");
            }
            return text;
        }

        string ModeReport(Bag row)
        {
            if(!row.ContainsKey("ReflexMode"))return ""; // Older, unclassified summaries
            string mode(string field,string prefix,int maximum)
            {
                int code=row.Number(field);
                return T(code>0 && code<=maximum?prefix+code:"statusUnknown");
            }
            string text="\n"+T("observedModes",mode("ReflexMode","reflexState",5),mode("HdrMode","hdrState",4));
            if(row.ContainsKey("P95Us") && row.Number("Frames")>0)
                text+="\n"+T("tailDetails",Num(row,"P95Us",1000),Num(row,"Over100"),Num(row,"Over250"),Num(row,"Longest40"));
            int trial=row.Number("GpuTrial");
            if(trial>0 && trial<Experiments.Modes.Length)
                text+="\n"+Metric("GpuTrial",Experiments.Modes[trial])+" · "+T(row.On("TrialSeen")?"trialSeen":"trialMissing");
            if(trial==4 && row.Number("CachePasses")>0)
                text+="\n"+T("cachePassTime",Num(row,"CachePasses"),Num(row,"CacheWorkerMs"));
            text+=DriverReport(row);
            if(row.On("CatchUp"))text+="\n"+T("option.CatchUp");
            if(row.On("Warp"))text+="\n"+T("option.Warp")+" · "+T(row.On("WarpSeen")?"extraSeen":"extraUnknown");
            if(row.On("Reconstruct"))text+="\n"+T("option.Reconstruct")+" · "+T(row.On("RrSeen")?"extraSeen":"extraUnknown");
            if(row.On("Mods"))text+="\n"+T("modsReport",row.Number("ModsLoaded"),row.Number("ModsFailed"));
            if(row.On("SplitLighting"))text+="\n"+T("option.SplitLighting");
            if(row.On("Queries"))
                text+="\n"+T("option.Queries")+" · "+T(row.On("QueryServed")?"queryServed":"trialMissing");
            if(row.On("VectorReverb"))
                text+="\n"+T("option.VectorReverb")+" · "+mode("ReverbMode","reverbState",3);
            if(row.On("Assist"))text+="\n"+T("value.assist")+" · "+mode("AssistCode","assistState",10);
            if(row.On("Assist") && row.Number("AssistCode")==4 && row.Number("AssistResult")>0)
            {
                text+="\n"+T("assistCost",mode("AssistResult","assistResult",3),Num(row,"AssistWorkerUs",1000));
                if(row.Number("AssistResult")==1)
                    text+=" · "+(row.Number("AssistDemand")==0?T("assistNoRequest"):mode("AssistDemand","assistRequest",2));
            }
            if(row.On("FsrRequested"))text+="\n"+T(row.On("FsrEvaluated")?"fsrShown":"fsrUnknown");
            if(row.On("FgRequested"))
            {
                int id=row.Number("FgMode",1);
                string name=id>0 && id<Generation.Modes.Length ? Metric("Generation",Generation.Modes[id]) : T("statusUnknown");
                string result=row.ContainsKey("FgAttempt") && !row.On("FgAttempt")?"fgSkipped":
                    row.On("OptiLoaded")?"fgLoaded":!row.On("FgReported")?"fgNoResult":
                    id==2?"fgSubmitted":Generation.Xe(id)?"fgShown":"fgResult";
                text+="\n"+name+" · "+T(result);
                int active=row.Number("DlssActive"),limit=row.Number("DlssLimit");
                if(active>=2 && active<=6 && limit>=2 && limit<=6)
                    text+="\n"+T("fgRuntimeRate",active,limit);
            }
            if(row.Number("WarmMs",-1)>=0)text+="\n"+T("warmCost",Num(row,"WarmMs"));
            if(row.On("Incomplete"))text+="\n"+T("observerMissing");
            else if(row.Number("ObserverFrames")>0)text+="\n"+T("observeCost",Num(row,"ObserverFrames"),Num(row,"ObserverMeanNs",1000));
            if(row.On("Fallback"))text+="\n"+T("fallbackHelp");
            else if(row.On("ModeUnknown") || row.On("Incomplete"))text+="\n"+T("modePending");
            return text;
        }
        string Details(Bag row)
        {
            string n(string key) => row.Number(key)==0 && (key=="PeakCard" || key=="RenderW" || key=="RenderH" || key=="OutputW" || key=="OutputH")?"—":Num(row,key);
            return T("sessionDetails",Num(row,"Duration",1000),Num(row,"StartMs",1000),n("Frames"),
                Num(row,"P99Us",1000),Num(row,"WorstUs",1000),n("PeakRam"),n("PeakCard"),n("Waits"),n("WorstWait"),
                n("Pressure"),n("RenderW"),n("RenderH"),n("OutputW"),n("OutputH"),n("Cap"),n("MaxPrep"))
                +(row.Number("PeakWorkingSetMiB")>0?"\n"+T("peakResident",n("PeakWorkingSetMiB"),
                    T(row.On("DecodeCacheOff")?"value.off":row.On("DecodeRepeat")?"value.repeat":"value.auto"),Metric("Texture",row.Get("TextureLevel"))):"")
                +(row.Number("LeanPreload")>0?"\n"+Label("LeanPreload")+" · "+T(row.Number("LeanPreload")==4?"value.predictive":row.Number("LeanPreload")==3?"value.adaptive":row.Number("LeanPreload")==2?"value.recent":"value.1"):"")
                +(row.Number("MinFreeRam",-1)>=0 && row.Number("MinFreeCommit",-1)>=0 ?
                     "\n"+T("minFree",Num(row,"MinFreeRam"),Num(row,"MinFreeCommit")):"")
                +(row.Number("GpuWaitOpen")+row.Number("GpuWaitEnded")>0?
                    "\n"+T("gpuWaitDetail",n("GpuWaitEnded"),n("GpuWaitMaxMs"),n("GpuWaitOpen")):"")
                +(row.Number("GpuWaitFault")==1?"\n"+T("gpuWaitFault"):"")
                +(row.Number("Freezes")>0?"\n"+T("freezeDetail",n("Freezes"),n("FreezeMaxMs")):"")
                +new DeliveryCoverage(row,lang,false).Detail
                +new DeliveryCoverage(row,lang,true).Detail
                +"\n"+T(row.On("FgRequested")?"fgDisplayNA":"displayNA")+(row.On("Assist")?"":"\n"+T(row.On("Observer")?"observed":"fixed"))+ModeReport(row)+Session.DeviceCodes(row)+
                (row.On("Unverified")?"\n"+T("notEvaluated"):"");
        }
        void ExportMetrics(IEnumerable<Bag> list)
        {
            var dlg=new SaveFileDialog { Filter="CSV (*.csv)|*.csv", FileName="Chaser-sessions.csv", AddExtension=true };
            if(dlg.ShowDialog(this)!=true)return;
            var rows=new List<string> {string.Join(",",Session.Fields)};
            foreach(var item in list)
            {
                var safe=Session.Numeric(item);
                rows.Add(string.Join(",",Session.Fields.Select(k=>safe.Get(k))));
            }
            Files.Write(dlg.FileName,string.Join("\r\n",rows)+"\r\n");statusOverride=T("exported");Status();
        }
    }
}
