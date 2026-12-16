using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Chaser
{
    internal static partial class Package
    {
        public static string BuiltPack => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Chaser","ShaderPacks",Files.Hash(Files.Utf8.GetBytes(string.Join("\n",Manifest.Where(r=>r[0]=="pack")
                .OrderBy(r=>r[1],StringComparer.Ordinal).Select(r=>r[2])))).Substring(0,16),"shader-replace");

        // A selected ZIP is data only. Extract just the verified inputs by the
        // embedded names, never by an archive-supplied path. No scripts or DLLs.
        static void InputsFromZip(string zip,string dir)
        {
            using(var file=ZipFile.OpenRead(zip))
            {
                const string folder="shaders/replace/";
                var entries=new Dictionary<string,ZipArchiveEntry>(StringComparer.Ordinal);
                foreach(var e in file.Entries)
                {
                    if(e.Name=="" || e.FullName.EndsWith("/",StringComparison.Ordinal))continue;
                    if(!e.FullName.EndsWith("/"+folder+e.Name,StringComparison.Ordinal) &&
                        e.FullName!=folder+e.Name)continue;
                    if(entries.ContainsKey(e.Name))throw new InvalidDataException("sourceMismatch");
                    entries.Add(e.Name,e);
                }
                foreach(var row in Manifest.Where(r=>r[0]=="source"))
                {
                    if(!entries.TryGetValue(row[1],out var entry) || entry.Length>5*Space.MiB || entry.Length<1)
                        throw new InvalidDataException("sourceMismatch");
                    byte[] data=new byte[(int)entry.Length];
                    using(var input=entry.Open())
                    {
                        int n=0;
                        while(n<data.Length)
                        {
                            int count=input.Read(data,n,data.Length-n);
                            if(count==0)throw new InvalidDataException("sourceMismatch");
                            n+=count;
                        }
                        if(input.ReadByte()!=-1)throw new InvalidDataException("sourceMismatch");
                    }
                    // GitHub source archives use LF. The reference build uses CRLF.
                    if(Files.Hash(data)!=row[2])
                    {
                        data=Files.Utf8.GetBytes(Files.Utf8.GetString(data).Replace("\r\n","\n").Replace("\n","\r\n"));
                        if(Files.Hash(data)!=row[2])throw new InvalidDataException("sourceMismatch");
                    }
                    File.WriteAllBytes(Path.Combine(dir,row[1]),data);
                }
            }
        }

        public static string Compiler()
        {
            string sdk=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                @"Windows Kits\10\bin\10.0.26100.0\x64");
            if(!new[]{"dxc.exe","dxcompiler.dll","dxil.dll"}.All(n=>File.Exists(Path.Combine(sdk,n))))
                throw new InvalidDataException("sdkMissing");
            return Path.Combine(sdk,"dxc.exe");
        }
        static void Compile(string compiler,string file,string output)
        {
            string[] parts=Path.GetFileName(file).Split('.');
            string profile=parts[1]=="compute"?"cs_6_6":parts[1]=="pixel"?"ps_6_6":parts[1]=="mesh"?"ms_6_6":"vs_6_6";
            string opt=parts[0]=="191ecaed66eea3b1"?"-Od":"-O3";
            var start=new ProcessStartInfo(compiler,"-nologo -T "+profile+" -E main -HV 2021 "+opt+
                " -Qstrip_reflect "+Chaser.Runtime.Quote(file)+" -Fo "+Chaser.Runtime.Quote(output))
                { UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(compiler),CreateNoWindow=true,
                  RedirectStandardError=true,RedirectStandardOutput=true };
            using(var proc=new Process {StartInfo=start})
            {
                proc.OutputDataReceived+=(s,e)=>{};proc.ErrorDataReceived+=(s,e)=>{};
                proc.Start();proc.BeginOutputReadLine();proc.BeginErrorReadLine();
                Chaser.Runtime.WaitProbe(proc,60000);
                if(proc.ExitCode!=0)throw new InvalidDataException("buildFailed");
            }
        }
        static void CleanTemporary(string folder)
        {
            if(!Directory.Exists(folder))return;
            Files.Plain(folder);
            foreach(string file in Directory.GetFiles(folder)) { Files.Plain(file);File.Delete(file); }
            Directory.Delete(folder);
        }
        static void CheckDestination(string parent)
        {
            if(Files.InCheckout(parent) || Files.Nested(parent,Files.Root))throw new InvalidDataException("unsafePath");
            Files.PlainParents(parent);
        }
        static void CheckScratch(string parent)
        {
            if(Space.Available(parent,out _)<512*Space.MiB)throw new InvalidDataException("setupDisk");
            Files.Writable(parent);
        }
        static string ReadyPack(string parent)
        {
            if(!Directory.Exists(parent))return null;
            foreach(string path in new[]{Path.Combine(parent,"shader-replace")}
                .Concat(Directory.EnumerateDirectories(parent,"shader-replace-*").Take(16)))
            {
                if(!Directory.Exists(path))continue;
                try { CheckManifest(path,"pack",true);return path; }
                catch(InvalidDataException) {}
            }
            return null;
        }
        public static string MakePack(string archive,string parent,Action<int,int> progress,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            CheckDestination(parent);
            string existing=ReadyPack(parent);
            if(existing!=null)return existing;
            CheckScratch(parent);
            return CompilePack(archive,parent,progress,cancel,Compiler());
        }

        static string CompilePack(string archive,string parent,Action<int,int> progress,CancellationToken cancel,string compiler)
        {
            cancel.ThrowIfCancellationRequested();
            string input=Path.Combine(parent,"source-"+Files.Id()),output=Path.Combine(parent,"output-"+Files.Id());
            string ready=Path.Combine(parent,"shader-replace");
            if(Directory.Exists(ready))ready+="-"+Files.Id();
            try
            {
                Directory.CreateDirectory(input);Directory.CreateDirectory(output);
                try {InputsFromZip(archive,input);}
                catch(Exception e) when (e is InvalidDataException || e is ArgumentException)
                {throw new InvalidDataException("sourceMismatch");}
                var rows=Manifest.Where(r=>r[0]=="pack").ToList();
                int total=rows.Count(r=>r[1].EndsWith(".dxil")),done=0;
                foreach(var p in rows)
                {
                    cancel.ThrowIfCancellationRequested();
                    string dest=Path.Combine(output,p[1]);
                    if(p[1].EndsWith(".dxil"))
                    {
                        Compile(compiler,Path.Combine(input,Path.ChangeExtension(p[1],"hlsl")),dest);
                        progress(++done,total);
                    }
                    else File.Copy(Path.Combine(input,p[1]),dest);
                }
                try { CheckManifest(output,"pack",true); }
                catch(InvalidDataException) {throw new InvalidDataException("buildFailed");}
                cancel.ThrowIfCancellationRequested();
                Directory.Move(output,ready);
                return ready;
            }
            finally {CleanTemporary(input);CleanTemporary(output);}
        }
    }

    internal sealed partial class Shell
    {
        CancellationTokenSource building;
        string buildStatus="";
        double buildFraction;
        bool NeedsShaders => problem=="badShaders" || problem=="missingSidecar";
        void BuildShaders()=>StartPreparation(false);
        void PrepareAutomatically()=>StartPreparation(true);

        async void StartPreparation(bool online)
        {
            if(busy || scanning || modal)return;
            string path=null,compiler=null;
            if(online)
            {
                compiler=Package.InstalledCompiler();
                if(compiler==null)
                {
                    var terms=Design.Act(T("sdkTerms"),()=>{
                        try { Process.Start(new ProcessStartInfo("https://aka.ms/WinSDKLicenseURL"){UseShellExecute=true}); }
                        catch(Exception){Tell(T("attention"),"https://aka.ms/WinSDKLicenseURL");}
                    });
                    if(!Dialog(T("prepareAuto"),T("consentTools"),T("acceptDownload"),terms))return;
                }
                else if(!Confirm(T("prepareAuto"),T("consentSource"),T("download")))return;
            }
            else
            {
                if(!Confirm(T("buildPack"),T("buildExplain"),T("chooseSource")))return;
                try { Package.Compiler(); }catch(Exception e){Explain(e);return;}
                var pick=new Microsoft.Win32.OpenFileDialog{Title=T("chooseSource"),Filter="ZIP|*.zip",CheckFileExists=true};
                if(pick.ShowDialog(this)!=true)return;
                path=pick.FileName;
            }

            busy=true;building=new CancellationTokenSource();
            buildStatus=T("verifySource");buildFraction=0;Status();
            void Report(string key,int n,int total)=>Dispatcher.Invoke(()=>{
                buildStatus=key=="compileSource"?T(key,n,total):T(key);
                if(key=="fetchTools" || key=="fetchSources")
                    buildStatus+=total>0?"   "+(int)(100.0*n/total)+"%":n>0?"   "+(n/1048576.0).ToString("0.0")+" MiB":"";
                buildFraction=total>0?(double)n/total:0;
                Status();
            });
            try
            {
                string parent=Path.GetDirectoryName(Package.BuiltPack);
                string pack=await Task.Run(()=>online
                    ? Package.Prepare(parent,compiler,Report,building.Token)
                    : Package.MakePack(path,parent,(n,total)=>Report("compileSource",n,total),building.Token));
                building.Token.ThrowIfCancellationRequested();
                string old=store.Install.Get("Shaders");
                store.Install["Shaders"]=pack;
                try {store.SaveInstall();}
                catch {store.Install["Shaders"]=old;throw;}
            }
            catch(OperationCanceledException) {return;}
            catch(Exception e) {Tell(T("attention"),T(Error(e)));return;}
            finally {building.Dispose();building=null;busy=false;buildStatus="";buildFraction=0;Status();}
            await Scan(false,false,true);
        }
    }
}
