using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using static Chaser.Design;

namespace Chaser
{
    internal static class Bindings
    {
        public static readonly Dictionary<string,string[]> Groups=new Dictionary<string,string[]> {
            ["menu"]="A B X Y Menu View DpadUp DpadDown DpadLeft DpadRight LB RB".Split(' '),
            ["foot"]="MoveUp MoveDown MoveLeft MoveRight Sprint A B X Y LS RS LT RT LB RB DpadUp DpadDown DpadLeft DpadRight QuickThrow SwitchShoulder Dive Focus".Split(' '),
            ["drive"]="MoveUp MoveDown MoveLeft MoveRight Handbrake Headlights VehicleAim B Y LS RS LB RB DpadUp DpadDown DpadLeft DpadRight LT RT".Split(' '),
            ["boat"]="MoveUp MoveDown MoveLeft MoveRight X Y B VehicleAim LB RB LT RT".Split(' '),
            ["air"]="MoveUp MoveDown MoveLeft MoveRight AircraftYawLeft AircraftYawRight A Y LS RS LT RT LB RB DpadRight".Split(' '),
            ["swim"]="MoveUp MoveDown MoveLeft MoveRight Sprint A B X Y LS RS".Split(' '),
            ["bike"]="MoveUp MoveDown MoveLeft MoveRight Sprint A B X Y LT RT LB RB".Split(' '),
            ["map"]="MoveUp MoveDown MoveLeft MoveRight A B X Y DpadUp DpadDown DpadLeft DpadRight LT RT Menu".Split(' '),
            ["mini"]="RightStickMouse LookUp LookDown LookLeft LookRight A B X Y LT RT LB RB".Split(' '),
            ["camera"]="View LookUp LookDown LookLeft LookRight RightStickMouse Focus RS".Split(' ')
        };
        public static string[] ActiveKeys(string context,Bag map)
        {
            if(context=="all")return Profiles.Actions;
            bool vehicle=context=="drive" || context=="boat";
            bool standard=!map.On("KeyboardDriving");
            return Groups[context].Where(key=>{
                if(standard && (key=="Handbrake" || key.StartsWith("AircraftYaw")))return false;
                if(vehicle && !standard && (key=="RT" || key=="LT"))return false;
                if(!map.On("NativeActions") && new[]{"Headlights","QuickThrow","SwitchShoulder","Dive","VehicleAim"}.Contains(key))return false;
                return true;
            }).ToArray();
        }
        static string Normal(string key)
        {
            string k=key.ToUpperInvariant();
            if (Regex.IsMatch(k,@"^[LR](SHIFT|CTRL|ALT)$"))return k.Substring(1);
            if (Regex.IsMatch(k,@"^0X[0-9A-F]{2}$"))
            {
                int n=Convert.ToInt32(k.Substring(2),16);
                if (n>=65 && n<=90 || n>=48 && n<=57)return ((char)n).ToString();
                if (n>=112 && n<=123)return "F"+(n-111);
            }
            return k;
        }
        // The title shares buttons across modes. Compare only actions that can
        // coexist, excluding established multiplexing such as yaw and interact.
        public static IEnumerable<string> Conflicts(Bag p,string key,string value)
        {
            if(value=="none")yield break;
            var map=Profiles.Map(p);
            var baseline=Profiles.Builtins[p["Layout"]];
            foreach(var token in Profiles.Keys(value).Select(Normal))
            {
                if(new[]{"F5","F6","F8","F9","F10"}.Contains(token))yield return token+"|hotkey|system";
                foreach(var other in Profiles.Actions.Where(o=>o!=key && Profiles.Keys(map[o]).Select(Normal).Contains(token)))
                {
                    if (Profiles.Keys(baseline[key]).Select(Normal).Contains(token) && Profiles.Keys(baseline[other]).Select(Normal).Contains(token))continue;
                    foreach(var page in Groups.Where(g=>g.Value.Contains(key) && g.Value.Contains(other)))
                    {
                        var active=ActiveKeys(page.Key,map);
                        if(!active.Contains(key) || !active.Contains(other))continue;
                        if(page.Key=="air" && new[]{key,other}.Any(s=>s.StartsWith("AircraftYaw")) &&
                            new[]{key,other}.Any(x=>x=="DpadRight" || x=="RB" || x=="Y") && Profiles.Keys(map[other]).Length>1)continue;
                        yield return token+"|"+other+"|"+page.Key;
                    }
                }
            }
        }
        public static string KeyName(Key key)
        {
            switch(key)
            {
                case Key.LeftShift:case Key.RightShift:return "Shift";
                case Key.LeftCtrl:case Key.RightCtrl:return "Ctrl";
                case Key.LeftAlt:case Key.RightAlt:return "Alt";
                case Key.Return:return "Enter";
                case Key.Escape:return "Esc";
                case Key.Back:return "Backspace";
            }
            int vk=KeyInterop.VirtualKeyFromKey(key);
            if(vk>=48 && vk<=57 || vk>=65 && vk<=90)return ((char)vk).ToString();
            if(vk>=96 && vk<=105)return "Num"+(vk-96);
            if(vk>=112 && vk<=123)return "F"+(vk-111);
            if(vk==20)return "CapsLock";
            if(vk==33 || vk==34)return vk==33?"PageUp":"PageDown";
            if(vk>=35 && vk<=40 || vk==32 || vk==9 || vk==45 || vk==46)return key.ToString();
            return vk>0 && vk<255 ? "0x"+vk.ToString("X2") : "";
        }
    }

    internal sealed partial class Shell
    {
        TextBlock padStatus;
        string BindingLabel(string key)=>Profiles.Controls.Any(x=>x.Key==key)?Label(key):T("key."+key);
        string ContextLabel(string key,Bag map)
        {
            if ((group=="drive" || group=="boat") && map.On("KeyboardDriving"))
            {
                if(key=="MoveUp")return T("gas");
                if(key=="MoveDown")return T("brake");
            }
            if ((group=="drive" || group=="boat") && !map.On("KeyboardDriving"))
            {
                if(key=="RT")return T("gas");
                if(key=="LT")return T("brake");
            }
            if(group=="boat" && key=="X")return T("jump");
            if(group=="menu" && key=="A")return T("accept");
            if(group=="menu" && key=="B")return T("back");
            if(group=="map" && (key=="LT" || key=="RT"))return T("mapZoom");
            return BindingLabel(key);
        }
        string CollisionText(Bag p,string key,string value)
        {
            var conflicts=Bindings.Conflicts(p,key,value).Distinct().Take(10).Select(c=>c.Split('|'));
            return string.Join("\n",conflicts.Select(c=>c[0]+"  ·  "+T("key."+c[1])+"  ·  "+T("context."+c[2])));
        }
        FrameworkElement Controls()
        {
            var entries=V(Toolbar());
            var map=Profiles.Map(draft);
            var system=Profiles.Options.Where(o=>o.Group=="input").Select(o=>(UIElement)Choice(o)).ToList();
            var tester=V(Text(T("tester"),15,Ink,true),padStatus=Text(T("noPad"),13,Muted,false,true).Gap(0,5));
            system.Add(tester.Gap(16,12,16,14));
            entries.Children.Add(Box(V(system.ToArray()),Surface,0).Gap(0,0,0,12));
            entries.Children.Add(Text(T(draft.Get("Layout")=="Standard"?"standardHelp":"classicHelp")+"  "+T("promptHelp"),14,Muted,false,true).Gap(0,0,0,12));
            var toolbar=Cols(-1,210,0);
            toolbar.Place(Text(T("remap"),19,Ink,true));
            var groups=new[]{"general","all"}.Concat(Bindings.Groups.Keys);
            toolbar.Place(Pick(T("context"),groups.Select(k=>new Item(k,T("context."+k))),group,next=>{group=next;Render(true);}),1);
            toolbar.Place(Act(T("resetKeys"),()=>{
                var p=draft.Copy(); Profiles.ResetMap(p);
                Preview(p,T("resetKeys"),T("resetHint"));
            }).Gap(10),2);
            entries.Children.Add(toolbar.Gap(0,4,0,10));
            if(group=="general")
            {
                var rows=Profiles.Controls.Select(o=>(UIElement)Choice(o,map)).ToArray();
                entries.Children.Add(Box(V(rows),Surface,0));
            }
            else
            {
                string help=!map.On("KeyboardDriving") && new[]{"drive","air","boat"}.Contains(group)?"contextHelp.direct":"contextHelp."+group;
                entries.Children.Add(Text(T("sharedKeys")+" "+(group=="all"?"":T(help)),14,Muted,false,true).Gap(0,0,0,11));
                string[] actions=Bindings.ActiveKeys(group,map);
                var list=V();
                foreach(string action in actions)
                {
                    var conflict=CollisionText(draft,action,map[action]);
                    string hint=conflict!=""?T("conflict")+"  ·  "+conflict.Split('\n')[0]:action;
                    var button=Act(map[action]=="none"?T("unbound"):map[action],()=>Rebind(action));
                    button.ToolTip=T("bindTip");
                    button.Foreground=Paint(conflict==""?Ink:Amber);
                    list.Children.Add(Line(ContextLabel(action,map),hint,button,260));
                }
                entries.Children.Add(Box(list,Surface,0));
            }
            return Scroll(entries.Gap(0,3,11,16));
        }
        void Rebind(string key)
        {
            var map=Profiles.Map(draft);
            bool single=Profiles.Single.Contains(key);
            var entry=new TextBox{Text=map[key],MaxLength=150};
            var actions=new WrapPanel();
            var capture=Act(T("capture"),()=>{});
            bool listening=false;
            void Update(string token)
            {
                listening=false;capture.Content=T("capture");
                if (token=="")return;
                if (single || entry.Text=="none" || entry.Text=="") entry.Text=token;
                else if(!Profiles.Keys(entry.Text).Contains(token,StringComparer.OrdinalIgnoreCase))entry.Text+=", "+token;
            }
            capture.Click+=(s,e)=>{listening=true;capture.Content=T("waiting");capture.Focus();};
            capture.PreviewKeyDown+=(s,e)=>{
                if(!listening)return;
                e.Handled=true;
                var k=e.Key==Key.System?e.SystemKey:e.Key;
                Update(Bindings.KeyName(k));
            };
            capture.PreviewMouseDown+=(s,e)=>{
                if(!listening)return;
                e.Handled=true;
                Update(new[]{"Mouse1","Mouse3","Mouse2","Mouse4","Mouse5"}[(int)e.ChangedButton]);
            };
            capture.PreviewMouseWheel+=(s,e)=>{if(listening){e.Handled=true;Update(e.Delta>0?"WheelUp":"WheelDown");}};
            actions.Children.Add(capture.Gap(0,0,7,5));
            actions.Children.Add(Act(T("clear"),()=>{Update("");entry.Text="none";}).Gap(0,0,7,5));
            actions.Children.Add(Act(T("reset"),()=>{Update("");entry.Text=Profiles.Builtins[draft["Layout"]][key];}));
            var conflict=Text("",13,Amber,false,true);
            Action check=()=>{
                string text=entry.Text.Trim();
                if(!Profiles.ValidBinding(key,text)){conflict.Text=T("invalidBinding");return;}
                string hits=CollisionText(draft,key,text);
                conflict.Text=hits==""?"":T("conflict")+"\n"+hits;
            };
            entry.TextChanged+=(s,e)=>check();check();
            if (!Dialog(BindingLabel(key),T(single?"oneBinding":"manyBindings"),T("apply"),
                V(entry,actions.Gap(0,12),new ScrollViewer{Content=conflict,MaxHeight=120,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}.Gap(0,9))))return;
            string result=string.Join(", ",Profiles.Keys(entry.Text.Trim()));
            if(!Profiles.ValidBinding(key,result))throw new InvalidDataException("invalidBinding");
            string clashes=CollisionText(draft,key,result);
            if(clashes!="" && !Confirm(T("conflict"),clashes+"\n\n"+T("conflictExplain"),T("keep")))return;
            undo=draft.Copy();Profiles.SetBinding(draft,key,result);Render(true);
        }
    }
}
