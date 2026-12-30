using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    internal sealed partial class Shell
    {
        Component MissingComponent(Bag profile) =>
            Generation.Required(profile).FirstOrDefault(c=>!c.Verified(store.User));

        FrameworkElement GenerationHelp()
        {
            string reason=Generation.Reason(Gpu,draft);
            if(reason=="fgRtx" || reason=="fgNvidiaOnly" || reason=="fgMultiOnly" || reason=="fgArcOnly" || reason=="noDevice")
                return Line(T("fgRequirements"),T(reason),Text(T("unavailable"),14,Amber,true,true));
            if(reason!="")
                return Line(T("fgRequirements"),T(reason),Act(T("fgAdjust"),()=>
                    Preview(Generation.Compatible(Gpu,draft),T("fgAdjust"),T("fgAdjustHint"))));
            string hint=string.Join(" + ",Generation.Required(draft).Select(c=>c.Version));
            if(Generation.Xe(Generation.Id(draft)))hint+="\n"+T("fgXeLL");
            if(draft["Generation"]=="5x" || draft["Generation"]=="6x")hint+="\n"+T("fgHighRate");
            if(draft["Generation"]=="opti")hint+="\n"+T("fgThirdParty");
            return Line(T("fgRequirements"),hint,Act(T("fgCheck"),()=>SetupGeneration(false)));
        }

        async void SetupGeneration(bool upscaleOnly)
        {
            if(busy || scanning || playing || modal)return;
            var selected=draft.Copy();
            // The separate "FSR upscaling" button only needs the AMD runtime.
            string reason=upscaleOnly?"":Generation.SetupReason(Gpu,selected);
            if(reason!=""){Tell(T("fgRequirements"),T(reason));return;}
            busy=true;Status();
            try
            {
                while(true)
                {
                    Component missing=await Task.Run(()=>upscaleOnly ?
                        (Generation.Amd.Verified(store.User)?null:Generation.Amd) : MissingComponent(selected));
                    if(missing==null){Tell(T("fgReady"),T("fgVerified"));return;}
                    if(!await OfferComponent(missing))return;
                }
            }
            catch(Exception e){Explain(e);}
            finally{busy=false;Status();}
        }
    }
}
