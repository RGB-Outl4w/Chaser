using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    internal sealed partial class Shell
    {
        Button releaseButton;
        bool updating;

        Button ReleaseButton()
        {
            releaseButton=Act("v"+PlayerUpdate.Current+"  ·  "+T("updateCheck"),CheckPlayer);
            releaseButton.Height=36;
            releaseButton.FontSize=13;
            releaseButton.Padding=new Thickness(4,3,4,3);
            releaseButton.Background=Paint(Transparent);
            releaseButton.BorderThickness=new Thickness(0);
            releaseButton.Foreground=Paint(Muted);
            return releaseButton;
        }

        async void CheckPlayer()
        {
            if(busy || scanning || modal || playing)return;
            if(Dirty){Tell(T("updateCheck"),T("updateSave"));return;}
            busy=updating=true;
            Status();
            try
            {
                var update=await Task.Run(PlayerUpdate.Check);
                if(update==null){Tell(T("updateCheck"),T("updateCurrent",PlayerUpdate.Current));return;}
                if(!Confirm(T("updateCheck"),T("updateOffer",PlayerUpdate.Current,update.Version),T("updateInstall")))return;
                var start=await Task.Run(update.Stage);
                if(Dirty || playing || scanning)throw new IOException();
                using(var child=Process.Start(start))
                    if(child==null)throw new IOException();
                busy=updating=false;
                Close();
            }
            catch(Exception){Tell(T("updateCheck"),T("updateFailed"));}
            finally {busy=updating=false;if(IsVisible)Status();}
        }
    }

    internal sealed class PlayerUpdate
    {
        const string Repo="RGB-Outl4w/Chaser";
        internal static readonly string Current=typeof(PlayerUpdate).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;
        internal string Version;
        Downloads.Asset asset;
        const long Limit=512L*1024*1024;
        static readonly string[] Core={
            "Chaser.exe","LICENSE.txt","NOTICES.txt","ProviderCatalog.json","ProviderCatalog.json.sig",
            "README.en.md","README.ru.md","Languages/en.ini","Languages/ru.ini","Engine/ChaserHost.exe",
            "Engine/sdl3-license.txt","Engine/SDL3.dll","Engine/D3D12/D3D12Core.dll",
            "Engine/D3D12/LICENSE-CODE.txt","Engine/D3D12/LICENSE.txt","Engine/dlss/LICENSE.txt","Engine/dlss/nvngx_dlss.dll"
        };
        static void Require(bool ok){if(!ok)throw new InvalidDataException("updateFailed");}

        static System.Version Number(string value)
        {
            Require(Regex.IsMatch(value??"",@"\A(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2,3}\z"));
            return new System.Version(value.Split('.').Length==3?value+".0":value);
        }
        internal static PlayerUpdate Select(Downloads.Release release,string current)
        {
            Require(release.tag_name.StartsWith("v",StringComparison.Ordinal));
            var version=release.tag_name.Substring(1);
            if(Number(version)<=Number(current.Split('-')[0]))return null;
            var a=release.assets.SingleOrDefault(x=>x.name=="Chaser-"+version+"-win-x64.zip");
            Require(a!=null && a.size>0 && a.size<=Limit && Regex.IsMatch(a.digest??"",@"\Asha256:[a-fA-F0-9]{64}\z"));
            return new PlayerUpdate{Version=version,asset=a};
        }
        internal static PlayerUpdate Check()=>Select(Downloads.Latest(Repo),Current);

        internal static void Extract(string archive,string dest,string version,string digest)
        {
            Require(!Directory.Exists(dest));
            using(var file=File.OpenRead(archive))
            {
                Require(Files.Hash(file).Equals(digest,StringComparison.OrdinalIgnoreCase));
                file.Position=0;
                using(var zip=new ZipArchive(file,ZipArchiveMode.Read))
                {
                    Require(zip.Entries.Count>=Core.Length && zip.Entries.Count<=128);
                    var prefix=zip.Entries[0].FullName.Split('/')[0]+"/";
                    Require(prefix=="Chaser-"+version+"-win-x64/" || prefix=="Chaser-win-x64/");
                    long remaining=Limit;
                    var buffer=new byte[65536];
                    foreach(var entry in zip.Entries)
                    {
                        Require(entry.FullName.StartsWith(prefix,StringComparison.Ordinal));
                        var rel=entry.FullName.Substring(prefix.Length);
                        // Optional providers are managed separately and never extracted here.
                        if(rel.StartsWith("Components/",StringComparison.Ordinal))continue;
                        Require(Core.Contains(rel) && entry.Length>0 && entry.Length<=remaining);
                        remaining-=entry.Length;
                        string path=Path.Combine(dest,rel);
                        Files.PlainParents(path);
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                        using(var input=entry.Open())
                        {
                            int n;
                            while((n=input.Read(buffer,0,buffer.Length))>0)
                            {
                                Require(output.Length+n<=entry.Length);
                                output.Write(buffer,0,n);
                            }
                            Require(output.Length==entry.Length);
                        }
                    }
                    Require(Core.All(k=>File.Exists(Path.Combine(dest,k))));
                }
            }
            Require(FileVersionInfo.GetVersionInfo(Path.Combine(dest,"Chaser.exe")).ProductVersion==version);
        }

        internal ProcessStartInfo Stage()
        {
            string root=Files.Root;
            Files.PlainParents(root);
            Require(Process.GetProcessesByName("ChaserHost").Length==0);
            string dir=Path.Combine(root,".update-"+Files.Id());
            Require(!Directory.Exists(dir));
            Directory.CreateDirectory(dir);
            var zip=Path.Combine(dir,"player.zip");
            try
            {
                Downloads.FileFrom("https://github.com/"+Repo+"/releases/download/v"+Version+"/"+asset.name,zip,asset.size);
                Require(new FileInfo(zip).Length==asset.size);
                Extract(zip,Path.Combine(dir,"next"),Version,asset.digest.Substring(7));
            }
            finally {if(File.Exists(zip))File.Delete(zip);}
            var helper=Path.Combine(dir,"Restart.exe");
            File.Copy(Path.Combine(root,"Chaser.exe"),helper);
            var start=new ProcessStartInfo(helper,"--finish-update"){UseShellExecute=false,WorkingDirectory=dir};
            start.EnvironmentVariables["CHASER_UPDATE_PID"]=Process.GetCurrentProcess().Id.ToString();
            start.EnvironmentVariables["CHASER_UPDATE_PIN"]=Fingerprint(Path.Combine(dir,"next"));
            return start;
        }

        internal static string Fingerprint(string dir)
        {
            Files.PlainParents(dir);
            return Files.Hash(Files.Utf8.GetBytes(string.Concat(Core.Select(k=>{
                string path=Path.Combine(dir,k);
                Files.PlainParents(path);
                return Files.Hash(path);
            }))));
        }

        [DllImport("ktmw32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern IntPtr CreateTransaction(IntPtr a,IntPtr u,uint c,uint i,uint f,uint ms,string d);
        [DllImport("ktmw32.dll")] static extern bool CommitTransaction(IntPtr t);
        [DllImport("ktmw32.dll")] static extern bool RollbackTransaction(IntPtr t);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern bool MoveFileTransactedW(string src,string dst,IntPtr cb,IntPtr context,uint flags,IntPtr t);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr t);

        internal static void Exchange(string root,string incoming,string backup,string pin)
        {
            Require(Fingerprint(incoming)==pin && !Directory.Exists(backup));
            foreach(string k in Core)
            {
                string live=Path.Combine(root,k);
                Files.PlainParents(live);
                Require(File.Exists(live));
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(backup,k)));
            }
            Files.PlainParents(backup);
            var tx=CreateTransaction(IntPtr.Zero,IntPtr.Zero,0,0,0,30000,"Chaser player update");
            Require(tx!=new IntPtr(-1));
            bool done=false;
            try
            {
                foreach(string k in Core)
                {
                    var path=Path.Combine(root,k);
                    Require(MoveFileTransactedW(path,Path.Combine(backup,k),IntPtr.Zero,IntPtr.Zero,0,tx));
                    Require(MoveFileTransactedW(Path.Combine(incoming,k),path,IntPtr.Zero,IntPtr.Zero,0,tx));
                }
                Require(CommitTransaction(tx));
                done=true;
            }
            finally{if(!done)RollbackTransaction(tx);CloseHandle(tx);}
        }

        internal static int Finish()
        {
            var dir=new DirectoryInfo(Files.Root);
            string pin=Environment.GetEnvironmentVariable("CHASER_UPDATE_PIN");
            if(!Regex.IsMatch(dir.Name,@"\A\.update-[0-9a-f]{32}\z") || pin==null ||
                !int.TryParse(Environment.GetEnvironmentVariable("CHASER_UPDATE_PID"),out int pid) || dir.Parent==null)return 2;
            Environment.SetEnvironmentVariable("CHASER_UPDATE_PID",null);
            Environment.SetEnvironmentVariable("CHASER_UPDATE_PIN",null);
            string root=dir.Parent.FullName,live=Path.Combine(root,"Chaser.exe");
            string backup=Path.Combine(dir.FullName,"previous");
            try
            {
                Require(Files.Hash(live)==Files.Hash(Assembly.GetExecutingAssembly().Location));
                try{using(var parent=Process.GetProcessById(pid))Require(parent.WaitForExit(20000));}
                catch(ArgumentException){} // Parent already exited.
                using(var guard=new Mutex(false,@"Local\ChaserLauncher-v1"))
                {
                    if(!Program.AcquireStartup(guard,2000))return 2;
                    try
                    {
                        Require(Process.GetProcessesByName("ChaserHost").Length==0);
                        string old=Fingerprint(root);
                        Exchange(root,Path.Combine(dir.FullName,"next"),backup,pin);
                        try
                        {
                            Require(Fingerprint(root)==pin);
                            using(var p=Process.Start(new ProcessStartInfo(live){WorkingDirectory=root,UseShellExecute=false}))
                                Require(p!=null);
                        }
                        catch
                        {
                            Exchange(root,backup,Path.Combine(dir.FullName,"failed"),old);
                            throw;
                        }
                    }
                    finally{guard.ReleaseMutex();}
                }
                return 0;
            }
            catch
            {
                MessageBox.Show(new Locale(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName=="ru"?"ru":"en").T("updateFailed"),"Chaser");
                return 2;
            }
        }
    }
}
