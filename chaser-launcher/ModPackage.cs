using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Chaser
{
    // One atomic pointer selects all plugins and assets in a revision.
    // The host never scans the package library for additional DLLs.
    internal sealed class ModPackage
    {
        readonly string dir, index;
        readonly Bag state, meta;
        public readonly string Id;
        public bool Enabled=>state.On("enabled") && !Removed;
        public bool Removed=>state.On("removed");
        public bool CanRestore=>state.Get("previous")!="";
        public string Name=>meta["name"];
        public string Repository=>Downloads.Repo(meta.Get("repo"))?meta["repo"]:"";
        public string VersionTag=>Downloads.Token(meta.Get("tag"))?meta["tag"]:"";
        public string Expected(string name)=>meta["plugin."+Array.IndexOf(Plugins,name)];
        public string[] Plugins=>meta["plugins"].Split('|');
        public string Relative=>Path.Combine("Packages",Id,state["current"]);
        public string Folder=>Path.Combine(dir,state["current"]);
        public long HistoryBytes()
        {
            Files.PlainParents(dir);
            return Directory.EnumerateDirectories(dir)
                .Where(path=>Files.ValidId(Path.GetFileName(path)) &&
                    !string.Equals(path,Folder,StringComparison.OrdinalIgnoreCase))
                .Sum(path=>ModSets.Bytes(path));
        }

        ModPackage(string path)
        {
            dir=path;
            Id=Path.GetFileName(dir);
            index=Path.Combine(dir,"package.ini");
            Files.PlainParents(index);
            state=Bag.Read(index,true);
            if(!Files.ValidId(Id) || !Files.ValidId(state["current"]) || (CanRestore && !Files.ValidId(state["previous"])))
                throw new InvalidDataException();
            string record=Folder+".ini";
            Files.PlainParents(record);
            Files.PlainParents(Folder);
            meta=Bag.Read(record,true);
            if(Plugins.Any(n=>!ModLibrary.Plugin(n)))throw new InvalidDataException();
        }
        public static IEnumerable<ModPackage> List(ModLibrary lib)
        {
            string root=Path.Combine(lib.Root,"Packages");
            Files.PlainParents(root);
            if(!Directory.Exists(root))yield break;
            foreach(string path in Directory.GetDirectories(root).OrderBy(n=>n,StringComparer.OrdinalIgnoreCase))
                if(Files.ValidId(Path.GetFileName(path)) && File.Exists(Path.Combine(path,"package.ini")))
                    yield return new ModPackage(path);
        }
        void Save(Bag next)
        {
            Files.PlainParents(index);
            if(!Bag.Read(index,true).Same(state))throw new IOException("modsRefresh");
            next.Save(index);
        }
        public void Toggle(ModLibrary lib)
        {
            if(!Enabled)CheckNames(lib,Plugins,Id);
            var next=state.Copy();
            next["enabled"]=Enabled?"0":"1";
            next.Remove("removed");
            Save(next);
        }
        public void Remove()
        {
            var next=state.Copy();next["removed"]="1";next["enabled"]="0";Save(next);
        }
        public void Restore(ModLibrary lib)
        {
            var next=state.Copy();
            if(Removed){CheckNames(lib,Plugins,Id);next.Remove("removed");}
            else
            {
                if(!CanRestore)throw new InvalidDataException();
                string record=Path.Combine(dir,state["previous"]+".ini");
                Files.PlainParents(record);
                var prior=Bag.Read(record,true);
                var old=prior["plugins"].Split('|');
                foreach(string name in old)
                {
                    if(!ModLibrary.Plugin(name))throw new InvalidDataException();
                    string file=Path.Combine(dir,state["previous"],name);
                    ModLibrary.Validate(file);
                    if(Files.Hash(file)!=prior["plugin."+Array.IndexOf(old,name)])
                        throw new InvalidDataException("modsZipChanged");
                }
                CheckNames(lib,old,Id);
                next["current"]=state["previous"];next["previous"]=state["current"];
            }
            Save(next);
        }
        static void CheckNames(ModLibrary lib,string[] plugins,string except)
        {
            var taken=new HashSet<string>(lib.Entries(true).Concat(lib.Entries(false)),StringComparer.OrdinalIgnoreCase);
            foreach(var pack in List(lib).Where(p=>p.Id!=except && !p.Removed))taken.UnionWith(pack.Plugins);
            if(plugins.Any(n=>!taken.Add(n)))throw new InvalidDataException("modsZipConflict");
        }
        public static void Install(ModLibrary lib,ModArchive zip,ModPackage old=null,string repo=null,string tag=null)
        {
            if(old!=null && !old.Plugins.Intersect(zip.Plugins,StringComparer.OrdinalIgnoreCase).Any())
                throw new InvalidDataException("modsZipMismatch");
            CheckNames(lib,zip.Plugins,old==null?null:old.Id);
            string home=old==null?Path.Combine(lib.Root,"Packages",Files.Id()):old.dir;
            string rev=Files.Id(),path=Path.Combine(home,rev);
            Files.PlainParents(path);
            if(Directory.Exists(path))throw new IOException();
            Directory.CreateDirectory(path);
            try
            {
                zip.Extract(path,old==null?null:old.Folder);
                var record=new Bag{{"name",zip.Name},{"hash",zip.Hash},{"plugins",string.Join("|",zip.Plugins)}};
                for(int i=0;i<zip.Plugins.Length;i++)record["plugin."+i]=Files.Hash(Path.Combine(path,zip.Plugins[i]));
                if(Downloads.Repo(repo) && Downloads.Token(tag)){record["repo"]=repo;record["tag"]=tag;}
                record.Save(path+".ini");
                var next=new Bag{{"current",rev},{"enabled",old==null || old.Enabled?"1":"0"}};
                if(old==null)next.Save(Path.Combine(home,"package.ini"));
                else {next["previous"]=old.state["current"];old.Save(next);}
            }
            catch
            {
                // Only this uncommitted, randomly named revision is disposable.
                Files.PlainParents(path);
                Directory.Delete(path,true);
                if(File.Exists(path+".ini"))File.Delete(path+".ini");
                throw;
            }
        }
    }
}
