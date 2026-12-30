using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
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
        internal static bool Proxy(string name)=>System.Text.RegularExpressions.Regex.IsMatch(name,
            @"^(xinput[^.]*|dinput8|dxgi|version|winmm|dsound|d3d1[12]|winhttp)\.dll$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        public static void Validate(string path)
        {
            Files.PlainParents(path);
            string file=Path.GetFileName(path);
            if(Proxy(file) || ProviderCatalog.Current.Blocked(file))throw new InvalidDataException("modProxy");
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
            if(ModPackage.List(this).Any(pack=>!pack.Removed && pack.Plugins.Contains(name,StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException("modsZipConflict");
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
                if(ModSets.Pending(library))throw new InvalidDataException("modRecovery");
                root=library.Root;
                var chosen=new List<string>();
                var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var list=new List<string>();
                Action<string,string,string> add=(relative,label,expected)=>{
                    if(!seen.Add(Path.GetFileName(relative)))throw new InvalidDataException("modsZipConflict");
                    string path=Path.Combine(root,relative);
                    Files.PlainParents(path);
                    locks.Add(File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read));
                    ModLibrary.Validate(path);
                    string hash=Files.Hash(path);
                    if(expected!=null && expected!=hash)throw new InvalidDataException("modsZipChanged");
                    chosen.Add(relative);
                    list.Add(label+"   ·   SHA-256 "+hash.Substring(0,16));
                };
                var loose=library.Entries(true).ToArray();
                ModRecipe.CheckDependencies(loose);
                if(loose.Any(ProviderCatalog.Current.Companion) &&
                    !loose.Contains(ProviderCatalog.Current.loader,StringComparer.OrdinalIgnoreCase))throw new InvalidDataException("modHook");
                foreach(string name in loose)add(name,name,null);
                foreach(var pack in ModPackage.List(library).Where(m=>m.Enabled))
                foreach(string name in pack.Plugins)
                    add(Path.Combine(pack.Relative,name),pack.Name+" / "+name,pack.Expected(name));
                names=string.Join("|",chosen);
                if(names.Length==0 || names.Length>12000)throw new InvalidDataException();
                Summary=string.Join("\n",list);
            }
            catch{Dispose();throw;}
        }
        public void Apply(ProcessStartInfo plan)
        {
            var env=plan.EnvironmentVariables;
            if(env["CHASER_OPTISCALER"]!=null || !plan.Arguments.Contains(" --execute"))throw new InvalidOperationException();
            env["CHASER_MOD_FILES"]=names;
            if(ProviderCatalog.Current.loader!=null)env["LARP_ASI_HOST"]=ProviderCatalog.Current.loader;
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
            catch(Exception ex){ModError(ex);}
            if(!busy)Render(true);
        }
        void ModError(Exception ex)
        {
            string key=ex.Message;
            Tell(T("Mods"),ProviderText(new[]{"modsZipSize","modsZipUnsafe","modsZipLayout","modsZipManifestLayout","modsZipLoader","modsZipConflict",
                "modsZipChanged","modsZipMismatch","modsRefresh","modSetChanged","browseMissing","modHook","modScript","modProxy"}.Contains(key)?key:"modsInvalid"));
        }
        async Task InstallZip(ModLibrary lib,string path,ModPackage old,string repo=null,string tag=null)
        {
            busy=true;Status();
            try
            {
                using(var zip=await Task.Run(()=>new ModArchive(path)))
                {
                    if(old==null)
                    {
                        var matches=ModPackage.List(lib).Where(m=>!m.Removed &&
                            m.Plugins.Intersect(zip.Plugins,StringComparer.OrdinalIgnoreCase).Any()).ToList();
                        if(matches.Count>1)throw new InvalidDataException("modsZipConflict");
                        old=matches.SingleOrDefault();
                    }
                    if(zip.Plugins.Any(ProviderCatalog.Current.Companion) &&
                        !zip.Plugins.Contains(ProviderCatalog.Current.loader,StringComparer.OrdinalIgnoreCase))
                    {
                        if(zip.Plugins.Length!=1 || zip.Count!=1 || old!=null || !lib.Entries(true).Contains(ProviderCatalog.Current.loader,StringComparer.OrdinalIgnoreCase))
                            throw new InvalidDataException("modHook");
                        string stage=Path.Combine(store.User,".asi-"+Files.Id());
                        Files.PlainParents(stage);
                        Directory.CreateDirectory(stage);
                        try
                        {
                            zip.Extract(stage,null);
                            InstallMod(lib,null,Path.Combine(stage,zip.Plugins[0]));
                        }
                        finally{Files.PlainParents(stage);Directory.Delete(stage,true);}
                        return;
                    }
                    string caption=T(old==null?"modsAdd":"modsUpdate");
                    string message=(old==null?"":old.Name+" → ")+zip.Name+"\n"+
                        (zip.HasViseManifest?T("modsZipManifestNotice")+"\n\n":"")+T("modsZipFiles",zip.Plugins.Length,zip.Count,(zip.Bytes+1048575)/1048576)+"\n\n"+
                        string.Join("\n",zip.Plugins)+"\n\nSHA-256 "+zip.Hash+"\n\n"+
                        (old==null?"":T("modsZipBackup")+"\n\n")+T("modsTrust");
                    if(Confirm(caption,message,caption) && NoOtherGame())
                        await Task.Run(()=>ModPackage.Install(lib,zip,old,repo,tag));
                }
            }
            catch(Exception ex){ModError(ex);}
            finally{busy=false;Status();Render(true);}
        }
        void InstallMod(ModLibrary lib,string target=null,string path=null,ModPackage package=null)
        {
            if(path==null)
            {
                var picker=new OpenFileDialog{Title=T(package==null && target==null?"modsAdd":"modsUpdate"),
                    Filter=package!=null?"ZIP|*.zip":target!=null?"DLL / ASI|*.dll;*.asi":"ZIP / DLL / ASI|*.zip;*.dll;*.asi",CheckFileExists=true,FileName=target??""};
                if(picker.ShowDialog(this)!=true)return;
                path=picker.FileName;
            }
            string name=Path.GetFileName(path);
            if(target==null && Path.GetExtension(path).Equals(".zip",StringComparison.OrdinalIgnoreCase))
            { _=InstallZip(lib,path,package);return; }
            if(package!=null)throw new InvalidDataException("modsZipLayout");
            if(target!=null && !string.Equals(name,target,StringComparison.OrdinalIgnoreCase))
            {Tell(T("modsUpdate"),T("modsSame",target));return;}
            if(ProviderCatalog.Current.Companion(name) &&
                !lib.Entries(true).Contains(ProviderCatalog.Current.loader,StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("modHook");
            if(new[]{".rar",".7z"}.Contains(Path.GetExtension(name),StringComparer.OrdinalIgnoreCase))
            {Tell(T("Mods"),T("modUnpack"));return;}
            if(name.EndsWith(".luau",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("modScript");
            if(ProviderCatalog.Current.Blocked(name))throw new InvalidDataException("modProxy");
            bool exists=File.Exists(lib.FileFor(name,true)) || File.Exists(lib.FileFor(name,false));
            ModLibrary.Validate(path);
            string hash=Files.Hash(path),caption=T(path==lib.LastBackup()?"modsRestore":exists?"modsUpdate":"modsAdd");
            if(Confirm(caption,name+"\nSHA-256 "+hash+"\n\n"+T("modsTrust")+(exists?"\n\n"+T("modsBackup"):""),caption))
                lib.Install(path,hash);
        }
        FrameworkElement SafePanel()
        {
            try{return SetPanel();}
            catch(Exception){return Text(T("modsInvalid"),14,Amber,false,true);}
        }
        FrameworkElement ModsPage()
        {
            try
            {
                var lib=new ModLibrary(store.User);
                if(ModSets.Pending(lib))return Section(T("modRecovery"),Line(T("modRecovery"),T("modInterrupted"),
                    Act(T("recover"),()=>ModAction(current=>{
                        var old=Bag.Read(ModSets.Journal(current),true);
                        if(Confirm(T("modRecovery"),T("modInterrupted")+"\n"+ModSets.Preview(current,old),T("recover")))
                            ModSets.Recover(current);
                    }))));
            }
            catch(Exception){return Text(T("modsInvalid"),14,Amber,false,true);}
            if(browsing)return BrowseMods();
            var rows=new List<UIElement>();
            var packages=new List<UIElement>();
            var removed=new List<UIElement>();
            int active=0;
            string backup=null;
            try
            {
                var library=new ModLibrary(store.User);
                backup=library.LastBackup();
                foreach(var pack in ModPackage.List(library))
                {
                    if(pack.Removed)
                    {
                        removed.Add(Line(pack.Name,T("modsDisabled"),Act(T("modsRestore"),()=>ModAction(lib=>pack.Restore(lib)))));
                        continue;
                    }
                    if(pack.Enabled)active+=pack.Plugins.Length;
                    var controls=H(Act(T(pack.Enabled?"modsDisable":"modsEnable"),()=>ModAction(lib=>pack.Toggle(lib))),
                        Act(T("modsUpdate"),()=>ModAction(lib=>InstallMod(lib,null,null,pack))).Gap(6,0,6),
                        Act(T("modsRemove"),()=>ModAction(lib=>{
                            if(Confirm(pack.Name,T("modsZipRemove"),T("modsRemove")))pack.Remove();
                        })));
                    var details=H(Act(T("modsOpen"),()=>ModAction(lib=>{
                        Files.PlainParents(pack.Folder);
                        if(Directory.Exists(pack.Folder))Process.Start(new ProcessStartInfo(pack.Folder){UseShellExecute=true});
                    })));
                    if(pack.CanRestore)details.Children.Add(Act(T("modsRollback"),()=>ModAction(lib=>{
                        if(Confirm(pack.Name,T("modsZipRollback"),T("modsRollback")))pack.Restore(lib);
                    })).Gap(6));
                    if(pack.Repository!="")details.Children.Add(Act(T("modCheck"),()=>FindMod(pack)).Gap(6));
                    packages.Add(Line(pack.Name+(pack.Repository==""?"":" · "+pack.VersionTag),T(pack.Enabled?"modsEnabled":"modsDisabled")+"\n"+string.Join(", ",pack.Plugins),
                        V(controls,details.Gap(0,6)),370));
                }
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
            catch(Exception){packages.Clear();removed.Clear();rows.Clear();active=0;rows.Add(Text(T("modsInvalid"),15,Amber,false,true).Gap(15,14,15,14));}
            bool populated=rows.Count!=0 || packages.Count!=0;
            if(!populated)
            {
                var empty=Cols(42,-1);
                empty.Place(Icon("Mods",27,Muted));
                empty.Place(Text(T("modsEmpty"),15,Muted,false,true),1);
                rows.Add(empty.Gap(16,20,16,20));
            }
            var start=Act(T("modsPlay"),async()=>await Launch(true),true,"Play");
            start.IsEnabled=active>0 && draft["Generation"]!="opti";
            var actions=Actions(Act(T("browseTitle"),()=>{browsing=true;Render();},true,"Mods"),Act(T("modsAdd"),()=>ModAction(lib=>InstallMod(lib)),false,"Plus"),
                Act(T("modLink"),()=>FindMod(),false,"Link"),Act(T("modDependency"),ModDependencies),
                Act(T("modsOpen"),()=>ModAction(lib=>{
                    Directory.CreateDirectory(lib.Root);
                    Process.Start(new ProcessStartInfo(lib.Root){UseShellExecute=true});
                }),false,"Folder"),Act(T("modsRefresh"),()=>Render(true),false,"Refresh"));
            FrameworkElement restore=null;
            if(backup!=null)
                restore=Line(T("modsPrevious"),Path.GetFileName(backup),
                    Act(T("modsRestore"),()=>ModAction(lib=>InstallMod(lib,null,backup))));
            var scroll=Scroll(V(Section(T("modsLab"),Line(T("modsCount",active),T(draft["Generation"]=="opti"?"modsOpti":"modsHint"),start),actions),
                SafePanel(),
                packages.Count>0?Section(T("modsPackages"),packages.ToArray()):null,
                rows.Count>0?Section(T("modsList"),rows.ToArray()):null,restore,
                removed.Count>0?Section(T("modsRemoved"),removed.ToArray()):null,Text(T("modsHelp"),14,Muted,false,true)).Gap(0,3,11,14));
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
