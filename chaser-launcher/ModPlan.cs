using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace Chaser
{
    // Reviewed release metadata. No file names, dependency rules or destinations from search results.
    internal sealed class ModRecipe
    {
        public readonly string Repo,Tag,Asset,File,Hash,PluginHash;
        public readonly ProviderCatalog.Copy Description;
        public readonly int Size;
        public readonly ModRecipe[] Needs;
        internal ModRecipe(string repo,string tag,string asset,string file,int size,string hash,ProviderCatalog.Copy description,string pluginHash,params ModRecipe[] needs)
        {
            Repo=repo;Tag=tag;Asset=asset;File=file;Size=size;Hash=hash.ToUpperInvariant();
            Description=description;PluginHash=pluginHash.ToUpperInvariant();Needs=needs;
        }
        public string Url=>"https://github.com/"+Repo+"/releases/download/"+Tag+"/"+Asset;
        public static ModRecipe[] Catalog=>ProviderCatalog.Current.Plans;
        public static ModRecipe Hook=>Catalog.FirstOrDefault(x=>string.Equals(x.File,ProviderCatalog.Current.loader,StringComparison.OrdinalIgnoreCase));
        public static ModRecipe Lookup(string repo)=>Catalog.FirstOrDefault(x=>string.Equals(x.Repo,repo,StringComparison.OrdinalIgnoreCase));
        public static HashSet<ModRecipe> Dependencies(IEnumerable<ModRecipe> selected)
        {
            var required=new HashSet<ModRecipe>();
            void Visit(ModRecipe root)
            {
                foreach(var dep in root.Needs)if(required.Add(dep))Visit(dep);
            }
            foreach(var mod in selected)Visit(mod);
            return required;
        }

        public static void CheckDependencies(string[] enabled)
        {
            foreach(var mod in Catalog)
                if(enabled.Contains(mod.File,StringComparer.OrdinalIgnoreCase) &&
                    mod.Needs.Any(d=>!enabled.Contains(d.File,StringComparer.OrdinalIgnoreCase)))
                    throw new InvalidDataException("browseMissing");
        }

        public void Stage(string dir,Action<string,string,long> download)
        {
            string target=Path.Combine(dir,File),archive=Path.Combine(dir,Asset);
            download(Url,archive,Size);
            if(new FileInfo(archive).Length!=Size || Files.Hash(archive)!=Hash)throw new InvalidDataException("downloadMismatch");
            if(Asset!=File)
            using(var zip=ZipFile.OpenRead(archive))
            {
                // Never unpack the installer, bundled menus, helper scripts or other files.
                var files=zip.Entries.Where(x=>string.Equals(x.Name,File,StringComparison.OrdinalIgnoreCase)).ToArray();
                if(files.Length!=1 || files[0].Length<1 || files[0].Length>32*1024*1024)throw new InvalidDataException("downloadMismatch");
                using(var input=files[0].Open())
                using(var output=System.IO.File.Open(target,FileMode.CreateNew,FileAccess.Write))
                {
                    var buf=new byte[65536];
                    int n;
                    while((n=input.Read(buf,0,buf.Length))>0)
                    {
                        if(output.Length+n>files[0].Length)throw new InvalidDataException("downloadMismatch");
                        output.Write(buf,0,n);
                    }
                    if(output.Length!=files[0].Length)throw new InvalidDataException("downloadMismatch");
                }
            }
            ModLibrary.Validate(target);
            if(Files.Hash(target)!=PluginHash)throw new InvalidDataException("downloadMismatch");
        }
    }

    internal sealed class ModPlan
    {
        public readonly List<ModRecipe> Add=new List<ModRecipe>();
        public readonly List<ModRecipe> Keep=new List<ModRecipe>();
        readonly Dictionary<string,string> hashes=new Dictionary<string,string>();
        readonly ModLibrary lib;
        public bool Exact(ModRecipe m)=>hashes[m.File]==m.PluginHash;
        public ModPlan(ModLibrary library,IEnumerable<ModRecipe> selected)
        {
            lib=library;
            var disabled=lib.Entries(false).Concat(ModPackage.List(lib).Where(p=>!p.Removed).SelectMany(p=>p.Plugins));
            var conflicts=new HashSet<string>(disabled,StringComparer.OrdinalIgnoreCase);
            var active=new HashSet<string>(lib.Entries(true),StringComparer.OrdinalIgnoreCase);
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var mod in selected)Visit(mod,conflicts,active,seen);
        }
        void Visit(ModRecipe mod,HashSet<string> conflicts,HashSet<string> active,HashSet<string> seen)
        {
            if(Add.Contains(mod) || Keep.Contains(mod))return;
            if(!seen.Add(mod.File) || conflicts.Contains(mod.File))throw new InvalidDataException("browseConflict");
            foreach(var dep in mod.Needs)Visit(dep,conflicts,active,seen);
            if(active.Contains(mod.File))
            {
                string path=lib.FileFor(mod.File,true);
                ModLibrary.Validate(path);
                hashes[mod.File]=Files.Hash(path);
                Keep.Add(mod);
            }
            else Add.Add(mod);
        }
        // All bytes are checked before the first move. Never replace a user's file.
        public void Install(string dir,Action<string,string,long> download,Func<bool> ready)
        {
            Files.PlainParents(dir);
            if(Directory.Exists(dir))throw new InvalidDataException();
            Directory.CreateDirectory(dir);
            try
            {
                var staged=new Dictionary<ModRecipe,string>();
                foreach(var mod in Add)
                {
                    mod.Stage(dir,download);
                    staged[mod]=Files.Hash(Path.Combine(dir,mod.File));
                }
                var current=new ModPlan(lib,Keep.Concat(Add));
                if(!ready() || current.Add.Count!=Add.Count || current.Keep.Count!=Keep.Count ||
                    Keep.Any(x=>!current.Keep.Contains(x) || hashes[x.File]!=current.hashes[x.File]))
                    throw new InvalidDataException("browseConflict");
                Files.PlainParents(lib.Root);
                Directory.CreateDirectory(lib.Root);
                var added=new Stack<ModRecipe>();
                try
                {
                    foreach(var mod in Add)
                    {
                        string temp=Path.Combine(dir,mod.File);
                        if(Files.Hash(temp)!=staged[mod])throw new InvalidDataException("downloadMismatch");
                        File.Move(temp,lib.FileFor(mod.File,true));
                        added.Push(mod);
                    }
                }
                catch
                {
                    foreach(var mod in added)
                    {
                        string path=lib.FileFor(mod.File,true);
                        if(File.Exists(path) && Files.Hash(path)==staged[mod])File.Move(path,Path.Combine(dir,mod.File));
                    }
                    throw;
                }
            }
            finally{Files.PlainParents(dir);Directory.Delete(dir,true);}
        }
    }
}
