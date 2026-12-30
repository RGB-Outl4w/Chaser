using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using static Chaser.Design;

namespace Chaser
{
    // One edit of the host's F10 file. Only touch the requested set, preserving
    // other settings, comments, encoding and line endings. No second profile.
    internal sealed class PadMapping
    {
        internal static readonly string[] Contexts={"foot","drive","boat","fly","drone"};
        static readonly string[] Buttons={"cross","circle","square","triangle","l1","r1","l2","r2","l3","r3",
            "up","down","left","right","options","touchpad_click"};
        internal static readonly string[] Labels={"cross / A","circle / B","square / X","triangle / Y","L1 / LB","R1 / RB",
            "L2 / LT","R2 / RT","L3 / LS","R3 / RS","d-pad up","d-pad down","d-pad left","d-pad right","options / Menu","touchpad click / View"};
        static readonly Regex Entry=new Regex(@"(?im)^(?<prefix>[ \t]*(?<key>controller_remap_[a-z0-9_]+)[ \t]*=[ \t]*)(?<value>[^;#\r\n]*?)(?<tail>[ \t]*(?:[;#][^\r\n]*)?)(?=\r?$)",RegexOptions.CultureInvariant);
        readonly string file,stamp,text;
        static string Key(string context,int button)
        {
            if(!Contexts.Contains(context))throw new InvalidDataException("badFile");
            return "controller_remap_"+(context=="foot"?"":context+"_")+Buttons[button];
        }
        public PadMapping(string path)
        {
            file=path;
            Files.PlainParents(file);
            if(!File.Exists(file))throw new InvalidDataException("padStart");
            if(new FileInfo(file).Length>1024*1024)throw new InvalidDataException("badFile");
            var bytes=File.ReadAllBytes(file);
            stamp=Files.Hash(bytes);
            text=Files.Utf8.GetString(bytes);
            if(text.Contains("\0"))throw new InvalidDataException("badFile");
        }
        public int[] Read(string context)
        {
            var result=Enumerable.Range(0,Labels.Length).ToArray();
            var keys=Enumerable.Range(0,Labels.Length).Select(i=>Key(context,i)).ToArray();
            var pending=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(Match m in Entry.Matches(text.TrimStart('\uFEFF')))
            {
                string key=m.Groups["key"].Value;
                int index=Array.FindIndex(keys,b=>b.Equals(key,StringComparison.OrdinalIgnoreCase));
                if(index<0)continue;
                if(!pending.Add(key))throw new InvalidDataException("badFile");
                string value=m.Groups["value"].Value;
                int dest=Array.FindIndex(Labels,l=>l.Equals(value,StringComparison.OrdinalIgnoreCase));
                if(dest<0 && double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out double number) &&
                    number>=1 && number<=Labels.Length && Math.Abs(number-Math.Round(number))<0.0001)
                    dest=(int)Math.Round(number)-1;
                if(dest<0)throw new InvalidDataException("badFile");
                result[index]=dest;
            }
            return pending.Count==0 && context!="foot"?Read("foot"):result;
        }
        public void Save(string context,int[] target)
        {
            if(target.Length!=Labels.Length || target.Any(i=>i<0 || i>=Labels.Length))throw new InvalidDataException("badFile");
            var map=Enumerable.Range(0,target.Length).ToDictionary(i=>Key(context,i),i=>Labels[target[i]],StringComparer.OrdinalIgnoreCase);
            var bom=text.StartsWith("\uFEFF",StringComparison.Ordinal)?"\uFEFF":"";
            var edited=Entry.Replace(text.Substring(bom.Length),m=>{
                string key=m.Groups["key"].Value;
                if(!map.TryGetValue(key,out string value))return m.Value;
                map.Remove(key);
                return m.Groups["prefix"].Value+value+m.Groups["tail"].Value;
            });
            if(map.Count>0)
            {
                string nl=text.Contains("\r\n")?"\r\n":"\n";
                if(!edited.EndsWith("\n",StringComparison.Ordinal))edited+=nl;
                string additions=string.Concat(map.Select(p=>p.Key+" = "+p.Value+nl));
                var section=Regex.Match(edited,@"(?im)^[ \t]*\[controller\][ \t]*\r?\n",RegexOptions.CultureInvariant);
                edited=section.Success?edited.Insert(section.Index+section.Length,additions):edited+"[controller]"+nl+additions;
            }
            Files.Write(file,bom+edited,stamp);
        }
    }

    internal sealed partial class Shell
    {
        void EditPad()
        {
            if(busy || scanning || playing || modal || !NoOtherGame())return;
            try
            {
                var file=new PadMapping(Path.Combine(store.Data,"7952987A","settings.ini"));
                string scene="foot";
                var context=Pick(T("padMap"),PadMapping.Contexts.Select(k=>new Item(k,T("pad."+k))),scene,k=>scene=k);
                if(!Dialog(T("padMap"),T("padAbout"),T("moduleContinue"),context))return;
                var before=file.Read(scene);var current=(int[])before.Clone();
                var rows=V();
                var choices=PadMapping.Labels.Select((name,i)=>new Item(i.ToString(),name)).ToArray();
                var boxes=PadMapping.Labels.Select((name,i)=>Pick(name,choices,current[i].ToString(),id=>current[i]=int.Parse(id))).ToArray();
                rows.Children.Add(Act(T("padIdentity"),()=>{for(int j=0;j<boxes.Length;j++)boxes[j].SelectedIndex=j;}));
                for(int j=0;j<boxes.Length;j++)rows.Children.Add(Line(PadMapping.Labels[j],"",boxes[j],210));
                if(!Dialog(T("pad."+scene),T("padSaveHint"),T("apply"),rows,true,true) || current.SequenceEqual(before))return;
                if(current.Distinct().Count()!=current.Length && !Confirm(T("padMap"),T("padDuplicates"),T("apply")))return;
                if(NoOtherGame())file.Save(scene,current);
            }
            catch(Exception e){Tell(T("padMap"),T(e.Message=="padStart"?"padStart":e.Message=="settingsChanged"?"settingsChanged":"badFile"));}
        }
    }
}
