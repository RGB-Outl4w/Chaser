using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    internal static partial class Generation
    {
        public static Component[] Catalog=>new[]{Nvidia,Amd,Intel,Opti,Reconstruction,Latewarp};
    }

    internal sealed partial class Component
    {
        internal string DirectSource=>Folder=="RayReconstruction"?
            "https://raw.githubusercontent.com/NVIDIA/DLSS/9981c6350dc58c0ce21f024fd65e31e851c31689/lib/Windows_x86_64/rel/nvngx_dlssd.dll":
            Folder=="Latewarp"?"https://github.com/skuza-oss/vodka-runtimes/releases/download/latewarp-310.7/nvngx_latewarp.dll":
            "https://github.com/RGB-Outl4w/Chaser/releases/download/v1.0.4.1/Chaser-1.0.4.1-win-x64.zip";

        internal string SourceLabel=>Folder=="RayReconstruction"?"NVIDIA / DLSS":
            Folder=="Latewarp"?"skuza-oss / vodka-runtimes":
            "RGB-Outl4w / Chaser 1.0.4.1 · 119 MiB";

        // The released archive has the same twelve runtime pins. Never
        // extract its executables, scripts or any filenames from the ZIP.
        internal void Unpack(string archive,string temp)
        {
            if(Files.Hash(archive)!="5B8B6E7FADB997C0936084EBB7425985F9E274E8E746D7F4B72FA589FB0A77A1")
                throw new InvalidDataException("downloadMismatch");
            using(var zip=ZipFile.OpenRead(archive))
            foreach(string name in Names.Split('\n'))
            {
                var entry=zip.GetEntry("Chaser-1.0.4.1-win-x64/Components/"+Folder+"/"+name);
                if(entry==null || entry.Length>256L*1024*1024)throw new InvalidDataException("downloadMismatch");
                using(var input=entry.Open())
                using(var output=new FileStream(Path.Combine(temp,name),FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    input.CopyTo(output);
            }
        }

        // Verify in a sibling directory before parking a damaged installation.
        // Never merge unknown extra DLLs back into the repaired directory.
        internal string Repair(string user,string source)
        {
            Files.PlainParents(user);
            string stage=Path.Combine(user,".repair-"+Files.Id());
            string dest=Path.Combine(user,Folder);
            string parked=Path.Combine(user,"ComponentBackups",Folder+"-"+Files.Id());
            Files.PlainParents(dest);
            Files.PlainParents(parked);
            if(Directory.Exists(stage))throw new IOException();
            Directory.CreateDirectory(stage);
            try
            {
                Import(stage,source);
                if(!Verified(stage))throw new InvalidDataException("fgWrongFiles");
                bool replace=Directory.Exists(dest);
                if(replace)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(parked));
                    Directory.Move(dest,parked);
                }
                try{Directory.Move(Path.Combine(stage,Folder),dest);}
                catch
                {
                    if(replace && !Directory.Exists(dest))Directory.Move(parked,dest);
                    throw;
                }
                return replace?parked:"";
            }
            finally
            {
                Files.PlainParents(stage);
                if(Directory.Exists(stage))Directory.Delete(stage,true);
            }
        }
        internal string Download(string user)
        {
            if(DirectSource==null)throw new InvalidDataException("downloadFailed");
            string temp=Path.Combine(user,".fetch-"+Files.Id());
            Files.PlainParents(temp);
            Directory.CreateDirectory(temp);
            try
            {
                if(DirectSource.EndsWith(".zip",StringComparison.Ordinal))
                {
                    string archive=Path.Combine(temp,"bundle.zip");
                    Downloads.FileFrom(DirectSource,archive,125091832);
                    Unpack(archive,temp);
                }
                else Downloads.FileFrom(DirectSource,Path.Combine(temp,Names),256L*1024*1024);
                return Repair(user,temp);
            }
            finally{Files.PlainParents(temp);Directory.Delete(temp,true);}
        }
    }

    internal sealed partial class Shell
    {
        async Task<bool> OfferComponent(Component part)
        {
            string local=part.Bundled(store.Root),user=store.User;
            bool exists=Directory.Exists(Path.Combine(user,part.Folder));
            string intro=(exists?T("moduleRepair")+"\n\n":"")+part.Names+"\n\n";
            string backup=null;
            if(local!=null && Confirm(part.Version,intro+T("fgBundled",part.Folder),T("fgUseLocal")))
            {
                try{backup=await Task.Run(()=>part.Repair(user,local));}
                catch(InvalidDataException){Tell(part.Version,T("fgWrongFiles"));}
            }
            else if(local!=null)return false;
            if(backup==null && part.DirectSource!=null)
            {
                var manual=new CheckBox{Content=T("moduleManual"),Foreground=Paint(Ink)};
                if(!Dialog(part.Version,intro+part.SourceLabel+"\n"+T("moduleConsent"),T("moduleContinue"),manual))return false;
                if(manual.IsChecked!=true)
                {
                    try{backup=await Task.Run(()=>part.Download(user));}
                    catch(Exception){Tell(part.Version,T("moduleFallback"));}
                }
            }
            if(backup==null)
            {
                Button site=null;
                site=Act(T("fgWebsite"),()=>{
                    try{System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(part.Url){UseShellExecute=true});}
                    catch(Exception){site.Content=T("fgBrowserFailed");}
                });
                if(!Dialog(part.Version,intro+T("fgImport",part.Source,part.Folder),T("fgChoose"),site))return false;
                string path=Folder(part.Version+" · "+part.Source);
                if(path==null)return false;
                backup=await Task.Run(()=>part.Repair(user,path));
            }
            if(backup!="")Tell(part.Version,T("moduleKept")+"\n"+backup);
            return true;
        }

        async void Components()
        {
            if(busy || scanning || playing || modal || !NoOtherGame())return;
            busy=true;Status();
            try
            {
                var parts=Generation.Catalog;
                bool[] ready=await Task.Run(()=>parts.Select(p=>p.Verified(store.User)).ToArray());
                var pick=new ComboBox{MinWidth=270};
                foreach(var pair in parts.Select((p,i)=>new{p,i}))
                {
                    var p=pair.p;
                    string status=ready[pair.i]?"moduleVerified":Directory.Exists(Path.Combine(store.User,p.Folder))?
                        "moduleBroken":p.Bundled(store.Root)!=null?"moduleBundled":p.DirectSource!=null?"moduleOnline":"moduleManual";
                    pick.Items.Add(p.Version+"  ·  "+T(status));
                }
                pick.SelectedIndex=Array.FindIndex(ready,ok=>!ok);
                if(pick.SelectedIndex<0)pick.SelectedIndex=0;
                if(!Dialog(T("modules"),T("moduleHint"),T("moduleContinue"),pick) || pick.SelectedIndex<0)return;
                if(ready[pick.SelectedIndex] || await OfferComponent(parts[pick.SelectedIndex]))
                    Tell(parts[pick.SelectedIndex].Version,T("fgVerified"));
            }
            catch(Exception e){Explain(e);}
            finally{busy=false;Status();Render(true);}
        }
    }
}
