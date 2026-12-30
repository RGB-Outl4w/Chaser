using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace Chaser
{
    internal static partial class Checks
    {
        internal static string PluginZip(string dir,byte version,params string[] files)
        {
            string path=Path.Combine(dir,Files.Id()+".zip");
            using(var zip=ZipFile.Open(path,ZipArchiveMode.Create))
            foreach(string name in files)
            {
                if(ModLibrary.Plugin(Path.GetFileName(name)))
                {
                    string tmp=Path.Combine(dir,Files.Id());
                    TestPlugin(tmp,version);
                    zip.CreateEntryFromFile(tmp,name);File.Delete(tmp);
                }
                else using(var stream=zip.CreateEntry(name).Open())stream.WriteByte(version);
            }
            return path;
        }

        static void VerifyPackages(Store s,Gpu gpu)
        {
            string work=Path.Combine(Output,Files.Id());
            Directory.CreateDirectory(work);
            using(var mixed=new ModArchive(PluginZip(work,1,"Bundle/First.dll","Bundle/VISE.MOD.JSON")))
                Check(mixed.HasViseManifest && mixed.Plugins.SequenceEqual(new[]{"First.dll"}),"manifest hint retains native inventory");
            using(var ordinary=new ModArchive(PluginZip(work,1,"First.dll","other.vise.mod.json")))
                Check(!ordinary.HasViseManifest,"manifest hint requires exact leaf name");
            Reject(()=>{using(var ignored=new ModArchive(PluginZip(work,1,"pkg/vise.mod.json","pkg/plugins/First.dll"))){}},
                "modsZipManifestLayout");
            Reject(()=>{using(var ignored=new ModArchive(PluginZip(work,1,"vise.mod.json","../escape"))){}},
                "modsZipUnsafe");
            var lib=new ModLibrary(s.User);
            string first=PluginZip(work,1,"Bundle/First.dll","Bundle/Extra.asi","Bundle/data/packs/demo.panim","Bundle/user.ini");
            using(var zip=new ModArchive(first))
            {
                Check(zip.Count==4 && zip.Plugins.Length==2,"ZIP inventory");
                ModPackage.Install(lib,zip);
                try{ModPackage.Install(lib,zip);throw new Exception("package conflict accepted");}
                catch(InvalidDataException ex){Check(ex.Message=="modsZipConflict","package ownership");}
            }
            var pack=ModPackage.List(lib).Single();
            Check(pack.Enabled && File.Exists(Path.Combine(pack.Folder,@"data\packs\demo.panim")),"nested assets");
            string old=pack.Folder;
            File.WriteAllText(Path.Combine(old,"user.ini"),"my settings");
            File.Copy(Path.Combine(old,"First.dll"),Path.Combine(old,"Unlisted.dll"));
            using(var selection=new ModSelection(s.User))
            {
                var plan=Runtime.Plan(s,gpu,new Session(),true);
                Check(plan.EnvironmentVariables["LARP_NO_MODS"]=="1","packages skipped on Play");
                selection.Apply(plan);
                string names=plan.EnvironmentVariables["CHASER_MOD_FILES"];
                Check(names.Split('|').Length==2 && names.Contains(pack.Relative+@"\First.dll") &&
                    !names.Contains("Unlisted"),"only declared plugins selected");
            }
            pack.Toggle(lib);
            pack=ModPackage.List(lib).Single();
            using(var zip=new ModArchive(PluginZip(work,2,"First.dll","New.dll","user.ini","assets/sub/file.dat")))
                ModPackage.Install(lib,zip,pack);
            pack=ModPackage.List(lib).Single();
            Check(!pack.Enabled && pack.CanRestore && File.ReadAllText(Path.Combine(pack.Folder,"user.ini"))=="my settings" &&
                !File.Exists(Path.Combine(pack.Folder,"Extra.asi")),"ZIP update keeps settings, state, removes stale plugin");
            pack.Restore(lib);
            pack=ModPackage.List(lib).Single();
            Check(pack.Folder==old && !pack.Enabled,"atomic revision rollback");
            pack.Remove();
            pack=ModPackage.List(lib).Single();
            Check(pack.Removed && !pack.Enabled,"package removal");
            pack.Restore(lib);
            pack=ModPackage.List(lib).Single();
            Check(!pack.Removed && !pack.Enabled,"safe package restore");
            pack.Toggle(lib);
            pack=ModPackage.List(lib).Single();
            TestPlugin(Path.Combine(pack.Folder,"First.dll"),3);
            try{using(var bad=new ModSelection(s.User))throw new Exception("changed package plugin accepted");}
            catch(InvalidDataException ex){Check(ex.Message=="modsZipChanged","changed package refused");}
            using(var zip=new ModArchive(PluginZip(work,3,"First.dll","Extra.asi","data","data/collision")))
            {
                try{ModPackage.Install(lib,zip,pack);throw new Exception("broken update accepted");}
                catch(IOException){}
                Check(ModPackage.List(lib).Single().Folder==old,"failed update preserved current");
            }
            pack.Remove();
            foreach(string bad in new[]{"../bad","/root","test:stream","CON.txt","aux./x","a/../two","run.exe",
                "One.DLL","D:/root","xinput1_4.dll","bin/second.asi","folder/trail. ","sneaky.lnk"})
            {
                try{using(var z=new ModArchive(PluginZip(work,1,"one.dll",bad)))throw new Exception("accepted "+bad);}
                catch(InvalidDataException ex){Check(bad!="xinput1_4.dll" || ex.Message=="modsZipLoader","ZIP rejected "+bad);}
            }
        }
    }
}
