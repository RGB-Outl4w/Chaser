using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Chaser
{
    internal sealed class Item
    {
        public readonly string Id, Name;
        public Item(string id, string name) { Id=id; Name=name; }
        public override string ToString() => Name;
    }

    // Only IDs are used in paths. Profile names, even imported ones, are display text.
    internal sealed class Store
    {
        public readonly string Root, User;
        public Bag Global, Install, Saved;
        public string InstanceId => Global.Get("Instance");
        public string ProfileId => Install.Get("Profile");
        public string InstanceDir => Path.Combine(User,"Instances",InstanceId);
        public string ProfileDir => Path.Combine(InstanceDir,"Profiles");
        public string ProfileFile => Path.Combine(ProfileDir, ProfileId + ".ini");
        public string DataRoot => Resolve(Install.Get("Location"));
        public string Data => Path.Combine(DataRoot,"data");
        public string Cache => Path.Combine(DataRoot,"cache");
        public string Metrics => Path.Combine(InstanceDir,"Sessions");
        public string LastGood => Path.Combine(InstanceDir,"last-good.ini");
        public string Pending => Path.Combine(InstanceDir,"pending.ini");
        public string Bindings => Path.Combine(InstanceDir,"Bindings",ProfileId+"-"+Saved.Get("Layout")+".ini");
        public string SettingsFile => Path.Combine(InstanceDir,"instance.ini");
        string StateFile => Path.Combine(User,"launcher.ini");
        public string Resolve(string path)
        {
            if (string.IsNullOrEmpty(path)) return Path.Combine(Root,"Storage",InstanceId);
            if (!Path.IsPathRooted(path)) throw new InvalidDataException("unsafePath");
            return Path.GetFullPath(path);
        }
        public bool Recovered { get; private set; }
        public Store(string root, string language,Func<string,bool,bool> offerRecovery=null)
        {
            Root=Path.GetFullPath(root);
            User=Path.Combine(Root, "User");
            if (Files.InCheckout(root)) throw new InvalidDataException("unsafePath");
            Files.Writable(User);
            Global=Bag.Read(StateFile);
            if (Global.Count == 0)
            {
                Global["Language"]=language;
                NewInstance("01");
            }
            else SelectInstance(InstanceId,offerRecovery);
        }
        public void SaveGlobal() => Global.Save(StateFile);
        public void SaveInstall() => Install.Save(SettingsFile);
        static void ValidateId(string id) { if (!Files.ValidId(id)) throw new InvalidDataException("badFile"); }
        public void NewInstance(string name)
        {
            if (!Files.ValidName(name)) throw new InvalidDataException("badName");
            string id = Files.Id(), pid = Files.Id();
            var install = new Bag { ["Name"]=name.Trim(), ["Profile"]=pid, ["Adapter"]="auto" };
            var p=Profiles.Defaults();
            p["Name"]="01";
            var dest=Path.Combine(User,"Instances",id);
            p.Save(Path.Combine(dest,"Profiles",pid+".ini"));
            install.Save(Path.Combine(dest,"instance.ini"));
            SelectInstance(id);
        }
        // A bad value or interrupted upgrade can invalidate one profile. Never
        // overwrite that file, repair paths, or treat an I/O failure as consent.
        static bool Damaged(Exception e) => e is FileNotFoundException || e is DirectoryNotFoundException ||
            e is System.Text.DecoderFallbackException || (e is InvalidDataException && e.Message!="unsafePath");
        public void SelectInstance(string id,Func<string,bool,bool> offerRecovery=null)
        {
            ValidateId(id);
            string dir=Path.Combine(User,"Instances",id);
            Files.Plain(dir);
            var install=Bag.Read(Path.Combine(dir,"instance.ini"),true);
            ValidateId(install.Get("Profile"));
            string profiles=Path.Combine(dir,"Profiles");
            bool recovered=false;
            Bag p;
            try {p=LoadProfile(Path.Combine(profiles,install["Profile"]+".ini"));}
            catch(Exception e) when (offerRecovery!=null && Damaged(e))
            {
                Bag good=null;
                try {good=LoadProfile(Path.Combine(dir,"last-good.ini"));}
                catch(Exception invalid) when (Damaged(invalid)) {}
                if(!offerRecovery(Global.Get("Language","en"),good!=null))throw;
                p=good??Profiles.Defaults();
                if(good==null)p["Name"]="01";
                install["Profile"]=Files.Id();
                p.Save(Path.Combine(profiles,install["Profile"]+".ini"));
                install.Save(Path.Combine(dir,"instance.ini"));
                recovered=true;
            }
            var g=Global.Copy();
            g["Instance"]=id;
            if (!g.Same(Global)) g.Save(StateFile);
            Global=g; Install=install; Saved=p; Recovered=recovered;
        }
        public List<Item> Instances()
        {
            return Directory.GetDirectories(Path.Combine(User,"Instances")).Where(d=>Files.ValidId(Path.GetFileName(d)))
                .Where(d=>File.Exists(Path.Combine(d,"instance.ini")))
                .Select(d=>new Item(Path.GetFileName(d),Bag.Read(Path.Combine(d,"instance.ini")).Get("Name")))
                .OrderBy(x=>x.Name).ToList();
        }
        public List<Item> ProfileList()
        {
            var items=new List<Item>();
            foreach(string f in Directory.GetFiles(ProfileDir,"*.ini"))
            {
                string id=Path.GetFileNameWithoutExtension(f);
                if(!Files.ValidId(id))continue;
                try {items.Add(new Item(id,LoadProfile(f).Get("Name")));}
                catch(Exception damaged) when (Damaged(damaged)) {}
            }
            return items.OrderBy(x=>x.Name).ToList();
        }
        public static Bag LoadProfile(string file)
        {
            Files.Plain(file);
            var p=Profiles.Defaults();
            var saved=Bag.Read(file,true);
            if (!Files.ValidName(saved.Get("Name"))) throw new InvalidDataException("badFile");
            p.Merge(saved);
            Profiles.Validate(p);
            return p;
        }
        public Bag ReadProfile(string id)
        {
            ValidateId(id);
            return LoadProfile(Path.Combine(ProfileDir,id+".ini"));
        }
        public void SelectProfile(string id)
        {
            var p = ReadProfile(id);
            var install=Install.Copy();
            install["Profile"]=id;
            install.Save(SettingsFile);
            Install=install; Saved=p;
        }
        public void Save(Bag p)
        {
            Profiles.Validate(p);
            if (!Files.ValidName(p.Get("Name"))) throw new InvalidDataException("badName");
            p.Save(ProfileFile);
            Saved=p.Copy();
        }
        public void Duplicate(Bag source,string name)
        {
            if (!Files.ValidName(name) || ProfileList().Any(p=>String.Equals(p.Name,name.Trim(),StringComparison.CurrentCultureIgnoreCase)))
                throw new InvalidDataException("badName");
            var p = source.Copy();
            p["Name"]=name.Trim();
            Profiles.Validate(p);
            string id=Files.Id();
            p.Save(Path.Combine(ProfileDir,id+".ini"));
            SelectProfile(id);
        }
        public void DeleteSelected()
        {
            string target=ProfileFile;
            var next=ProfileList().FirstOrDefault(p=>p.Id!=ProfileId);
            if (next == null) throw new InvalidDataException("lastProfile");
            SelectProfile(next.Id);
            File.Delete(target); // Never touches an instance or its data.
        }
        public Bag Overlay(Bag p,Bag other)
        {
            var b=p.Copy();
            foreach (string k in p.Keys.Where(Profiles.PortableKey)) b.Remove(k);
            b.Merge(Profiles.Import(Profiles.Export(other)));
            return b;
        }
        // Keep unknown F10 keys on disk, but never trust them as launcher options.
        public void WriteBindings()
        {
            var doc=Bag.Read(Bindings);
            doc.Merge(Profiles.Map(Saved));
            doc.Save(Bindings);
        }
        public void ReadBindings()
        {
            if (!File.Exists(Bindings)) return;
            var ini=Bag.Read(Bindings,true);
            var p=Saved.Copy();
            foreach (var key in Profiles.Map(p).Keys)
            {
                if (key=="Prompts" || !ini.TryGetValue(key,out var s)) continue;
                if (!Profiles.ValidBinding(key,s)) throw new InvalidDataException("invalidBinding");
                Profiles.SetBinding(p,key,s);
            }
            if (!Saved.Same(p)) Save(p);
        }
        public void RecordGood() => Saved.Save(LastGood);
        public void RotateCache()
        {
            // Explicit recovery only. Keep the old directory on the same volume.
            if (!Directory.Exists(Cache)) return;
            Files.Plain(Cache);
            Directory.Move(Cache,Path.Combine(DataRoot,"cache-kept-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Files.Id().Substring(0,6)));
        }
    }
}
