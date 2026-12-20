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
            if(key=="WarpReach")return value+"°";
            if(key=="KeptMips")return value+" MiB";
            if(key=="MipBias" && (value=="auto" || value=="auto-soft" || value=="default"))return T("mip."+value);
            if(key=="Dred" && value=="hw")return T("dredHw");
            if((key=="DrawScale" || key=="CrowdDensity" || key=="TrafficDensity") && value!="auto")
                return (decimal.Parse(value,System.Globalization.CultureInfo.InvariantCulture)*100).ToString("0")+" %";
            if (key=="Scale")return T("scale."+value);
            if (key=="Texture")return T("texture."+value);
            if (key=="Layout")return T("layout."+value);
            if (key=="Output")return value.Replace("x"," × ");
            if (key=="Dead" || key=="Vibration")return value+" %";
            if (key=="Cache")return value+" GiB";
            if ((key=="Stream" || key=="Card") && value!="auto")return value+" MiB";
            if ((key=="White" || key=="Nits") && value!="auto")return value+" "+T("nits");
            if (key=="Cap")return value+" FPS";
            if ((key=="Workers" && value!="warm") || key=="Sensitivity" || key=="AimSensitivity" || (key=="Sharpen" && value!="auto") || key=="Model")return value;
            if (key=="SprintMode")return T("sprint."+value);
            string tag="value."+value;
            return T(tag)==tag?value:T(tag);
        }
        FrameworkElement Presets()
        {
            string tier=Profiles.CardTier(draft,Gpu);
            bool rec=tier=="Balanced" && Gpu!=null && Gpu.Name.Contains("RTX 5060") && Gpu.Uma==0 && Gpu.Vram>=7300*Space.MiB;
            var grid=Rows(-1,15,151);
            var hero=new Grid();
            var img=new ImageBrush(art) {Stretch=Stretch.UniformToFill,AlignmentX=AlignmentX.Right,AlignmentY=AlignmentY.Center};
            var banner=Box(hero,Field,0,13);banner.Background=img;
            var tint=new Border {CornerRadius=new CornerRadius(12), Background=new LinearGradientBrush(new GradientStopCollection {
                new GradientStop(Color.FromArgb(110,9,13,24),0),new GradientStop(Color.FromArgb(58,9,13,24),0.38),
                new GradientStop(Color.FromArgb(0,9,13,24),0.72)},0)};
            hero.Place(tint);
            var intro=Text(T(rec?"recommended":tier=="Custom"?"userProfile":"preset").ToUpper(lang.Code=="ru"?new System.Globalization.CultureInfo("ru-RU"):System.Globalization.CultureInfo.InvariantCulture),16,Amber,true);
            var headline=Text(T("tier."+tier),lang.Code=="ru"?39:47,Ink,true);headline.FontWeight=FontWeights.Bold;
            var summary=Generation.Requested(draft)
                ? T("generatedTarget",draft["Cap"],Metric("Generation",draft["Generation"]))
                : T("nativeTarget",draft["Cap"]);
            string size=Metric("Output",draft["Output"]);
            string up=draft["Upscaler"]=="off"?"TAAU":draft["Scale"]=="native"?"DLAA":
                (draft["Upscaler"]=="fsr"?"FSR ":"DLSS ")+T("scale."+draft["Scale"]);
            if(draft["Upscaler"]=="dlss")up+=" "+draft["Model"];
            string ray=T(draft["Ray"]=="hardware"?"rtOn":"rtOff");
            var details=Text(size+"   •   "+up+"   •   "+ray,16,Ink,false,true);
            details.MaxWidth=590;details.HorizontalAlignment=HorizontalAlignment.Left;
            var edit=Act(T("customize"),()=>Navigate("Advanced"),false,"Advanced");
            edit.HorizontalAlignment=HorizontalAlignment.Left;edit.Height=42;
            edit.Padding=new Thickness(18,6,18,6);edit.BorderBrush=Paint(Ink);edit.Background=Paint("#99121925");
            var actions=H(edit);
            var choices=MorePresets.Choices(Gpu,draft);
            if(choices.Count!=0)
            {
                var items=new List<Item>{new Item("",T("morePresets"))};
                foreach(string id in choices.Keys)items.Add(new Item(id,T("more."+id)));
                ComboBox more=null;
                more=Pick(T("morePresets"),items,"",id=>{
                    if(!choices.TryGetValue(id,out var proposal))return;
                    more.SelectedIndex=0;
                    string hint=id=="ram" || id=="vram"?"about."+id:
                        Generation.Requested(proposal) && proposal["Generation"]==id?"moreFg":
                        id=="assist" || id=="compact" || id=="dxcache"?"trial."+id:
                        id.StartsWith("no") || id.StartsWith("model")?"moreCompare":"moreBase";
                    Preview(proposal,T("more."+id),T(hint)+(id=="fsrQuality"?"\n"+T("fsrPreset"):""));
                });
                more.Width=302;
                actions.Children.Add(more.Gap(12,0));
            }
            // Keep the native path uncluttered. Reuse the same verification
            // and consent flow as Advanced, including shared FSR dependencies.
            bool generated=Generation.Requested(draft);
            bool extra=Generation.Extra(draft).Any();
            if(generated || extra || draft["Upscaler"]=="fsr")
            {
                string reason=generated?Generation.Reason(Gpu,draft):"";
                var setup=Act(T(reason==""?"fgCheck":"fgRequirements"),()=>{
                    if(reason!=""){Navigate("Advanced");Tell(T("fgRequirements"),T(reason));return;}
                    SetupGeneration(!generated && !extra);
                });
                setup.Height=42;
                setup.Padding=new Thickness(13,6,13,6);
                actions.Children.Add(setup.Gap(12,0));
            }
            var copy=V(intro,headline.Gap(0,1),Text(summary,21,Ink,true).Gap(0,1),details.Gap(0,8),actions.Gap(0,23));
            copy.VerticalAlignment=VerticalAlignment.Center;
            hero.Place(copy.Gap(35,0,20));
            grid.Place(banner);
            var cards=Cols(-1,14,-1,14,-1);
            for (int i=0;i<Profiles.Presets.Length;i++)
            {
                string key=Profiles.Presets[i];
                bool chosen=tier==key;
                var card=Act(T("tier."+key),()=>ApplyPreset(key));
                card.BorderBrush=Paint(chosen?Amber:"#414D64");card.BorderThickness=new Thickness(chosen?2.3:1.2);
                card.Padding=new Thickness(0);card.Background=Fade(chosen?"#202637":"#191F2F","#151C2B",75);
                card.HorizontalContentAlignment=HorizontalAlignment.Stretch;card.VerticalContentAlignment=VerticalAlignment.Stretch;
                var inside=new Grid();
                var icon=Icon(new[]{"Speed","Balance","Gem"}[i],44,Amber);
                icon.HorizontalAlignment=HorizontalAlignment.Left;
                var n=Text(T("tier."+key),lang.Code=="ru" && key=="Performance"?20:24,Ink,true);n.FontWeight=FontWeights.Bold;
                var proposal=Profiles.ForCard(draft,key,Gpu);
                string method=proposal["Upscaler"]=="fsr"?"FSR · "+T("labShort"):
                    proposal["Upscaler"]=="off"?"TAAU":T("desc."+key);
                var sub=Text(method,lang.Code=="ru"?14:16,Ink,false,true);
                var column=V(icon,n.Gap(0,6),sub.Gap(0,4));column.VerticalAlignment=VerticalAlignment.Center;
                inside.Place(column.Gap(22,0,12));
                if(chosen)
                {
                    var tickMark=Box(Icon("Tick",18,"#121111"),Amber,0,15,Amber);
                    tickMark.Width=tickMark.Height=25;tickMark.HorizontalAlignment=HorizontalAlignment.Right;tickMark.VerticalAlignment=VerticalAlignment.Top;
                    inside.Place(tickMark.Gap(0,11,11));
                    AutomationProperties.SetItemStatus(card,T("selected"));
                }
                card.Content=inside;
                string methodName=proposal["Upscaler"]=="off"?"TAAU":
                    (proposal["Upscaler"]=="fsr"?"FSR ":"DLSS ")+Metric("Scale",proposal["Scale"]);
                card.ToolTip=T("presetTip",methodName,T(proposal["Ray"]=="hardware"?"rtOn":"rtOff"))+
                    (key=="Balanced" && rec?"\n"+T("roadResult"):"");
                AutomationProperties.SetHelpText(card,(string)card.ToolTip);
                cards.Place(card,i*2);
            }
            grid.Place(cards,0,2);
            return grid.Gap(0,3,0,10);
        }

        string Changes(Bag before,Bag after)
        {
            var diff=new List<string>();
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
            var p=Profiles.ForCard(draft,key,Gpu);
            if(p.Same(draft))return;
            Preview(p,T("tier."+key),T("presetPreview")+
                (p["Upscaler"]=="fsr"?"\n"+T("fsrPreset"):""));
        }
        void Preview(Bag proposal,string caption,string about)
        {
            string changes=Changes(draft,proposal);
            if(changes==""){ Tell(caption,T("same"));return; }
            if(!Confirm(caption,about+"\n\n"+changes,T("apply")))return;
            undo=draft.Copy();draft=proposal;Render(true);
        }
        void Change(string key,string value)
        {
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
                if(proposal["Scale"]=="native")proposal["Scale"]="quality";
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
        void Save()
        {
            store.Save(draft);statusOverride=T("saved");Render(true);
        }
        FrameworkElement Toolbar()
        {
            var row=Cols(0,-1,0,0,0);
            row.Place(Text(T("profile"),14,Muted,true).Gap(0,0,11));
            row.Place(Pick(T("profile"),store.ProfileList(),store.ProfileId,id=>{
                if(!Discard()){Render(true);return;}
                store.SelectProfile(id);ResetDraft();
            }),1).Gap(0,0,9);
            row.Place(Act(T("manage"),()=>Navigate("Settings")),2).Gap(0,0,9);
            var back=Act(T("undo"),Revert);back.IsEnabled=undo!=null;row.Place(back,3).Gap(0,0,9);
            var save=Act(T("save"),Save,true);save.IsEnabled=Dirty;row.Place(save,4);
            return row.Gap(0,0,0,16);
        }
        void ResetDraft()
        {
            draft=store.Saved.Copy();undo=null;statusOverride="";group="general";Render();
        }
        bool Discard() => !Dirty || Confirm(T("unsaved"),T("discardExplain"),T("discard"));
    }
}
