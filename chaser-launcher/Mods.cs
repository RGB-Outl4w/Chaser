using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    // Native code is never inspected by loading it into the launcher. Profiles
    // cannot supply paths or grant consent. Updates keep the old enabled state.
    internal sealed class ModLibrary
    {
        public readonly string Root;
        readonly string disabled,previous;
        public ModLibrary(string user)
        {
            Root=Path.Combine(user,"Mods");
            disabled=Path.Combine(Root,"Disabled");
            previous=Path.Combine(Root,"Previous");
            foreach(var dir in new[]{Root,disabled,previous})Files.PlainParents(dir);
        }
        public static bool Plugin(string name)
        {
            return !string.IsNullOrEmpty(name) && name.Length<=150 && name==name.Trim() &&
                name.IndexOfAny(Path.GetInvalidFileNameChars())<0 && !name.Any(c=>
                    char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format) &&
                (name.EndsWith(".dll",StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".asi",StringComparison.OrdinalIgnoreCase));
        }
        public IEnumerable<string> Entries(bool on)
        {
            string dir=on?Root:disabled;
            Files.PlainParents(dir);
            if(!Directory.Exists(dir))yield break;
            foreach(var file in Directory.GetFiles(dir).OrderBy(f=>f,StringComparer.OrdinalIgnoreCase))
            {
                string ext=Path.GetExtension(file);
                if(!ext.Equals(".dll",StringComparison.OrdinalIgnoreCase) && !ext.Equals(".asi",StringComparison.OrdinalIgnoreCase))continue;
                Files.Plain(file);
                string name=Path.GetFileName(file);
                if(!Plugin(name) || File.Exists(Path.Combine(on?disabled:Root,name)))throw new InvalidDataException();
                yield return name;
            }
        }
        public string FileFor(string name,bool on)
        {
            if(!Plugin(name))throw new InvalidDataException();
            string file=Path.Combine(on?Root:disabled,name);
            Files.PlainParents(file);
            return file;
        }
        public static void Validate(string path)
        {
            Files.PlainParents(path);
            using(var reader=new BinaryReader(File.OpenRead(path)))
            {
                if(reader.ReadUInt16()!=0x5a4d)throw new InvalidDataException();
                reader.BaseStream.Position=60;
                int pe=reader.ReadInt32();
                if(pe<64 || pe>reader.BaseStream.Length-264)throw new InvalidDataException();
                reader.BaseStream.Position=pe;
                if(reader.ReadUInt32()!=0x4550 || reader.ReadUInt16()!=0x8664)throw new InvalidDataException();
                reader.BaseStream.Position=pe+22;
                if((reader.ReadUInt16()&0x2000)==0 || reader.ReadUInt16()!=0x20b)throw new InvalidDataException();
            }
        }
        public void Install(string path,string expected)
        {
            string name=Path.GetFileName(path);
            string active=FileFor(name,true),inactive=FileFor(name,false);
            if(File.Exists(active) && File.Exists(inactive))throw new InvalidDataException();
            string dest=File.Exists(inactive)?inactive:active;
            Files.PlainParents(previous);
            Directory.CreateDirectory(previous);
            string tmp=Path.Combine(previous,Files.Id()+".tmp");
            try
            {
                File.Copy(path,tmp);
                Validate(tmp);
                if(Files.Hash(tmp)!=expected)throw new InvalidDataException();
                if(File.Exists(dest))
                {
                    string backup=Path.Combine(previous,Files.Id());
                    Directory.CreateDirectory(backup);
                    File.Replace(tmp,dest,Path.Combine(backup,name));
                }
                else File.Move(tmp,dest);
            }
            finally{if(File.Exists(tmp))File.Delete(tmp);}
        }
        public void Toggle(string name,bool on)
        {
            string target=FileFor(name,!on),file=FileFor(name,on);
            if(!on)Validate(file);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Move(file,target);
        }
        public string LastBackup()
        {
            Files.PlainParents(previous);
            if(!Directory.Exists(previous))return null;
            foreach(var dir in new DirectoryInfo(previous).GetDirectories().Where(f=>Files.ValidId(f.Name))
                .OrderByDescending(f=>f.LastWriteTimeUtc))
            {
                Files.Plain(dir.FullName);
                var file=dir.GetFiles().FirstOrDefault(f=>Plugin(f.Name));
                if(file!=null){Files.Plain(file.FullName);return file.FullName;}
            }
            return null;
        }
        public void Remove(string name,bool on)
        {
            string file=FileFor(name,on);
            Files.PlainParents(previous);
            string backup=Path.Combine(previous,Files.Id());
            Directory.CreateDirectory(backup);
            File.Move(file,Path.Combine(backup,name));
        }
    }

    internal sealed class ModSelection : IDisposable
    {
        readonly List<FileStream> locks=new List<FileStream>();
        readonly string root,names;
        public readonly string Summary;
        public ModSelection(string user)
        {
            try
            {
                var library=new ModLibrary(user);
                root=library.Root;
                var enabled=library.Entries(true).ToArray();
                names=string.Join("|",enabled);
                if(names.Length==0 || names.Length>12000)throw new InvalidDataException();
                var list=new List<string>();
                foreach(string name in enabled)
                {
                    string path=library.FileFor(name,true);
                    locks.Add(File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read));
                    ModLibrary.Validate(path);
                    list.Add(name+"   ·   SHA-256 "+Files.Hash(path).Substring(0,16));
                }
                Summary=string.Join("\n",list);
            }
            catch{Dispose();throw;}
        }
        public void Apply(ProcessStartInfo plan)
        {
            var env=plan.EnvironmentVariables;
            if(env["CHASER_OPTISCALER"]!=null || !plan.Arguments.Contains(" --execute"))throw new InvalidOperationException();
            env["CHASER_MOD_FILES"]=names;
            env["LARP_MODS_DIR"]=root;
            env["LARP_NO_MODS"]="0";
        }
        public void Dispose(){foreach(var file in locks)file.Dispose();locks.Clear();}
    }

    internal sealed partial class Shell
    {
        void ModAction(Action<ModLibrary> action)
        {
            if(busy || playing || scanning || modal || !NoOtherGame())return;
            try{action(new ModLibrary(store.User));}
            catch(Exception){Tell(T("Mods"),T("modsInvalid"));}
            Render(true);
        }
        void InstallMod(ModLibrary lib,string target=null,string path=null)
        {
            if(path==null)
            {
                var picker=new OpenFileDialog{Title=T(target==null?"modsAdd":"modsUpdate"),
                    Filter="DLL / ASI|*.dll;*.asi",CheckFileExists=true,FileName=target??""};
                if(picker.ShowDialog(this)!=true)return;
                path=picker.FileName;
            }
            string name=Path.GetFileName(path);
            if(target!=null && !string.Equals(name,target,StringComparison.OrdinalIgnoreCase))
            {Tell(T("modsUpdate"),T("modsSame",target));return;}
            bool exists=File.Exists(lib.FileFor(name,true)) || File.Exists(lib.FileFor(name,false));
            ModLibrary.Validate(path);
            string hash=Files.Hash(path),caption=T(path==lib.LastBackup()?"modsRestore":exists?"modsUpdate":"modsAdd");
            if(Confirm(caption,name+"\nSHA-256 "+hash+"\n\n"+T("modsTrust")+(exists?"\n\n"+T("modsBackup"):""),caption))
                lib.Install(path,hash);
        }
        FrameworkElement ModsPage()
        {
            var rows=new List<UIElement>();
            int active=0;
            string backup=null;
            try
            {
                var library=new ModLibrary(store.User);
                backup=library.LastBackup();
                foreach(bool on in new[]{true,false})
                foreach(string name in library.Entries(on))
                {
                    if(on)active++;
                    var buttons=H(Act(T(on?"modsDisable":"modsEnable"),()=>ModAction(lib=>lib.Toggle(name,on))),
                        Act(T("modsUpdate"),()=>ModAction(lib=>InstallMod(lib,name))).Gap(6,0,6),
                        Act(T("modsRemove"),()=>ModAction(lib=>{
                            if(Confirm(name,T("modsBackup"),T("modsRemove")))lib.Remove(name,on);
                        })));
                    rows.Add(Line(name,T(on?"modsEnabled":"modsDisabled"),buttons,370));
                }
            }
            catch(Exception){rows.Clear();active=0;rows.Add(Text(T("modsInvalid"),15,Amber,false,true).Gap(15,14,15,14));}
            if(rows.Count==0)rows.Add(Text(T("modsEmpty"),15,Muted,false,true).Gap(16,18,16,18));
            var start=Act(T("modsPlay"),async()=>await Launch(true),true);
            start.IsEnabled=active>0 && draft["Generation"]!="opti";
            var actions=H(Act(T("modsAdd"),()=>ModAction(lib=>InstallMod(lib))),
                Act(T("modsOpen"),()=>ModAction(lib=>{
                    Directory.CreateDirectory(lib.Root);
                    Process.Start(new ProcessStartInfo(lib.Root){UseShellExecute=true});
                })).Gap(8,0,8),Act(T("modsRefresh"),()=>Render(true)));
            FrameworkElement restore=null;
            if(backup!=null)
                restore=Line(T("modsPrevious"),Path.GetFileName(backup),
                    Act(T("modsRestore"),()=>ModAction(lib=>InstallMod(lib,null,backup))));
            var scroll=Scroll(V(Section(T("modsLab"),Line(T("modsCount",active),T(draft["Generation"]=="opti"?"modsOpti":"modsHint"),start)),
                actions.Gap(0,0,0,17),Section(T("modsList"),rows.ToArray()),restore,Text(T("modsHelp"),14,Muted,false,true)).Gap(0,3,11,14));
            scroll.AllowDrop=true;
            scroll.PreviewDragOver+=(s,e)=>{
                e.Effects=e.Data.GetDataPresent(DataFormats.FileDrop)?DragDropEffects.Copy:DragDropEffects.None;
                e.Handled=true;
            };
            scroll.Drop+=(s,e)=>{
                var paths=e.Data.GetData(DataFormats.FileDrop) as string[];
                if(paths!=null && paths.Length==1)ModAction(lib=>InstallMod(lib,null,paths[0]));
                else Tell(T("Mods"),T("modsEmpty"));
                e.Handled=true;
            };
            return scroll;
        }
    }
}
