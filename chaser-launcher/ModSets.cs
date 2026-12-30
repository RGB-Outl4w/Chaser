using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    // A snapshot changes nothing until explicitly restored. Require every
    // requested plugin to exist and still match before moving any file.
    internal static class ModSets
    {
        public static string PathFor(Store s)=>Path.Combine(s.InstanceDir,"ModSets",s.ProfileId+".ini");
        static IEnumerable<Tuple<string,bool,string>> Entries(ModLibrary lib)
        {
            foreach(bool on in new[]{true,false})
                foreach(string file in lib.Entries(on))
                    yield return Tuple.Create("file:"+file,on,lib.FileFor(file,on));
            foreach(var p in ModPackage.List(lib).Where(p=>!p.Removed))
                foreach(string name in p.Plugins)
                    yield return Tuple.Create(p.Id+":"+name,p.Enabled,Path.Combine(p.Folder,name));
        }
        public static Bag Snapshot(ModLibrary lib)
        {
            var b=new Bag{{"format","1"}};
            foreach(var item in Entries(lib).Where(x=>x.Item2))
            {
                ModLibrary.Validate(item.Item3);
                b.Add(Files.Hash(Files.Utf8.GetBytes(item.Item1)),Files.Hash(item.Item3));
            }
            return b;
        }
        public static void Restore(ModLibrary lib,Bag saved)
        {
            if(saved.Get("format")!="1")throw new InvalidDataException("modSetChanged");
            var wants=new HashSet<string>();
            foreach(var item in Entries(lib))
            {
                string key=Files.Hash(Files.Utf8.GetBytes(item.Item1));
                if(!saved.ContainsKey(key))continue;
                ModLibrary.Validate(item.Item3);
                if(Files.Hash(item.Item3)!=saved[key] || !wants.Add(item.Item1))throw new InvalidDataException("modSetChanged");
            }
            if(wants.Count!=saved.Count-1)throw new InvalidDataException("modSetChanged");
            var changes=new List<Action>();
            var undo=new Stack<Action>();
            foreach(bool on in new[]{true,false})
            foreach(string name in lib.Entries(on))
            {
                if(on==wants.Contains("file:"+name))continue;
                changes.Add(()=>{lib.Toggle(name,on);undo.Push(()=>lib.Toggle(name,!on));});
            }
            foreach(var pack in ModPackage.List(lib).Where(p=>!p.Removed))
            {
                int count=pack.Plugins.Count(n=>wants.Contains(pack.Id+":"+n));
                if(count>0 && count!=pack.Plugins.Length)throw new InvalidDataException("modSetChanged");
                if(pack.Enabled==(count>0))continue;
                changes.Add(()=>{
                    pack.Toggle(lib);
                    undo.Push(()=>ModPackage.List(lib).Single(p=>p.Id==pack.Id).Toggle(lib));
                });
            }
            try{foreach(var apply in changes)apply();}
            catch{while(undo.Count>0)undo.Pop()();throw;}
        }
        public static string Journal(ModLibrary lib)=>Path.Combine(lib.Root,"switch.pending.ini");
        public static bool Pending(ModLibrary lib)
        {
            string path=Journal(lib);
            Files.PlainParents(path);
            return File.Exists(path);
        }
        public static string Preview(ModLibrary lib,Bag saved)
        {
            var names=Entries(lib).Where(e=>saved.ContainsKey(Files.Hash(Files.Utf8.GetBytes(e.Item1))))
                .Select(e=>Path.GetFileName(e.Item3)).ToList();
            if(saved.Get("format")!="1" || names.Count!=saved.Count-1)throw new InvalidDataException("modSetChanged");
            return string.Join("\n",names);
        }
        public static void Switch(ModLibrary lib,Bag target)
        {
            if(Pending(lib))throw new InvalidDataException("modRecovery");
            var before=Snapshot(lib);
            string file=Journal(lib);
            before.Save(file,"");
            try
            {
                Restore(lib,target);
                if(!Snapshot(lib).Same(target))throw new InvalidDataException("modSetChanged");
                File.Delete(file);
            }
            catch
            {
                Restore(lib,before);
                if(Snapshot(lib).Same(before))File.Delete(file);
                throw;
            }
        }
        public static void Recover(ModLibrary lib)
        {
            if(!Pending(lib))return;
            string file=Journal(lib);
            var prior=Bag.Read(file,true);
            Restore(lib,prior);
            if(!Snapshot(lib).Same(prior))throw new InvalidDataException("modSetChanged");
            File.Delete(file);
        }
        public static long Bytes(string path,int depth=0)
        {
            if(depth>32)throw new InvalidDataException("unsafePath");
            if(!Directory.Exists(path))return 0;
            Files.PlainParents(path);
            long count=0;
            foreach(var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                if((item.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("unsafePath");
                count=checked(count+(item is FileInfo f?f.Length:Bytes(item.FullName,depth+1)));
            }
            return count;
        }
    }

    internal sealed partial class Shell
    {
        string modProfile;
        string ModProfiles=>Path.Combine(store.User,"ModProfiles");
        string ModFile(string id)
        {
            if(!Files.ValidId(id))throw new InvalidDataException("badFile");
            string file=Path.Combine(ModProfiles,id+".ini");
            Files.PlainParents(file);
            return file;
        }
        // Never infer an enabled plugin from a filename or a different profile.
        Bag ReadSet(string id,out string name)
        {
            var data=Bag.Read(ModFile(id),true);
            name=data.Get("Name");
            if(!Files.ValidName(name))throw new InvalidDataException("badFile");
            data.Remove("Name");
            return data;
        }
        void CreateSet(ModLibrary lib)
        {
            string name=Ask(T("modNewSet"),T("modEmptySet"),"");
            if(name==null)return;
            if(!Files.ValidName(name))throw new InvalidDataException("badFile");
            string id=Files.Id();
            var empty=new Bag{{"Name",name},{"format","1"}};
            empty.Save(ModFile(id),"");
            modProfile=id;
        }
        void ModSet(ModLibrary lib,bool load)
        {
            if(modProfile==null){Tell(T("Mods"),T("modNoSet"));return;}
            var saved=ReadSet(modProfile,out string name);
            var data=load?saved:ModSets.Snapshot(lib);
            var list=ModSets.Preview(lib,data);
            if(!Confirm(name,T(load?"modLoadHint":"modSaveHint")+"\n\n"+(list==""?T("modDisabled"):list),T(load?"modLoad":"modSave")))return;
            if(load)ModSets.Switch(lib,data);
            else {data["Name"]=name;data.Save(ModFile(modProfile));}
        }
        FrameworkElement SetPanel()
        {
            var list=new List<Item>();
            Files.PlainParents(ModProfiles);
            if(Directory.Exists(ModProfiles))
            foreach(string path in Directory.EnumerateFiles(ModProfiles,"*.ini"))
            {
                string id=Path.GetFileNameWithoutExtension(path);
                if(!Files.ValidId(id))continue;
                ReadSet(id,out string name);
                list.Add(new Item(id,name));
            }
            if(!list.Any(i=>i.Id==modProfile))modProfile=null;
            list.Insert(0,new Item("",T("modPick")));
            var pick=Pick(T("modSets"),list,modProfile??"",id=>{modProfile=id==""?null:id;});
            var actions=new List<Button>{
                Act(T("modNewSet"),()=>ModAction(CreateSet)),
                Act(T("modSave"),()=>ModAction(lib=>ModSet(lib,false))),
                Act(T("modLoad"),()=>ModAction(lib=>ModSet(lib,true))),
                Act(T("modUpdates"),CheckModUpdates),Act(T("modManual"),CheckManualRelease)};
            var legacy=ModSets.PathFor(store);
            if(File.Exists(legacy))actions.Add(Act(T("modLegacy"),()=>ModAction(lib=>{
                Files.PlainParents(legacy);
                var old=Bag.Read(legacy,true);
                string names=ModSets.Preview(lib,old);
                if(Confirm(T("modLegacy"),T("modLoadHint")+"\n\n"+names,T("modLoad")))ModSets.Switch(lib,old);
            })));
            return Section(T("modSets"),Line(T("modPick"),T("modIndependent"),pick),Actions(actions.ToArray()));
        }
        async void StorageReport()
        {
            if(busy || scanning || playing || modal)return;
            busy=true;Status();
            try
            {
                var folders=new[]{store.Cache,Path.Combine(store.User,"Mods"),Path.Combine(store.User,"Backups"),
                    Path.Combine(store.User,"ComponentBackups")};
                var sizes=await Task.Run(()=>{
                    var lib=new ModLibrary(store.User);
                    long previous=ModSets.Bytes(Path.Combine(lib.Root,"Previous"))+
                        ModPackage.List(lib).Sum(p=>p.HistoryBytes());
                    return folders.Select(p=>ModSets.Bytes(p)).Concat(new[]{previous}).ToArray();
                });
                var labels=new[]{"diskCache","Mods","saveBackup","modulePrevious","modPrevious"};
                string body=string.Join("\n",labels.Select((s,i)=>T(s)+"   "+(sizes[i]/1048576.0).ToString("N1")+" MiB"));
                Tell(T("diskReport"),body+"\n\n"+T("diskExplain"));
            }
            catch(Exception e){Explain(e);}
            finally{busy=false;Status();}
        }
    }
}
