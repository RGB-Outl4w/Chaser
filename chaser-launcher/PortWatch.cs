using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    // One exact tester contract. The normal resolution list and unmarked
    // portable profiles keep their original bounds. No adapter substitution.
    internal static class PortWatch
    {
        internal const string Output="3840x2160";
        const string Key="PortWatchMode", Previous="BeforeTestOutput", Window="BeforeTestMode";
        internal static bool Metadata(string key)=>string.Equals(key,Key,StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key,Previous,StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key,Window,StringComparison.OrdinalIgnoreCase);
        internal static bool Marked(Bag p)=>p.ContainsKey(Key);
        static bool Supported(string id)=>id=="dlss" || id=="fsr" || id=="off";
        internal static bool Active(Bag p)
        {
            string id=p.Get(Key);
            return Supported(id) && p.Get("Upscaler")==id && p.Get("Output")==Output &&
                p.Get("Scale")=="quality" && p.Get("Mode")=="borderless" &&
                p.Get("Ray")=="hardware" && p.Get("Generation")=="off" &&
                p.Get("Warp")=="0" && p.Get("Reconstruct")=="0" && p.Get("RawReflections")=="0" &&
                p.Get("DriverCache")=="off" && p.Get("Background")=="0" && p.Get("GpuTrial")=="off" &&
                Profiles.Options.Single(o=>o.Key=="Output").Values.Contains(p.Get(Previous)) &&
                Profiles.Options.Single(o=>o.Key=="Mode").Values.Contains(p.Get(Window));
        }
        internal static Bag Choose(Bag source,string id,Gpu gpu)
        {
            if(!Supported(id))throw new InvalidDataException("invalidProfile");
            var p=source.Copy();
            Universal.Clear(p);
            p.Remove("OriginalPreset");
            if(!Marked(source))
            {
                p[Previous]=source["Output"];
                p[Window]=source["Mode"];
            }
            p[Key]=p["Upscaler"]=id;
            p["Output"]=Output;
            p["Mode"]="borderless";
            p["Scale"]="quality";
            p["Ray"]="hardware";
            p["Generation"]=p["DriverCache"]=p["GpuTrial"]="off";
            p["Warp"]=p["Reconstruct"]=p["RawReflections"]=p["Background"]="0";
            if(gpu==null || !gpu.Rtx)p["Reflex"]="off";
            return p;
        }
        internal static void Leave(Bag b)
        {
            if(!Marked(b))return;
            if(b.Get("Output")==Output)b["Output"]=b[Previous];
            if(b.Get("Mode")=="borderless")b["Mode"]=b[Window];
            b.Remove(Key);b.Remove(Previous);b.Remove(Window);
        }
        internal static string Adapter(Gpu g,string id)
        {
            if(!Universal.Capable(g))return "noDevice";
            if(g.Dxr<11)return "pwRt";
            if(id=="dlss" && !g.Rtx)return "pwRtx";
            return "";
        }
        internal static string Reason(Hardware hw,Gpu g,Bag p,bool fsr)
        {
            if(!Active(p))return "invalidProfile";
            string issue=Adapter(g,p["Upscaler"]);
            if(issue!="")return issue;
            if(hw==null || !hw.TestDisplay)return "pwDisplay";
            if(p["Upscaler"]=="fsr" && !fsr)return "pwFsrFiles";
            return hw.Problem(g,p);
        }
        // Only a first-frame evaluation identifies the actual SDK rectangle.
        // TAAU and allocation maxima alone are not dimension evidence.
        internal static bool TargetSize(Bag row)=>row.Get("RenderW")=="2560" && row.Get("RenderH")=="1440" &&
            row.Get("OutputW")=="3840" && row.Get("OutputH")=="2160";
        internal static bool Observed(Bag p,Bag row)
        {
            return Active(p) && row.On("Clean") && !row.On("Unverified") && !row.On("Fallback") && row.Number("Frames")>0 &&
                row.On("Dlss")!=row.On("FsrEvaluated") &&
                ((p["Upscaler"]=="dlss" && row.On("Dlss")) ||
                 (p["Upscaler"]=="fsr" && row.On("FsrEvaluated"))) &&
                new[]{"RenderW","RenderH","OutputW","OutputH"}.All(k=>row.Number(k)>0);
        }
    }

    internal sealed partial class Shell
    {
        string TestLabel(string id)=>T("pw."+id);
        string PortWatchIntro()=>T("pw.spec")+"\n"+T("pw.manual");
        string TestInstructions()=>T("pw.driver")+"\n\n"+T("pw.evidence");
        FrameworkElement PortWatchChoices(bool fsr,Action<string> choose)
        {
            var panel=V();
            foreach(string id in new[]{"dlss","fsr","off","xess"})
            {
                string reason=id=="xess"?"pw.xessMissing":
                    PortWatch.Reason(hw,Gpu,PortWatch.Choose(draft,id,Gpu),fsr);
                string info=T(reason!=""?reason:id=="off"?"pw.gameScale":"pw.sdkScale");
                string label=TestLabel(id);
                var select=Act(T("pw.select"),()=>choose(id));
                select.IsEnabled=reason=="";
                AutomationProperties.SetName(select,T("pw.select")+" · "+label);
                panel.Children.Add(Line(label,info,select,112));
            }
            return Box(panel,Surface,0);
        }

        async Task OpenPortWatch()
        {
            if(busy || scanning || modal || playing)return;
            bool fsr;
            busy=true;Status();
            try
            {
                fsr=await Task.Run(()=>Generation.Amd.Verified(store.User));
                hw?.Screen(store.Install.Get("Display"));
            }
            finally {busy=false;Status();}
            string picked="";
            var panel=PortWatchChoices(fsr,id=>{picked=id;dialog.DialogResult=true;});
            Dialog("PortWatch",PortWatchIntro(),T("cancel"),panel,false,true);
            if(picked=="")return;
            var proposal=PortWatch.Choose(draft,picked,Gpu);
            if(proposal.Same(draft))return;
            Preview(proposal,"PortWatch · "+TestLabel(picked),T("pw.preview")+
                (PortWatch.Marked(store.Saved)?"":"\n"+T("home.separate")));
        }

        bool CheckTester(Bag p)=>!PortWatch.Active(p) ||
            Confirm("PortWatch · "+TestLabel(p["Upscaler"]),T("pw.spec")+"\n\n"+
                (p["Upscaler"]=="off"?T("pw.gameScale")+"\n\n":"")+TestInstructions(),T("pw.checked"));

        string TestDimensions(Bag p,Bag row)
        {
            if(p["Upscaler"]=="off")return T(row.On("Dlss") || row.On("FsrEvaluated")?"pw.unknown":"pw.gameScale");
            if(!PortWatch.Observed(p,row))return T("pw.unknown");
            return EvaluatedSize(row);
        }
        string EvaluatedSize(Bag row)
        {
            bool exact=PortWatch.TargetSize(row);
            return T("pw.actual",row.Get("RenderW"),row.Get("RenderH"),row.Get("OutputW"),row.Get("OutputH"))+
                "\n"+T(exact?"pw.review":"pw.mismatch");
        }
    }
}
