using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Chaser
{
    internal static partial class Checks
    {
        static void UniversalChecks()
        {
            string root=Path.Combine(Output,"universal-"+Files.Id());
            var s=Fresh(root);
            Check(Universal.Selected(s.Saved)=="Balanced" && !Generation.Requested(s.Saved),
                "only a fresh installation starts on universal Balanced");
            string old=s.InstanceId;
            s.NewInstance("Second");
            Check(Universal.Selected(s.Saved)=="","a later instance receives no first-launch marker");
            s.SelectInstance(old);
            string existing=Path.Combine(Output,"existing-"+Files.Id());
            Directory.CreateDirectory(Path.Combine(existing,"User"));
            Check(Universal.Selected(Fresh(existing).Saved)=="","existing User without launcher state is not a new install");
            var sample=Profiles.Defaults();
            sample["Name"]="Studio";sample["Output"]="1680x1050";sample["Vsync"]="1";
            sample["Mode"]="borderless";sample["Generation"]="3x";sample["Texture"]="2";
            sample["Layout"]="Stock";sample["Panel"]="1";sample["Cache"]="4";sample["Skip"]="0";
            sample["bind.Hybrid.A"]="Q";sample["bind.Stock.A"]="U";sample["Future.Preference"]="keep";
            foreach(string kind in new[]{"Headroom","Balanced","Selective"})
            foreach(char x in new[]{'x','×'})
            {
                var saved=sample.Copy();saved["Name"]="RTX 5060 "+kind+" 3"+x;
                Check(Universal.Optimized(saved),"recognize exact existing "+kind+" 3"+x);
                saved["Generation"]="off";
                Check(!Universal.Optimized(saved),"name alone does not grant optimization "+kind+" 3"+x);
            }
            var similar=sample.Copy();similar["Name"]="RTX 5060 Headroom 3x custom";
            Check(!Universal.Optimized(similar),"never relabel partial name matches");
            s.Save(sample);
            string source=s.ProfileId,original=Files.Hash(s.ProfileFile);
            s=new Store(root,"ru");
            Check(s.ProfileId==source && s.Saved.Same(sample) && Universal.Selected(s.Saved)=="",
                "existing active profile, locale and unknown preferences survive reload");
            var adapters=new[]{
                new Gpu{Name="RTX 5070",Vendor=0x10de,Shader=0x66,Dxr=11,Vram=12*Space.GiB,Supported=true},
                new Gpu{Name="RTX 2060",Vendor=0x10de,Shader=0x66,Dxr=11,Vram=6*Space.GiB,Supported=true},
                new Gpu{Name="Radeon",Vendor=0x1002,Shader=0x66,Dxr=11,Vram=8*Space.GiB,Supported=true},
                new Gpu{Name="Arc",Vendor=0x8086,Shader=0x66,Dxr=10,Vram=8*Space.GiB,Supported=true},
                new Gpu{Name="Integrated",Vendor=0x8086,Shader=0x66,Dxr=11,Uma=1,Supported=true},
                new Gpu{Name="Unsupported RTX",Vendor=0x10de,Shader=0x65,Dxr=11,Vram=12*Space.GiB,Supported=true},
                new Gpu{Name="Disabled",Vendor=0x1002,Shader=0x66,Dxr=11,Vram=12*Space.GiB},null
            };
            foreach(var gpu in adapters)
            {
                string name=gpu?.Name??"Missing";
                var policy=new Hardware{Avx2=true,AvailableRam=16*Space.GiB,Commit=32*Space.GiB};
                bool supported=Universal.Capable(gpu);
                var choices=Profiles.Presets.Select(x=>Universal.Choose(sample,x,gpu)).ToArray();
                for(int i=0;i<choices.Length;i++)
                {
                    var p=choices[i];string tier=Profiles.Presets[i],test=name+" "+tier+" ";
                    Profiles.Validate(p);
                    Check(Universal.Selected(p)==tier && Profiles.Classify(p)==tier &&
                        Universal.Effective(p,gpu)==supported &&
                        policy.Problem(gpu,p)==(supported?"":"noDevice"),test+"capabilities and selection");
                    Check(p["Generation"]=="off" && p["Cap"]=="30" && !Experiments.Active(p) &&
                        p["Upscaler"]==(supported && gpu.Rtx?"dlss":"off") &&
                        p["Reflex"]==(supported && gpu.Rtx?"on":"off") &&
                        p["Ray"]==(i!=0 && (gpu==adapters[0] || gpu==adapters[2])?"hardware":"off") &&
                        p["Texture"]==(i==0?"1":"0") && p.On("Aniso")== (i==2),test+"effective settings");
                    Check(new[]{"Output","Vsync","Mode","Layout","Panel","Cache","Skip","bind.Hybrid.A","bind.Stock.A","Future.Preference"}
                        .All(k=>p[k]==sample[k]) && Universal.Resolve(p,gpu).Same(p),test+"preferences and bindings");
                    var fallback=Universal.Resolve(p,adapters[4]);
                    Check(fallback["Ray"]=="off" && fallback["Upscaler"]=="off" &&
                        Universal.Resolve(fallback,gpu).Same(p),test+"reversible adapter fallback");
                }
            }
            var legacy=Profiles.Defaults();legacy["Name"]="01";
            var explicitChoice=Universal.Original(legacy,"Balanced",adapters[0]);
            Check(Universal.OriginalTier(legacy,adapters[0])=="Custom" &&
                Universal.OriginalTier(explicitChoice,adapters[0])=="Balanced" &&
                Universal.Selected(explicitChoice)=="","existing 01 remains custom until explicit selection");
            var limited=sample.Copy();limited["Card"]="4096";
            var capped=Universal.Choose(limited,"Quality",adapters[0]);
            Check(capped["Ray"]=="off" && capped["Card"]=="4096" && capped["Texture"]=="0","honor manual card limits");
            var hdr=sample.Copy();hdr["Hdr"]="1";
            var h=new Hardware{Avx2=true,AvailableRam=20*Space.GiB,Commit=40*Space.GiB};
            Check(h.Problem(adapters[0],Universal.Choose(hdr,"Balanced",adapters[0]))=="noHdr","do not mask HDR incompatibility");
            var tiered=Universal.Choose(s.Saved,"Balanced",adapters[0]);
            s.SaveChoice(tiered,"Universal");
            string separate=s.ProfileId;
            Check(source!=separate && s.ReadProfile(source).Same(sample),"built-in selection preserves saved profile");
            foreach(string tier in Profiles.Presets)
            {
                s.SaveChoice(Universal.Choose(s.Saved,tier,adapters[0]),"Universal");
                s=new Store(root,"ru");
                Check(s.ProfileId==separate && Universal.Selected(s.Saved)==tier && s.ProfileList().Count==2,
                    tier+" save and reload reuse one new profile");
                string saved=Files.Hash(s.ProfileFile);
                var plan=Runtime.Plan(s,adapters[4],null,false).EnvironmentVariables;
                Check(plan["LARP_UPSCALER"]=="off" && plan["LARP_RT"]=="off" && plan["LARP_UPSCALER_SCALE"]==null &&
                    Files.Hash(s.ProfileFile)==saved && s.Saved["Upscaler"]=="dlss",tier+" dry validation resolves without rewriting");
            }
            Check(Universal.Selected(Profiles.Import(Profiles.Export(s.Saved)))=="","imported values never gain first-run behavior");
            var edit=s.Saved.Copy();edit["Generation"]="3x";
            Check(Universal.Selected(edit)=="" && Universal.Resolve(edit,adapters[4]).Same(edit),
                "explicit hardware choice cannot be rewritten or inherit universal validation");
            s.SaveChoice(edit,"Universal");
            Check(s.ProfileId==separate && Universal.Selected(s.Saved)=="","custom edit demotes selection in place");
            s.SelectProfile(source);
            Check(Files.Hash(s.ProfileFile)==original,"original profile bytes unchanged");
            s.SaveChoice(Universal.Original(s.Saved,"Balanced",adapters[0]),"Original");
            Check(s.ProfileId!=source && s.ReadProfile(source).Same(sample) &&
                Universal.OriginalTier(s.Saved,adapters[0])=="Balanced","original 1080p recipe also preserves the source");
        }
    }

    internal sealed partial class Shell
    {
        internal void VerifyUniversal()
        {
            loaded=true;
            hw=new Hardware{Avx2=true,AvailableRam=20*Space.GiB,Commit=32*Space.GiB,Width=1920,Height=1080};
            hw.Parse("gpu|17|4318|11525|8589934592|7340032000|0|1|12|102|1|NVIDIA RTX 5070");
            hw.Parse("gpu|9|4098|5710|512000000|18000000000|1|1|0|102|0|Radeon");
            void Layout()
            {
                var root=(FrameworkElement)Content;
                root.Measure(new Size(1160,728));root.Arrange(new Rect(0,0,1160,728));
                root.UpdateLayout();Pump();
            }
            string baseline=store.ProfileId;
            var optimized=Profiles.Defaults();optimized["Generation"]="3x";
            store.Duplicate(optimized,"RTX 5060 Headroom 3×");string adapted=store.ProfileId;
            var arbitrary=optimized.Copy();
            store.Duplicate(arbitrary,"My Headroom 3× custom");string personal=store.ProfileId;
            store.SelectProfile(baseline);draft=store.Saved.Copy();
            foreach(string code in new[]{"en","ru"})
            {
                lang.Load(code);problem=hardwareProblem="";
                BuildShell();Navigate("Presets");
                void PickId(string field,string id)
                {
                    Layout();var picker=FindField(switcher,T(field));
                    picker.SelectedItem=picker.Items.Cast<Item>().Single(x=>x.Id==id);Pump();
                }
                string Chosen(){Layout();return Descendants<Button>(switcher)
                    .Where(b=>AutomationProperties.GetItemStatus(b)==T("selected")).Select(AutomationProperties.GetName).SingleOrDefault();}
                foreach(string key in Profiles.Presets)
                {
                    StageChoice(Universal.Choose(draft,key,Gpu));
                    Checks.Check(Chosen()==T("tier."+key) && HardwareNotice(draft)=="" && !Generation.Requested(draft),
                        code+" selected "+key+" without reference warning on different RTX");
                    Save();
                    Checks.Check(!Dirty && Universal.Selected(store.Saved)==key && store.ProfileId==baseline,code+" save "+key);
                }
                Layout();
                var menu=FindField(switcher,T("home.optimized")).Items.Cast<Item>().ToList();
                Checks.Check(menu.Any(x=>x.Id==adapted && x.Name=="RTX 5060 Headroom 3×") && !menu.Any(x=>x.Id==personal),
                    code+" distinguish saved optimized from arbitrary 3x");
                PickId("home.optimized",adapted);
                Checks.Check(store.ProfileId==adapted && draft["Generation"]=="3x" && Chosen()==null &&
                    HardwareNotice(draft)==T("customExplain"),code+" optimized selection retains real warning");
                PickId("profile",personal);
                Checks.Check(store.ProfileId==personal && !Dirty && Chosen()==null,code+" direct saved profile selection");
                StageChoice(Universal.Choose(draft,"Balanced",Gpu));Layout();
                Checks.Check(Dirty && FindField(switcher,T("profile"))!=null &&
                    Descendants<Button>(pane).Any(b=>AutomationProperties.GetName(b)==T("save")) &&
                    Descendants<Button>(pane).Any(b=>AutomationProperties.GetName(b)==T("undo")) &&
                    Universal.Separate(store.Saved,draft),code+" separate draft provides Save and Undo on Home");
                Revert();
                Checks.Check(!Dirty && store.ProfileId==personal && draft["Generation"]=="3x",code+" undo restores saved 3x");
                store.Install["Adapter"]=hw.Adapters[1].Key;
                hardwareProblem=problem=hw.Problem(Gpu,draft);Render();
                Checks.Check(problem=="noDlss" && status.Text==T("noDlss"),code+" explicit unsupported choice remains blocked");
                PickId("profile",baseline);
                Checks.Check(status.Text==T("ready") && !Dirty && draft["Upscaler"]=="off" && draft["Ray"]=="off" &&
                    Chosen()==T("tier.Quality") && HardwareNotice(draft)=="",code+" compatible fallback clears stale status");
                Gpu.MeshShaders=false;
                Checks.Check(HardwareNotice(draft)==T("meshWarning"),code+" mesh warning retained");
                Gpu.MeshShaders=true;Change("Texture","2");
                Checks.Check(Chosen()==null && HardwareNotice(draft)==T("customExplain"),code+" edited preset becomes custom");
                Revert();
                Checks.Check(Chosen()==T("tier.Quality") && !Dirty,code+" undo restores universal choice");
                store.Install["Adapter"]="auto";Render();
                Checks.Check(draft["Upscaler"]=="dlss" && draft["Ray"]=="hardware" && !Dirty,code+" original capabilities restored");
            }
        }
    }
}
