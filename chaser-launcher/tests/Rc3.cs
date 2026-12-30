using System;
using System.IO;
using System.Linq;

namespace Chaser
{
    internal static partial class Checks
    {
        static void Rc3()
        {
            string root=Path.Combine(Output,Files.Id());
            Directory.CreateDirectory(root);
            var edited=Profiles.Defaults();edited["Scale"]="native";edited["Model"]="K";edited["Throttle"]="750";
            var savedCustom=Profiles.Export(edited);
            var active=Profiles.Preset(edited,"Performance");active["Throttle"]="150";active["ControllerOnly"]="1";
            Check(Profiles.Classify(active)=="Performance","pad settings preserve the active graphics tier");
            var proposal=Shell.CustomProposal(active,savedCustom);
            Check(proposal["Scale"]=="native" && proposal["Model"]=="K" && proposal["Throttle"]=="150" &&
                proposal.On("ControllerOnly") && active["Scale"]=="balanced","restore graphics without changing controls or active draft");
            foreach(string k in new[]{"Throttle","ControllerOnly","RrPreset","SonySpeaker"})savedCustom.Remove(k);
            var legacy092=Profiles.Import(savedCustom);
            Check(legacy092["RrPreset"]=="auto" && legacy092["Model"]=="K" && !legacy092.On("SonySpeaker") &&
                !legacy092.On("ControllerOnly") && legacy092["Throttle"]=="0","pre-092 profile migration");
            string pads=Path.Combine(root,"settings.ini");
            Files.Write(pads,"\uFEFF; keep\r\n[picture]\r\nfps=30\r\n[controller]\r\ncontroller_remap_cross = 2 ; keep\r\ncontroller_remap_circle = cross / A\r\n");
            var mappings=new PadMapping(pads);
            int[] driving=mappings.Read("drive");
            Check(driving[0]==1 && driving[1]==0,"empty vehicle layout inherits on-foot assignments");
            driving[2]=3;driving[3]=2;
            mappings.Save("drive",driving);
            var revised=new PadMapping(pads);
            Check(revised.Read("drive").SequenceEqual(driving) && revised.Read("foot")[2]==2 &&
                File.ReadAllText(pads).Contains("fps=30\r\n[controller]\r\n") && File.ReadAllText(pads).Contains("2 ; keep"),
                "controller context isolation, comments and other settings");
            try{mappings.Save("foot",driving);throw new Exception("stale mapping write");}
            catch(InvalidDataException ex) when(ex.Message=="settingsChanged"){}
            foreach(string k in PadMapping.Contexts)
            {
                var layout=new PadMapping(pads);
                layout.Save(k,Enumerable.Range(0,16).Reverse().ToArray());
                Check(new PadMapping(pads).Read(k).SequenceEqual(Enumerable.Range(0,16).Reverse()),"controller file round trip "+k);
            }
            var part=new Component("Sample","Demo","https://example.org","demo",new[]{"sample.dll",Files.Hash(new byte[]{1,2})});
            string source=Path.Combine(root,"src"),user=Path.Combine(root,"user");
            Directory.CreateDirectory(source);
            string sample=Path.Combine(source,"sample.dll");
            File.WriteAllBytes(sample,new byte[]{1,2});
            Check(part.Repair(user,source)=="" && part.Verified(user),"staged component setup");
            string installed=Path.Combine(user,part.Folder,"sample.dll");
            File.WriteAllBytes(installed,new byte[]{3});
            File.WriteAllBytes(sample,new byte[]{4});
            Reject(()=>part.Repair(user,source),"fgWrongFiles");
            Check(File.ReadAllBytes(installed).Single()==3,"bad repair preserves installed bytes");
            File.WriteAllBytes(sample,new byte[]{1,2});
            string parked=part.Repair(user,source);
            Check(part.Verified(user) && File.ReadAllBytes(Path.Combine(parked,"sample.dll")).Single()==3,"repair preserves damaged folder");
            foreach(string address in new[]{"file:///a","http://github.com/x/y","https://github.com.evil.example/a/b",
                "https://evil@github.com/a/b","https://github.com:9090/a/b","https://127.0.0.1/x.zip"})
                Reject(()=>new ModLink(address),"modBadLink");
            Check(!Downloads.Allowed(new Uri("https://127.0.0.1/x"),true) &&
                !Downloads.Allowed(new Uri("https://github.com.evil.example"),false),"restrict download redirects");
            Check(new ModLink("https://github.com/demo/mod/releases").Repo=="demo/mod" &&
                new ModLink("https://github.com/demo/mod/releases/download/v1/mod.zip").Direct,"repository and direct download");
            string extra=ProviderCatalog.Current.companions.First(),loader=ProviderCatalog.Current.loader;
            var release=Downloads.Parse(@"{""tag_name"":""v1.2"",""assets"":[{""name"":""mod.zip"",""size"":2},{""name"":""../a.zip"",""size"":42},{""name"":""setup.exe"",""size"":2}]}");
            var asset=release.assets.Single();
            Check(asset.name=="mod.zip" && release.tag_name=="v1.2","release asset filtering");
            asset.digest="sha256:"+Files.Hash(sample);
            ModLink.Verify(sample,asset);
            asset.digest="sha256:bad";
            Reject(()=>ModLink.Verify(sample,asset),"downloadMismatch");
            var proxy=Path.Combine(root,"xinput1_4.dll");
            TestPlugin(proxy,1);
            Reject(()=>ModLibrary.Validate(proxy),"modProxy");
            var lib=new ModLibrary(user);
            var loose=Path.Combine(root,extra);
            TestPlugin(loose,1);
            lib.Install(loose,Files.Hash(loose));
            Reject(()=>new ModSelection(user).Dispose(),"modHook");
            var hook=Path.Combine(root,loader);
            TestPlugin(hook,2);
            lib.Install(hook,Files.Hash(hook));
            using(var zip=new ModArchive(PluginZip(root,1,"demo.dll")))
                ModPackage.Install(lib,zip,null,"sample/demo","v1");
            var pkg=ModPackage.List(lib).Single();
            Check(pkg.Repository=="sample/demo" && pkg.VersionTag=="v1","source tied to package revision");
            using(var sel=new ModSelection(user))Check(sel.Summary.Contains(extra),"hook and ASI selected together");
            using(var zip=new ModArchive(PluginZip(root,2,"demo.dll")))
                ModPackage.Install(lib,zip,pkg,"sample/demo","v2");
            pkg=ModPackage.List(lib).Single();
            Check(pkg.HistoryBytes()>0 && pkg.VersionTag=="v2","updated package reports previous version bytes");
            pkg.Restore(lib);
            pkg=ModPackage.List(lib).Single();
            Check(pkg.Repository=="sample/demo" && pkg.VersionTag=="v1","rollback restores tracked release");
            Check(Downloads.MetadataUrl("org/mod")=="https://api.github.com/repos/org/mod/releases/latest" &&
                Downloads.MetadataUrl("https://codeberg.org/owner/repo/")=="https://codeberg.org/api/v1/repos/owner/repo/releases/latest" &&
                Downloads.MetadataUrl("https://git.vodka.build/u/m")=="https://git.vodka.build/api/v1/repos/u/m/releases/latest" &&
                Downloads.ReadTag("{\"tag_name\":\"v1.2.3\"}")=="v1.2.3","metadata without an asset list");
            foreach(string address in new[]{"https://codeberg.org/x/../y","https://github.com.evil.test/u/m","https://user@github.com/u/m",
                "http://github.com/u/m","https://github.com/u/m?a=b","https://github.com/u/m/releases/download/v1/test.exe"})
            {
                try{Downloads.MetadataUrl(address);throw new Exception("unexpected release endpoint");}
                catch(InvalidDataException){}
            }
            Check(Shell.CompareTag("v1.2","1.10")=="modNewer" && Shell.CompareTag("1.2.0","v1.2")=="modCurrent" &&
                Shell.CompareTag("2","1.1")=="modLocalNewer" && Shell.CompareTag("beta","nightly")=="modDifferent" &&
                Shell.SourceError(451)=="mod451" && Shell.SourceError(404)=="modUnavailable","metadata only");
            Bag set=ModSets.Snapshot(lib);
            var emptySet=new Bag{{"format","1"}};
            ModSets.Switch(lib,emptySet);
            Check(ModSets.Snapshot(lib).Same(emptySet),"new empty profile disables package and loose plugins");
            ModSets.Switch(lib,set);
            set.Save(ModSets.Journal(lib),"");
            lib.Toggle(extra,true);
            try{using(var ignored=new ModSelection(user)){} throw new Exception("incomplete set launched");}
            catch(InvalidDataException ex) when(ex.Message=="modRecovery"){}
            ModSets.Recover(lib);
            Check(!ModSets.Pending(lib) && ModSets.Snapshot(lib).Same(set),"roll back interrupted change");
            var changed=set.Copy();changed.Add(new string('f',64),new string('a',64));
            try{ModSets.Switch(lib,changed);throw new Exception("invalid set");}catch(InvalidDataException){}
            Check(!ModSets.Pending(lib) && ModSets.Snapshot(lib).Same(set),"failed change is atomic");
            pkg.Toggle(lib);
            lib.Toggle(extra,true);
            ModSets.Restore(lib,set);
            Check(ModSets.Snapshot(lib).Same(set),"restore loose plugins and packaged revision together");
            lib.Toggle(extra,true);
            File.WriteAllText(lib.FileFor(loader,true),"bad");
            try{ModSets.Restore(lib,set);throw new Exception("changed set accepted");}catch(InvalidDataException){}
            Check(!lib.Entries(true).Contains(extra),"preflight avoids partial activation");
            Check(ModSets.Bytes(lib.Root)>0,"read-only size report");
        }
    }
}
