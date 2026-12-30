using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using static Chaser.Design;

namespace Chaser
{
    internal sealed partial class Shell
    {
        string Label(string key) => T("option."+key);
        string Metric(string key,string value)
        {
            if (key=="Generation" && value!="off")return T("fg."+value);
            if(key=="Throttle" && value!="0")return value+" ms";
            if(key=="WarpReach")return value+"°";
            if(key=="KeptMips")return value=="cold"?T("coldMips"):value+" MiB";
            if(key=="MipBias" && (value=="auto" || value=="auto-soft" || value=="default"))return T("mip."+value);
            if(key=="Dred" && value=="hw")return T("dredHw");
            if((key=="WalkScale" || key=="DrawScale" || key=="CrowdDensity" || key=="TrafficDensity") && value!="auto")
                return (decimal.Parse(value,System.Globalization.CultureInfo.InvariantCulture)*100).ToString("0")+" %";
            if(key=="Tint" && value!="auto")return value+" %";
            if(key=="Meters")return T("meters."+value);
            if(key=="RrGaps")return T("gap."+value);
            if((key=="Pacing" || key=="PanelKey" || key=="Surface" || key=="Aniso" ||
                key=="FullDetail" || key=="Tint") && value=="auto")return T("ownedByGame");
            if(key=="SonyInput" && value=="native")return T("controllerNative");
            if (key=="Scale")return T("scale."+value);
            if (key=="DrivingDetail")return T("drivingDetail."+value);
            if (key=="Texture")return T("texture."+value);
            if (key=="Layout")return T("layout."+value);
            if (key=="Output")return value.Replace("x"," × ");
            if (key=="Dead" || key=="Vibration")return value+" %";
            if (key=="Cache")return value+" GiB";
            if ((key=="Stream" || key=="Card") && value!="auto")return value+" MiB";
            if ((key=="White" || key=="Nits") && value!="auto")return value+" "+T("nits");
            if (key=="Cap")return value+" FPS";
            if ((key=="Workers" && value!="warm") || key=="Sensitivity" || key=="AimSensitivity" || (key=="Sharpen" && value!="auto") || (key=="Model" && value!="auto"))return value;
            if (key=="SprintMode")return T("sprint."+value);
            string tag="value."+value;
            return T(tag)==tag?value:T(tag);
        }
        Border Landscape()
        {
            // Crop the supplied landscape independently of the instrument
            // panel. The angled edge leaves the road and setting sun visible.
            var scene=new Grid{ClipToBounds=true,IsHitTestVisible=false};
            scene.Background=new ImageBrush(art) {Stretch=Stretch.UniformToFill,
                AlignmentX=AlignmentX.Right,AlignmentY=AlignmentY.Center};
            void Slice(string path,string color)
            {
                scene.Place(new System.Windows.Shapes.Path{
                    Data=Geometry.Parse(path+" M0,0 M1000,400"),Fill=Paint(color),Stretch=Stretch.Fill,
                    HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch
                });
            }
            Slice("M0,0 H585 L470,400 H0 Z","#6D0D1220");
            Slice("M0,0 H565 L450,400 H0 Z","#990D1220");
            Slice("M0,0 H558 L443,400 H0 Z",Field);
            Slice("M548,35 L550,35 532,98 530,98 Z",Amber);
            return new Border{Child=scene,Background=Paint(Field)};
        }
        FrameworkElement Presets()
        {
            bool tester=PortWatch.Active(draft);
            string selected=Universal.Selected(draft);
            string tier=selected!=""?selected:Universal.OriginalTier(draft,Gpu);
            bool optimized=selected=="" && (tier!="Custom" || (Universal.Optimized(store.Saved) && !Dirty));
            var intro=Text(T(tester?"pw.tester":selected!=""?"home.universal":optimized?"home.optimized":"userProfile").ToUpperInvariant(),13,Amber,true);
            var profile=Text(T("active")+"  "+store.Saved.Get("Name"),15,Ink,true);
            profile.ToolTip=profile.Text;
            var caption=Cols(25,-1,0,0);
            caption.MaxWidth=560;caption.HorizontalAlignment=HorizontalAlignment.Left;
            caption.Place(Icon("Profile",18,Muted));caption.Place(profile,1);
            caption.Place(new Border{Background=Paint(Edge),Width=1,Height=15}.Gap(17,0,17),2);
            caption.Place(intro,3);
            string name=tester?"PortWatch":optimized && tier=="Custom"?draft.Get("Name"):T("tier."+tier);
            var headline=Text(name,optimized && tier=="Custom"?44:lang.Code=="ru"?56:66,Ink,true);
            headline.MaxWidth=590;headline.HorizontalAlignment=HorizontalAlignment.Left;headline.ToolTip=name;
            headline.FontFamily=DisplayFace;headline.FontWeight=FontWeights.Bold;headline.FontStyle=FontStyles.Italic;
            var summary=tester?(draft["Upscaler"]=="off"?T("pw.gameTarget"):T("pw.target",draft["Cap"])):
                Generation.Requested(draft)
                ? T("generatedTarget",draft["Cap"],Metric("Generation",draft["Generation"]))
                : T("nativeTarget",draft["Cap"]);
            string size=Metric("Output",draft["Output"]);
            string up=draft["Upscaler"]=="off"?"TAAU":draft["Scale"]=="native"?"DLAA":
                (draft["Upscaler"]=="fsr"?"FSR ":"DLSS ")+T("scale."+draft["Scale"]);
            if(draft["Upscaler"]=="dlss")up+=" "+Metric("Model",draft["Model"]);
            if(tester)up=TestLabel(draft["Upscaler"]);
            // Size the localized rendering description by its content, including
            // an experimental scale and the selected DLSS model.
            var specs=Cols(134,0,0,0);
            void Spec(int index,string key,string value)
            {
                var cell=V(Text(T(key).ToUpperInvariant(),12,Muted,true),Text(value,16,Ink,true).Gap(0,2));
                if(index==1)cell.MinWidth=150;
                specs.Place(new Border{Child=cell,BorderBrush=Paint(Edge),BorderThickness=new Thickness(index==0?0:1,0,0,0),
                    Padding=new Thickness(index==0?0:16,0,16,0)},index);
            }
            Spec(0,"home.resolution",size);
            Spec(1,"home.rendering",up);
            Spec(2,"home.rays",T(draft["Ray"]=="hardware"?"home.on":"home.off"));
            Spec(3,"home.texture",TextureSummary(draft));
            specs.HorizontalAlignment=HorizontalAlignment.Left;
            var edit=Act(T("customize"),()=>Navigate("Advanced"),false,"Advanced");
            edit.HorizontalAlignment=HorizontalAlignment.Left;edit.Height=42;
            edit.Padding=new Thickness(16,6,16,6);edit.Background=Paint(Surface);
            var actions=H(edit);
            var choices=MorePresets.Choices(Gpu,draft);
            ComboBox more=null;
            if(choices.Count!=0)
            {
                var items=new List<Item>{new Item("",T("morePresets"))};
                foreach(string id in choices.Keys)items.Add(new Item(id,T("more."+id)));
                more=Pick(T("morePresets"),items,"",id=>{
                    if(!choices.TryGetValue(id,out var proposal))return;
                    more.SelectedIndex=0;
                    string hint=id=="proDetail"?"hint.ProDetail":id=="near90"?"near90Hint":id=="ram" || id=="vram"?"about."+id:
                        Generation.Requested(proposal) && proposal["Generation"]==id?"moreFg":
                        id=="assist" || id=="compact" || id=="dxcache"?"trial."+id:
                        id.StartsWith("no") || id.StartsWith("model")?"moreCompare":"moreBase";
                    Preview(proposal,T("more."+id),T(hint)+(id=="fsrQuality"?"\n"+T("fsrPreset"):""));
                });
                more.Width=Dirty?208:270;more.Height=42;
                actions.Children.Add(more.Gap(12,0));
            }
            var test=Act("PortWatch",async()=>await OpenPortWatch(),false,"Monitor");
            test.Height=42;test.ToolTip=T("pw.spec");
            AutomationProperties.SetHelpText(test,T("pw.spec"));
            if(tester)
            {
                test.BorderBrush=Paint(Amber);
                AutomationProperties.SetItemStatus(test,T("selected"));
            }
            var lower=H();
            if(Dirty)
            {
                if(undo!=null)lower.Children.Add(Act(T("undo"),Revert).Gap(0,0,10));
                lower.Children.Add(Act(T("save"),Save,true));
            }
            // Keep the native path uncluttered. Reuse the same verification
            // and consent flow as Advanced, including shared FSR dependencies.
            bool generated=Generation.Requested(draft);
            bool extra=Generation.Extra(draft).Any();
            Button setup=null;
            if(!tester && (generated || extra || draft["Upscaler"]=="fsr"))
            {
                string reason=Generation.SetupReason(Gpu,draft);
                setup=Act(T(reason==""?"fgCheck":"fgRequirements"),()=>{
                    if(reason!=""){Navigate("Advanced");Tell(T("fgRequirements"),T(reason));return;}
                    SetupGeneration(!generated && !extra);
                });
                setup.Height=42;
                setup.Padding=new Thickness(13,6,13,6);
                setup.HorizontalAlignment=HorizontalAlignment.Left;
                if(more!=null)more.Width=210;
                actions.Children.Add(setup.Gap(12));
                lower.Children.Add(test.Gap(Dirty?10:0));
            }
            else
            {
                if(more!=null)more.Width=210;
                actions.Children.Add(test.Gap(12));
            }
            var copy=V(caption,headline.Gap(0,5),Text(summary,19,Muted,true),specs.Gap(0,26),actions.Gap(0,28),
                lower.Children.Count>0?lower.Gap(0,9):null);
            copy.VerticalAlignment=VerticalAlignment.Center;
            switcher.Content=PresetSwitcher(selected);
            return copy.Gap(40,0,24,0);
        }
        string TextureSummary(Bag p)=>T("home.texture."+p["Texture"]);
        void SwitchProfile(string id)
        {
            if(id==store.ProfileId || !Discard()){Render(true);return;}
            store.SelectProfile(id);ResetDraft();
        }

        FrameworkElement PresetSwitcher(string tier)
        {
            var header=Cols(-1,0,0,0,0);
            header.Place(Heading(T("home.presets")));
            // Saved generation profiles retain their own names and IDs. Never
            // synthesize, rename, or activate one on the basis of GPU model.
            var generated=new List<Item>();
            var profiles=store.ProfileList(generated);
            var menu=new List<Item>{new Item("",T("home.optimized"))};
            menu.AddRange(generated.OrderBy(x=>x.Name));
            if(Universal.Capable(Gpu))
                foreach(string id in Profiles.Presets)menu.Add(new Item(id,T("home.original",T("tier."+id))));
            if(menu.Count>1)
            {
                ComboBox optimized=null;
                optimized=Pick(T("home.optimized"),menu,"",id=>{
                    if(id=="")return;
                    optimized.SelectedIndex=0;
                    if(!Profiles.Presets.Contains(id)){SwitchProfile(id);return;}
                    var choice=Universal.Original(draft,id,Gpu);
                    Preview(choice,T("home.original",T("tier."+id)),T("moreBase")+
                        (choice["Upscaler"]=="fsr"?"\n"+T("fsrPreset"):"")+
                        (Universal.Separate(store.Saved,choice)?"\n"+T("home.separate"):""));
                });
                optimized.Width=229;optimized.Height=38;
                optimized.ToolTip=T("home.optimizedHint");
                AutomationProperties.SetHelpText(optimized,T("home.optimizedHint"));
                header.Place(optimized.Gap(10),2);
            }
            var saved=Pick(T("profile"),profiles,store.ProfileId,SwitchProfile);
            saved.Width=195;saved.Height=38;saved.ToolTip=T("active")+"  "+store.Saved.Get("Name");
            AutomationProperties.SetHelpText(saved,(string)saved.ToolTip);
            header.Place(H(Kicker(T("profile")).Gap(20,0,9),saved),3);
            if(System.IO.File.Exists(CustomFile))
                header.Place(Act(T("restoreCustom"),RestoreCustom),1);
#if NATIVE_VIEW
            if(Package.WithDiagnosticHost)
            {
                var preview=Act(T("nativeButton"),async()=>await Launch(native:true));
                preview.Height=38;
                preview.ToolTip=T("nativeDefault")+" · "+T("nativeConsent");
                AutomationProperties.SetHelpText(preview,T("nativeConsent"));
                header.Place(preview.Gap(10),4);
            }
#endif
            header.Height=44;
            header.Margin=new Thickness(0,0,0,6);
            var cards=Cols(-1,12,-1,12,-1);
            for (int i=0;i<Profiles.Presets.Length;i++)
            {
                string key=Profiles.Presets[i];
                bool chosen=tier==key;
                var card=Act(T("tier."+key),()=>ApplyPreset(key));
                card.BorderBrush=Paint(chosen?Amber:Edge);card.BorderThickness=new Thickness(1);
                card.Padding=new Thickness(0);card.Background=Paint(chosen?"#302720":Surface);
                card.HorizontalContentAlignment=HorizontalAlignment.Stretch;card.VerticalContentAlignment=VerticalAlignment.Stretch;
                var strip=Cols(42,-1,0);
                strip.Place(Icon(new[]{"Speed","Balance","Gem"}[i],31,chosen?Amber:Muted));
                var n=Text(T("tier."+key),17,chosen?Amber:Ink,true);
                if(chosen)
                {
                    var tickMark=Box(Icon("Tick",16,"#121111"),Amber,0,12,Amber);
                    tickMark.Width=tickMark.Height=21;
                    strip.Place(tickMark,2);
                    AutomationProperties.SetItemStatus(card,T("selected"));
                }
                var proposal=Universal.Choose(draft,key,Gpu);
                string method=proposal["Upscaler"]=="off"?"TAAU":
                    "DLSS "+(int)Math.Round(double.Parse(Profiles.Ratio(proposal["Scale"]),
                        System.Globalization.CultureInfo.InvariantCulture)*100)+"%";
                method+="   ·   "+T(proposal["Ray"]=="hardware"?"home.rtOn":"home.rtOff");
                if(proposal["Texture"]=="1")method+="   ·   "+T("home.lighter");
                var titleLine=H(n);
                if(key=="Balanced")titleLine.Children.Add(Text(T("home.start"),12,Muted,true).Gap(12,2));
                strip.Place(V(titleLine,Text(method,14,chosen?Ink:Muted).Gap(0,2)).Gap(11,0,2),1);
                strip.VerticalAlignment=VerticalAlignment.Center;
                strip.Margin=new Thickness(16,0,18,0);
                card.Content=strip;
                card.ToolTip=T("desc."+key)+"\n"+T("home.effective",Metric("Output",proposal["Output"]),
                    method,Metric("Texture",proposal["Texture"]),proposal["Cap"]);
                AutomationProperties.SetHelpText(card,(string)card.ToolTip);
                cards.Place(card,i*2);
            }
            cards.Height=68;

            return V(header,cards).Gap(28,0,28,10);
        }
        string Changes(Bag before,Bag after)
        {
            var diff=new List<string>();
            if(PortWatch.Active(after) && (!PortWatch.Active(before) || before["Upscaler"]!=after["Upscaler"]))
                diff.Add("PortWatch   ·   "+TestLabel(after["Upscaler"]));
            string choice=Universal.Selected(after);
            if(choice!=Universal.Selected(before) && choice!="")
                diff.Add(T("home.universal")+"   ·   "+T("tier."+choice));
            string original=Universal.OriginalTier(after,Gpu);
            if(original!="Custom" && original!=Universal.OriginalTier(before,Gpu))
                diff.Add(T("home.original",T("tier."+original)));
            foreach (var o in Profiles.Options)
                if (before[o.Key]!=after[o.Key])
                    diff.Add(Label(o.Key)+"   "+Metric(o.Key,before[o.Key])+"  →  "+Metric(o.Key,after[o.Key]));
            foreach (var layout in Profiles.Layouts)
            {
                var a=before.Copy();var b=after.Copy();a["Layout"]=b["Layout"]=layout;
                var v=Profiles.Map(a);var w=Profiles.Map(b);
                foreach(var k in v.Keys.Where(k=>k!="Prompts" && v[k]!=w[k]))
                    diff.Add(Metric("Layout",layout)+" · "+BindingLabel(k)+"   "+v[k]+"  →  "+w[k]);
            }
            return string.Join("\n",diff);
        }
        void ApplyPreset(string key)
        {
            var p=Universal.Choose(draft,key,Gpu);
            if(p.Same(draft))return;
            Preview(p,T("tier."+key),T("presetPreview")+
                (Universal.Separate(store.Saved,p)?"\n"+T("home.separate"):""));
        }
        string PreviewChanges(Bag proposal,ref string about)
        {
            if(PortWatch.Marked(proposal) && !PortWatch.Active(proposal))
            {
                PortWatch.Leave(proposal);
                about=T("pw.exit")+"\n"+about;
            }
            // On exit, show inherited tester changes (including RT and FG)
            // against the profile that will stay untouched, even after edits.
            if(draft.SeparateDraft && PortWatch.Active(draft) && !PortWatch.Active(proposal))
            {
                if(!about.Contains(T("home.separate")))about+="\n"+T("home.separate");
                string pending=Changes(store.Saved,proposal);
                if(pending!="")return pending;
            }
            return Changes(draft,proposal);
        }
        void Preview(Bag proposal,string caption,string about)
        {
            string changes=PreviewChanges(proposal,ref about);
            if(changes==""){ Tell(caption,T("same"));return; }
            if(!Confirm(caption,about+"\n\n"+changes,T("apply")))return;
            StageChoice(proposal);
        }
        void StageChoice(Bag proposal)
        {
            proposal.SeparateDraft=draft.SeparateDraft || Universal.Separate(store.Saved,proposal);
            if(!PortWatch.Marked(draft) && !proposal.SeparateDraft && Universal.Selected(draft)=="" &&
                Profiles.CardTier(draft,Gpu)=="Custom" && Profiles.CardTier(proposal,Gpu)!="Custom")
                Profiles.Export(draft).Save(CustomFile);
            undo=draft.Copy();draft=proposal;Render(true);
        }
        void Change(string key,string value)
        {
            if(Profiles.Shortcuts.Contains(key))
            {
                var proposed=draft.Copy();proposed[key]=value;
                if(Profiles.DuplicateShortcut(proposed)){Tell(Label(key),T("shortcutTaken"));Render(true);return;}
                string actions=string.Join(", ",Bindings.PanelConflicts(draft,value).Select(BindingLabel));
                if(actions.Length>0 && !Confirm(Label(key),T("panelConflict",actions),T("apply")))
                {
                    Render(true);
                    return;
                }
            }
            if((key=="Adaptive" && value=="assist") || (key=="GpuTrial" && value!="off"))
            {
                var choice=draft.Copy();choice[key]=value;
                if(Experiments.Reason(Gpu,choice)!="")
                {
                    var proposal=Experiments.Compatible(Gpu,choice,key);
                    if(proposal==null)Tell(Metric(key,value),T(Experiments.GpuReason(Gpu,choice)));
                    else Preview(proposal,Metric(key,value),T("trial."+value)+"\n\n"+T("fgAdjustHint"));
                    if(draft[key]!=value)Render(true);
                    return;
                }
            }
            if(key=="Upscaler" && value=="fsr")
            {
                var proposal=draft.Copy();proposal[key]=value;
                if(Profiles.DlssOnlyScale(proposal["Scale"]))proposal["Scale"]="quality";
                if(Gpu!=null && !Gpu.Rtx)proposal["Reflex"]="off";
                if(proposal["Scale"]!=draft["Scale"] || proposal["Reflex"]!=draft["Reflex"])
                {
                    Preview(proposal,T("value.fsr"),T("fsrHelp"));
                    // The picker already committed its visual selection before
                    // opening the preview. Restore it if the player cancelled.
                    if(draft[key]!=value)Render(true);
                    return;
                }
            }
            if(PortWatch.Active(draft))
            {
                var proposed=draft.Copy();proposed[key]=value;
                if(!PortWatch.Active(proposed))
                {
                    Preview(proposed,Label(key),T("presetPreview"));
                    if(draft[key]!=value)Render(true);
                    return;
                }
            }
            undo=draft.Copy();draft[key]=value;
            if(key=="Layout")group="general";
            Render(true);
        }
        void Revert()
        {
            if(undo==null)return;
            draft=undo;undo=null;
            Render(true);
        }
        void CommitChoice(Bag next)
        {
            string previous=store.ProfileId;
            store.SaveChoice(next,PortWatch.Active(next)?"PortWatch":
                T(Universal.OriginalTier(next,Gpu)!="Custom"?"home.optimized":
                    Universal.Selected(next)!=""?"home.library":"tier.Custom"));
            draft=store.Saved.Copy();
            if(store.ProfileId!=previous)undo=null;
        }
        void Save()
        {
            CommitChoice(draft);statusOverride=T("saved");Render(true);
        }
        FrameworkElement Toolbar()
        {
            var row=Cols(0,-1,0,0,0);
            row.Place(H(Icon("Profile",19,Amber),Text(T("profile"),15,Ink,true).Gap(8,0)).Gap(0,0,14));
            row.Place(Pick(T("profile"),store.ProfileList(),store.ProfileId,SwitchProfile),1).Gap(0,0,9);
            row.Place(Act(T("manage"),ManageProfiles),2).Gap(0,0,9);
            var back=Act(T("undo"),Revert);back.IsEnabled=undo!=null;row.Place(back,3).Gap(0,0,9);
            var save=Act(T("save"),Save,true);save.IsEnabled=Dirty;row.Place(save,4);
            return row.Gap(0,0,0,15);
        }
        void ResetDraft()
        {
            draft=store.Saved.Copy();undo=null;statusOverride="";group="general";Render();
        }
        bool Discard() => !Dirty || Confirm(T("unsaved"),T("discardExplain"),T("discard"));
    }
}
