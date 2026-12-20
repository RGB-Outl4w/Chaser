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
    internal sealed partial class Shell
    {
        FrameworkElement Choice(Option o,Bag bindings=null)
        {
            string key=o.Key, reason=o.Reason(draft);
            var active=bindings ?? draft;
            string current=active.Get(key);
            var values=o.Values.Contains(current)?o.Values:o.Values.Concat(new[]{current});
            if(key=="Generation")values=values.Where(s=>s==current ||
                ((s!="3x" && s!="4x" || Generation.Multi(Gpu)) && (s!="xess3" && s!="xess4" || Generation.Arc(Gpu))));
            if(key=="Scale" && draft.Get("Upscaler")=="fsr")values=values.Where(s=>s!="native");
            var field=Pick(Label(key),values.Select(s=>new Item(s,Metric(key,s))),current,v=>{
                if(bindings==null)Change(key,v);
                else { undo=draft.Copy(); Profiles.SetBinding(draft,key,v); Render(true); }
            });
            field.IsEnabled=reason=="";
            var saved=bindings==null?store.Saved:Profiles.Map(store.Saved);
            string hint=reason==""?T("hint."+key):T(reason);
            if(key=="Workers" && current=="warm" && !draft.On("FullPrecompile"))hint=T("needsFull");
            if(key=="GpuTrial" || key=="Adaptive")
            {
                string problem=Experiments.Reason(Gpu,draft);
                if(problem!="" && current!="off")hint=T(problem);
                else if(key=="GpuTrial" && current!="off")hint=T("trial."+current);
                else if(current=="assist")hint=T("trial.assist");
            }
            if(key=="Model" && reason=="" && Generation.OlderRtx(Gpu))hint=T("fgModelK");
            if(current!=saved.Get(key))hint+="   ·   "+T("was",Metric(key,saved.Get(key)));
            bool costly=(key=="Output" && draft["Output"].StartsWith("2560")) ||
                (key=="Scale" && (current=="native" || current=="ultra")) || (key=="Ray" && current=="hardware") ||
                (key=="Texture" && current=="0");
            return Line(Label(key),hint,field,226,costly);
        }
        FrameworkElement Advanced()
        {
            string[] groups={"screen","image","latency","tuning","lab","world"};
            var sections=new Dictionary<string,FrameworkElement>();
            var row=Cols(-1,260);
            row.Place(Text(T("restart"),14,Muted,false,true).Gap(0,0,12));
            var stack=V(Toolbar(),row.Gap(0,0,0,15),Fit());
            var scroll=Scroll(stack.Gap(0,3,11,14));
            ComboBox jump=null;
            var links=new[]{new Item("",T("jumpTo"))}.Concat(groups.Select(k=>new Item(k,T("section."+k))));
            jump=Pick(T("jumpTo"),links,"",key=>{
                if(!sections.TryGetValue(key,out var target))return;
                jump.SelectedIndex=0;
                scroll.ScrollToVerticalOffset(target.TranslatePoint(new Point(),stack).Y);
                target.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
            });
            row.Place(jump,1);
            foreach(string key in groups)
            {
                var entries=new List<UIElement>();
                foreach(var option in Profiles.Options.Where(o=>o.Group==key))
                {
                    if(option.Key=="WarpReach" && !draft.On("Warp"))continue;
                    entries.Add(Choice(option));
                    if(option.Key=="Reconstruct" && Generation.Extra(draft).Any())
                    {
                        string reason=Generation.ExtraReason(Gpu,draft);
                        entries.Add(Line(T("extraSetup"),reason==""?string.Join(" + ",Generation.Extra(draft).Select(c=>c.Version)):T(reason),
                            Act(T("fgCheck"),()=>SetupGeneration(false))));
                    }
                    if(option.Key=="Generation" && Generation.Requested(draft))entries.Add(GenerationHelp());
                    if(option.Key=="Upscaler" && draft["Upscaler"]=="fsr")
                        entries.Add(Line(Generation.Amd.Version,T("fsrHelp"),Act(T("fgCheck"),()=>SetupGeneration(true))));
                }
                if (key=="screen")
                {
                    entries.Insert(0,Line(T("adapter"),T("adapterHint"),AdapterPicker()));
                    entries.Insert(1,Line(T("monitor"),T("monitorHint"),Text(DisplayLabel(),14,Ink,true,true)));
                }
                if(key=="tuning")
                {
                    bool full=draft.On("FullPrecompile");
                    entries.Insert(0,Line(T("warmup"),T(full?"hint.FullPrecompile":"warmHint"),
                        Text(T(full?"fullWarmup":"hybrid"),14,Amber,true,true)));
                    entries.Add(Line(T("memoryGuard"),T("guardHint"),Text(T("managed"),14,Muted,true)));
                }
                sections[key]=Section(T("section."+key),entries.ToArray());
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
                return Box(Line(T("adapter"),T(issue),Act(T("fgAdjust"),()=>
                    Preview(Hardware.ForAdapter(Gpu,draft),T("adapter"),T("fgAdjustHint")))),pad:0).Gap(0,0,0,18);
            long budget=Hardware.BudgetMiB(Gpu,draft);
            int estimate=Hardware.Estimate(Gpu,draft);
            bool known=estimate>=0 && budget>0;
            string value=known?T("fitValue",estimate,budget):T("noEstimate");
            var header=Cols(-1,0);
            header.Place(Text(T("fit"),16,Ink,true));
            header.Place(Text(value,15,known&&estimate>budget?Amber:Muted,true),1);
            var fit=new Grid { Height=7 };
            fit.Place(Box(null,"#303D53",0,4,"#303D53"));
            if(known)
            {
                string color=estimate*100>budget*95?Amber:Green;
                var bar=Box(null,color,0,4,color);bar.HorizontalAlignment=HorizontalAlignment.Left;
                fit.Place(bar);
                fit.SizeChanged+=(s,e)=>bar.Width=fit.ActualWidth*Math.Min(1,estimate/(double)budget);
            }
            var tail=Cols(-1,0);
            tail.Place(Text(T(known?"fitHint":"fitUnknownHint"),13,Muted,false,true).Gap(0,0,12));
            var trim=Act(T("trim"),()=>Preview(Profiles.Trim(draft),T("trim"),T("trimExplain")));
            trim.IsEnabled=known && !Profiles.Trim(draft).Same(draft);
            tail.Place(trim,1);
            return Box(V(header,fit.Gap(0,12,0,12),tail)).Gap(0,0,0,18);
        }
        void RestoreDefaults() => Preview(store.Overlay(draft,Profiles.Defaults()),T("restore"),T("restoreHint"));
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
        static string Num(Bag item,string key,double divisor=1,string suffix="")
        {
            int v=item.Number(key,-1);
            return v<0?"—":(v/divisor).ToString(divisor==1?"0":"0.00")+suffix;
        }
        FrameworkElement Performance()
        {
            var stack=V(SpaceView(),Fit());
            var recent=Session.Recent(store.Metrics);
            if (recent.Count==0)
            {
                stack.Children.Add(Box(V(Text(T("noSessions"),19,Ink,true),Text(T("sessionHint"),14,Muted,false,true).Gap(0,6))));
            }
            else
            {
                var latest=recent[0];
                int avg=latest.Number("AverageUs");
                var top=Cols(-1,-1,-1,-1);
                string[] tags={"average","tail","hitches","peak"};
                string[] values={avg>0?(1000000.0/avg).ToString("0.00")+" FPS":"—",
                    latest.Number("Frames")>0?Num(latest,"P99Us",1000," ms"):"—",Num(latest,"Over50"),
                    latest.Number("PeakCard")>0?Num(latest,"PeakCard",1," MiB"):"—"};
                for(int i=0;i<4;i++) top.Place(Box(V(Text(T(tags[i]),13,Muted,false,true),Text(values[i],21,Ink,true).Gap(0,5)),Surface,12).Gap(0,0,i<3?8:0),i);
                stack.Children.Add(top);
                stack.Children.Add(Text(T("counterHint"),13,Muted,false,true).Gap(0,9,0,13));
                var rows=new List<UIElement>();
                foreach(var current in recent.Take(10))
                {
                    var r=current;
                    var tier=r.Number("Tier",-1);
                    string name=tier>=0 && tier<3?T("tier."+Profiles.Presets[tier]):T("tier.Custom");
                    if(DateTime.TryParseExact(r.Get("Time"),"yyyyMMdd-HHmmss-fff",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date))
                        name=date.ToLocalTime().ToString("dd MMM  HH:mm")+"   ·   "+name;
                    var line=T("sessionLine",Num(r,"P99Us",1000),Num(r,"Waits"),Num(r,"WorstWait"),Num(r,"Pressure"));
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
            return Scroll(stack.Gap(0,4,11,10));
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
