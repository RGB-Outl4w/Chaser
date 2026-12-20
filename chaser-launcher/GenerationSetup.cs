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
            if(draft["Generation"]=="opti")hint+="\n"+T("fgThirdParty");
            return Line(T("fgRequirements"),hint,Act(T("fgCheck"),()=>SetupGeneration(false)));
        }

        async void SetupGeneration(bool upscaleOnly)
        {
            if(busy || scanning || playing || modal)return;
            busy=true;Status();
            try
            {
                while(true)
                {
                    Component missing=await Task.Run(()=>upscaleOnly ?
                        (Generation.Amd.Verified(store.User)?null:Generation.Amd) : MissingComponent(draft));
                    if(missing==null){Tell(T("fgReady"),T("fgVerified"));return;}
                    if(Directory.Exists(Path.Combine(store.User,missing.Folder)))
                    {
                        Tell(missing.Version,T("fgExisting")+"\n\n"+@"User\"+missing.Folder+"\n"+missing.Names);
                        return;
                    }
                    string bundle=missing.Bundled(store.Root);
                    if(bundle!=null)
                    {
                        if(!Confirm(missing.Version,T("fgBundled",missing.Folder)+"\n\n"+missing.Names,T("fgUseLocal")))return;
                        await Task.Run(()=>missing.Import(store.User,bundle));
                        continue;
                    }
                    Button site=null;
                    site=Act(T("fgWebsite"),()=>{
                        try {Process.Start(new ProcessStartInfo(missing.Url){UseShellExecute=true});}
                        catch(Exception){site.Content=T("fgBrowserFailed");}
                    });
                    if(!Dialog(missing.Version,T("fgImport",missing.Source,missing.Folder)+"\n\n"+missing.Names,
                        T("fgChoose"),site))return;
                    string source=Folder(missing.Version+" · "+missing.Source);
                    if(source==null)return;
                    await Task.Run(()=>missing.Import(store.User,source));
                }
            }
            catch(Exception e){Explain(e);}
            finally{busy=false;Status();}
        }
    }
}
