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
    internal sealed partial class Store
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
        // Populated only on a disposable benchmark store.
        internal string BenchmarkCache { get; }

        // A benchmark never persists a profile, launcher.ini or instance.ini.
        // Keep the scratch paths short for deep title save names on .NET 4.
        internal Store(string folder,Store original,Bag profile,string benchmarkCache)
        {
            Root=Path.GetFullPath(folder);
            User=Path.Combine(Root,"local");
            BenchmarkCache=benchmarkCache;
            Global=new Bag();
            Install=new Bag{["Location"]=Path.Combine(Root,"state")};
            foreach(string k in new[]{"Game","Shaders","Adapter","Display"})Install[k]=original.Install.Get(k);
            Saved=profile.Copy();
        }
        public string Cache => BenchmarkCache??Path.Combine(DataRoot,"cache");
        public string Metrics => Path.Combine(InstanceDir,"Sessions");
        public string LastGood => Path.Combine(InstanceDir,"last-good.ini");
        public string Pending => Path.Combine(InstanceDir,"pending.ini");
        public string Bindings
        {
            get
            {
                if(BenchmarkCache!=null)return Path.Combine(User,"bindings.ini");
                string current=BindingPath(Saved.Get("Layout"));
                // Keep existing F10 edits and forward-compatible keys in their original file.
                if(Saved.Get("Layout")=="Frontier" && !File.Exists(current))
                {
                    string legacy=BindingPath(Profiles.LegacyFrontier);
                    if(File.Exists(legacy))return legacy;
                }
                return current;
            }
        }
        string BindingPath(string layout) =>
            Path.Combine(InstanceDir,"Bindings",ProfileId+"-"+layout+".ini");
        public string SettingsFile => Path.Combine(InstanceDir,"instance.ini");
        string StateFile => Path.Combine(User,"launcher.ini");
        public string Resolve(string path)
        {
            if (string.IsNullOrEmpty(path)) return Path.Combine(Root,"Storage",InstanceId);
            if (!Path.IsPathRooted(path)) throw new InvalidDataException("unsafePath");
            return Path.GetFullPath(path);
        }
        public bool Recovered { get; private set; }
        string stateStamp,installStamp,profileStamp,stateBackup;
        public Store(string root, string language,Func<string,bool,bool> offerRecovery=null,
            Func<bool> offerState=null,Func<string,string,bool> offerRepair=null)
        {
            Root=Path.GetFullPath(root);
            User=Path.Combine(Root, "User");
            if (Files.InCheckout(root)) throw new InvalidDataException("unsafePath");
            bool newUser=!Directory.Exists(User);
            Files.Writable(User);
            bool restored=false;
            try
            {
                Global=Bag.Read(StateFile,false,out stateStamp);
                if(stateStamp!="" && !Files.ValidId(InstanceId))throw new InvalidDataException("badFile");
            }
            catch(Exception e) when (Damaged(e) && stateStamp!="" && offerState!=null)
            {
                if(!offerState())throw;
                // Retain every original byte in the same atomic replace as
                // the new state. Do not recover any persisted consent flags.
                stateBackup=StateFile+".unreadable-"+Files.Id()+".bak";
                Global=new Bag();
                restored=true;
            }
            if(Global.Count==0)
            {
                Global["Language"]=language;
                var available=Instances();
                if(available.Count==1)SelectInstance(available[0].Id,offerRecovery,offerRepair);
                else NewInstance("01",newUser && !restored && stateStamp=="");
                Recovered|=restored;
            }
            else SelectInstance(InstanceId,offerRecovery,offerRepair);
        }
        void WriteGlobal(Bag next)
        {
            next.Save(StateFile,stateStamp,stateBackup);
            stateStamp=Files.Hash(Files.Utf8.GetBytes(next.Encode()));
            stateBackup=null;
        }
        public void SaveGlobal()=>WriteGlobal(Global);
        public void SaveInstall()
        {
            Install.Save(SettingsFile,installStamp);
            installStamp=Files.Hash(Files.Utf8.GetBytes(Install.Encode()));
        }
        static void ValidateId(string id) { if (!Files.ValidId(id)) throw new InvalidDataException("badFile"); }
        public void NewInstance(string name)=>NewInstance(name,false);
        void NewInstance(string name,bool firstInstall)
        {
            if (!Files.ValidName(name)) throw new InvalidDataException("badName");
            string id = Files.Id(), pid = Files.Id();
            var install = new Bag { ["Name"]=name.Trim(), ["Profile"]=pid, ["Adapter"]="auto" };
            var p=firstInstall?Universal.Initial():Profiles.Defaults();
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
        public void SelectInstance(string id,Func<string,bool,bool> offerRecovery=null,Func<string,string,bool> offerRepair=null)
        {
            ValidateId(id);
            string dir=Path.Combine(User,"Instances",id);
            Files.Plain(dir);
            var install=Bag.Read(Path.Combine(dir,"instance.ini"),true,out var originalInstall);
            string originalProfile="";
            ValidateId(install.Get("Profile"));
            string profiles=Path.Combine(dir,"Profiles");
            bool recovered=false;
            Bag p;
            var path=Path.Combine(profiles,install["Profile"]+".ini");
            Files.PlainParents(profiles);
            try {p=LoadProfile(path,out originalProfile);}
            catch(Exception e) when (Damaged(e) && (offerRecovery!=null || offerRepair!=null))
            {
                var repaired=offerRepair==null?null:RepairCandidate(path);
                if(repaired!=null)
                {
                    if(!offerRepair(Global.Get("Language","en"),repaired["Name"]))throw;
                    p=repaired;
                }
                else
                {
                    Bag good=null;
                    try {good=LoadProfile(Path.Combine(dir,"last-good.ini"));}
                    catch(Exception invalid) when (Damaged(invalid)) {}
                    if(offerRecovery==null || !offerRecovery(Global.Get("Language","en"),good!=null))throw;
                    p=good??Profiles.Defaults();
                    if(good==null)p["Name"]="01";
                }
                install["Profile"]=Files.Id();
                p.Save(Path.Combine(profiles,install["Profile"]+".ini"),"");
                originalProfile=Files.Hash(Files.Utf8.GetBytes(p.Encode()));
                install.Save(Path.Combine(dir,"instance.ini"),originalInstall);
                originalInstall=Files.Hash(Files.Utf8.GetBytes(install.Encode()));
                recovered=true;
            }
            var g=Global.Copy();
            g["Instance"]=id;
            if (!g.Same(Global))WriteGlobal(g);
            installStamp=originalInstall;profileStamp=originalProfile;
            Global=g; Install=install; Saved=p; Recovered=recovered;
        }
        public List<Item> Instances()
        {
            string root=Path.Combine(User,"Instances");
            var list=new List<Item>();
            if(!Directory.Exists(root))return list;
            Files.Plain(root);
            foreach(string path in Directory.GetDirectories(root))
            {
                string key=Path.GetFileName(path);
                if(!Files.ValidId(key))continue;
                Files.Plain(path);
                try
                {
                    var item=Bag.Read(Path.Combine(path,"instance.ini"),true);
                    if(Files.ValidId(item.Get("Profile")) && Files.ValidName(item.Get("Name")))
                        list.Add(new Item(key,item["Name"]));
                }
                catch(Exception bad) when (Damaged(bad)) {}
            }
            return list.OrderBy(x=>x.Name).ToList();
        }
        public List<Item> ProfileList(List<Item> generated=null)
        {
            var items=new List<Item>();
            foreach(string f in Directory.GetFiles(ProfileDir,"*.ini"))
            {
                string id=Path.GetFileNameWithoutExtension(f);
                if(!Files.ValidId(id))continue;
                try
                {
                    var profile=LoadProfile(f);
                    var item=new Item(id,profile.Get("Name"));
                    items.Add(item);
                    if(generated!=null && Universal.Optimized(profile))generated.Add(item);
                }
                catch(Exception damaged) when (Damaged(damaged)) {}
            }
            return items.OrderBy(x=>x.Name).ToList();
        }
        public static Bag LoadProfile(string file)=>LoadProfile(file,out _);
        static Bag LoadProfile(string file,out string stamp)
        {
            Files.Plain(file);
            var p=Profiles.Defaults();
            var saved=Bag.Read(file,true,out stamp);
            if (!Files.ValidName(saved.Get("Name"))) throw new InvalidDataException("badFile");
            Profiles.MigrateLayout(saved);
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
            ValidateId(id);
            var p=LoadProfile(Path.Combine(ProfileDir,id+".ini"),out var stamp);
            var install=Install.Copy();
            install["Profile"]=id;
            install.Save(SettingsFile,installStamp);
            installStamp=Files.Hash(Files.Utf8.GetBytes(install.Encode()));
            profileStamp=stamp;
            Install=install; Saved=p;
        }
        public void Save(Bag p)
        {
            Profiles.Validate(p);
            if (!Files.ValidName(p.Get("Name"))) throw new InvalidDataException("badName");
            p.Save(ProfileFile,profileStamp);
            profileStamp=Files.Hash(Files.Utf8.GetBytes(p.Encode()));
            Saved=p.Copy();
        }
        // Preserve the source profile when a player tries a built-in tier.
        // Only explicit Save/Play commits a separate profile. Further tier
        // changes within it use the normal optimistic save path.
        internal void SaveChoice(Bag draft,string baseName)
        {
            var next=draft.Copy();next.SeparateDraft=false;
            if(Universal.Selected(next)=="")Universal.Clear(next);
            if(!Universal.Separate(Saved,draft)){Save(next);return;}
            var used=ProfileList().Select(item=>item.Name).ToList();
            string name=baseName;
            for(int n=2;used.Contains(name,StringComparer.CurrentCultureIgnoreCase);n++)
                name=baseName+" "+n;
            Duplicate(next,name);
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
            if(Files.Hash(target)!=profileStamp)throw new InvalidDataException("settingsChanged");
            var next=ProfileList().FirstOrDefault(p=>p.Id!=ProfileId);
            if (next == null) throw new InvalidDataException("lastProfile");
            SelectProfile(next.Id);
            File.Delete(target); // Never touches an instance or its data.
        }
        public Bag Overlay(Bag p,Bag other)
        {
            var b=p.Copy();
            Universal.Clear(b);
            foreach (string k in p.Keys.Where(Profiles.PortableKey)) b.Remove(k);
            b.Merge(Profiles.Import(Profiles.Export(other)));
            return b;
        }
        // A text editor or an interrupted write can damage one F10 row. Use
        // only unambiguous rows, and back up the bytes before replacing them.
        Bag BindingDocument(out string stamp,out bool damaged)
        {
            damaged=false;
            stamp="";
            Bag map;
            string text="";
            try {map=Bag.Read(Bindings,false,out stamp,out text);}
            catch(Exception e) when (Damaged(e) && stamp!="")
            {
                damaged=true;
                map=new Bag();
                var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach(var line in text.Split('\n'))
                {
                    try
                    {
                        foreach(var pair in Bag.Parse(line,true))
                            if(!seen.Add(pair.Key))map.Remove(pair.Key);
                            else map[pair.Key]=pair.Value;
                    }
                    catch(InvalidDataException){}
                }
            }
            foreach(string key in Profiles.Map(Saved).Keys)
            {
                if(key=="Prompts" || !map.TryGetValue(key,out var value) || Profiles.ValidBinding(key,value))continue;
                damaged=true;
                map.Remove(key);
            }
            return map;
        }
        public bool WriteBindings()
        {
            var doc=BindingDocument(out string stamp,out bool damaged);
            doc.Merge(Profiles.Map(Saved));
            doc.Save(Bindings,stamp,damaged?Bindings+".unreadable-"+Files.Id()+".bak":null);
            return damaged;
        }
        public bool ReadBindings()
        {
            if(!File.Exists(Bindings))return false;
            var ini=BindingDocument(out _,out bool damaged);
            var p=Saved.Copy();
            foreach(var key in Profiles.Map(p).Keys)
                if(key!="Prompts" && ini.TryGetValue(key,out var s))Profiles.SetBinding(p,key,s);
            if(!Saved.Same(p))Save(p);
            return damaged;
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
