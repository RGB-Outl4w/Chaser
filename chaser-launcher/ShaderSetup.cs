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
                    if(!entries.TryGetValue(row[1],out var entry))
                        throw new InvalidDataException("sourceMismatch");
                    byte[] data=ReadEntry(entry);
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

        public static string InstalledCompiler()
        {
            try
            {
                string exe=Compiler(),dir=Path.GetDirectoryName(exe);
                if(Files.Hash(exe)=="7C6918A0E2D4E437629FA8549F5CE800970494780F363BBBE1E3D3034F435AEE" &&
                    Files.Hash(Path.Combine(dir,"dxcompiler.dll"))=="78B5E21A91707B4A567EF281A519C52A45B709561202F54C5AD79C5A315847ED" &&
                    Files.Hash(Path.Combine(dir,"dxil.dll"))=="77E039C905030A641E53658A008B74E90635A5EA9B6B79EABD0F2003BDFCA59A")
                    return exe;
            }
            catch(Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException) {}
            return null;
        }

        static byte[] ReadEntry(ZipArchiveEntry entry)
        {
            if(entry.Length<1 || entry.Length>5*Space.MiB)throw new InvalidDataException("sourceMismatch");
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
            return data;
        }

        static string Compiler()
        {
            string sdk=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                @"Windows Kits\10\bin\10.0.26100.0\x64");
            if(!new[]{"dxc.exe","dxcompiler.dll","dxil.dll"}.All(n=>File.Exists(Path.Combine(sdk,n))))
                throw new InvalidDataException("sdkMissing");
            return Path.Combine(sdk,"dxc.exe");
        }
        internal static bool CompilerWarning(string line)=>line!=null &&
            (line.IndexOf(": warning:",StringComparison.OrdinalIgnoreCase)>=0 ||
             line.StartsWith("warning:",StringComparison.OrdinalIgnoreCase));
        static void Compile(string compiler,string file,string output,Action<int> warnings=null)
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
                int count=0;
                DataReceivedEventHandler consume=(s,e)=>{if(CompilerWarning(e.Data))Interlocked.Increment(ref count);};
                proc.OutputDataReceived+=consume;proc.ErrorDataReceived+=consume;
                proc.Start();proc.BeginOutputReadLine();proc.BeginErrorReadLine();
                Chaser.Runtime.WaitProbe(proc,60000);
                // WaitProbe drains both pipes. Keep only the count after exit.
                warnings?.Invoke(count);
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
        internal static string Prepared(string parent)
        {
            CheckDestination(parent);
            return ReadyPack(parent);
        }

        internal static string AcceptPrepared(string folder,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if(Files.Nested(folder,Files.Root))throw new InvalidDataException("unsafePath");
            CheckManifest(folder,"pack",true);
            cancel.ThrowIfCancellationRequested();
            return folder;
        }

        static string ReadyPack(string parent)
        {
            if(!Directory.Exists(parent))return null;
            foreach(string path in new[]{Path.Combine(parent,"shader-replace")}
                .Concat(Directory.EnumerateDirectories(parent,"shader-replace-*")))
            {
                if(!Directory.Exists(path))continue;
                try { CheckManifest(path,"pack",true);return path; }
                catch(InvalidDataException) {}
            }
            return null;
        }
        internal static void ActivatePack(Store store,string folder,CancellationToken cancel)
        {
            AcceptPrepared(folder,cancel);
            string old=store.Install.Get("Shaders");
            store.Install["Shaders"]=folder;
            try {store.SaveInstall();}
            catch {store.Install["Shaders"]=old;throw;}
        }

        internal static string BackupName => "Chaser-shaders-"+Directory.GetParent(BuiltPack).Name+".zip";

        internal static void BackupPack(string folder,string path,CancellationToken cancel,Action<int> progress=null)
        {
            CheckManifest(folder,"pack",true);
            Files.PlainParents(Path.GetDirectoryName(path));
            if(File.Exists(path) || Files.Nested(path,folder))throw new InvalidDataException("unsafePath");
            string temp=path+"."+Files.Id()+".partial";
            try
            {
                int done=0;
                using(var file=ZipFile.Open(temp,ZipArchiveMode.Create))
                foreach(var row in Manifest.Where(r=>r[0]=="pack"))
                {
                    cancel.ThrowIfCancellationRequested();
                    string source=Path.Combine(folder,row[1]);
                    Files.Plain(source);
                    byte[] data=File.ReadAllBytes(source);
                    if(Files.Hash(data)!=row[2])throw new InvalidDataException("badShaders");
                    var e=file.CreateEntry("shader-replace/"+row[1]);
                    e.LastWriteTime=new DateTimeOffset(2000,1,1,0,0,0,TimeSpan.Zero);
                    using(var output=e.Open())output.Write(data,0,data.Length);
                    progress?.Invoke(++done);
                }
                cancel.ThrowIfCancellationRequested();
                File.Move(temp,path);
            }
            finally {if(File.Exists(temp))File.Delete(temp);}
        }

        internal static bool IsBackup(string archive)
        {
            Files.PlainParents(archive);
            if(new FileInfo(archive).Length>128*Space.MiB)throw new InvalidDataException("sourceMismatch");
            try
            {
                using(var file=ZipFile.OpenRead(archive))
                    return file.Entries.Any(e=>e.FullName.StartsWith("shader-replace/",StringComparison.Ordinal));
            }
            catch(InvalidDataException){throw new InvalidDataException("sourceMismatch");}
        }

        static void RestorePack(string archive,string output,CancellationToken cancel)
        {
            var rows=Manifest.Where(r=>r[0]=="pack").ToDictionary(r=>"shader-replace/"+r[1],StringComparer.Ordinal);
            using(var file=ZipFile.OpenRead(archive))
            {
                if(file.Entries.Count!=rows.Count)throw new InvalidDataException("sourceMismatch");
                foreach(var entry in file.Entries)
                {
                    cancel.ThrowIfCancellationRequested();
                    if(!rows.TryGetValue(entry.FullName,out var row))throw new InvalidDataException("sourceMismatch");
                    rows.Remove(entry.FullName);
                    byte[] data=ReadEntry(entry);
                    if(Files.Hash(data)!=row[2])throw new InvalidDataException("sourceMismatch");
                    File.WriteAllBytes(Path.Combine(output,row[1]),data);
                }
            }
        }

        public static string MakePack(string archive,string parent,Action<int,int> progress,CancellationToken cancel)
            =>Prepare(archive,parent,(k,n,t)=>{if(k=="compileSource")progress(n,t);},cancel);

        internal static string Prepare(string archive,string parent,Action<string,int,int> report,
            CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            CheckDestination(parent);
            if(string.IsNullOrEmpty(archive) || !File.Exists(archive))throw new InvalidDataException("sourceMismatch");
            string input=Path.Combine(parent,"source-"+Files.Id());
            try
            {
                return StageVerifiedPack(parent,cancel,output=>{
                    Directory.CreateDirectory(input);
                    report("verifySource",0,0);
                    cancel.ThrowIfCancellationRequested();
                    bool backup=IsBackup(archive);
                    try
                    {
                        if(backup)RestorePack(archive,output,cancel);
                        else InputsFromZip(archive,input);
                    }
                    catch(Exception e) when (e is InvalidDataException || e is ArgumentException)
                    {throw new InvalidDataException("sourceMismatch");}
                    cancel.ThrowIfCancellationRequested();
                    if(!backup)
                    {
                        string compiler=InstalledCompiler()??throw new InvalidDataException("sdkMissing");
                        var rows=Manifest.Where(r=>r[0]=="pack").ToList();
                        int total=rows.Count(r=>r[1].EndsWith(".dxil")),done=0;
                        foreach(var p in rows)
                        {
                            cancel.ThrowIfCancellationRequested();
                            string dest=Path.Combine(output,p[1]);
                            if(p[1].EndsWith(".dxil"))
                            {
                                Compile(compiler,Path.Combine(input,Path.ChangeExtension(p[1],"hlsl")),dest);
                                report("compileSource",++done,total);
                            }
                            else File.Copy(Path.Combine(input,p[1]),dest);
                        }
                    }
                });
            }
            finally {CleanTemporary(input);}
        }

        // All producers write only to an unpublished sibling. Until a new
        // contract is approved, only the complete pinned manifest can pass.
        internal static string StageVerifiedPack(string parent,CancellationToken cancel,Action<string> produce)
        {
            cancel.ThrowIfCancellationRequested();
            CheckDestination(parent);
            CheckScratch(parent);
            string output=Path.Combine(parent,"output-"+Files.Id());
            try
            {
                Directory.CreateDirectory(output);
                produce(output);
                cancel.ThrowIfCancellationRequested();
                Files.Plain(output);
                try { CheckManifest(output,"pack",true); }
                catch(InvalidDataException) {throw new InvalidDataException("buildFailed");}
                string ready=Path.Combine(parent,"shader-replace");
                if(Directory.Exists(ready))ready+="-"+Files.Id();
                cancel.ThrowIfCancellationRequested();
                Directory.Move(output,ready);
                return ready;
            }
            finally {CleanTemporary(output);}
        }
    }

    internal sealed partial class Shell
    {
        CancellationTokenSource building;
        readonly Stopwatch preparationClock=new Stopwatch();
        string buildStatus="";
        double buildFraction;
        bool NeedsShaders => problem=="badShaders" || problem=="missingSidecar";
        async void BackupShaders()
        {
            if(busy || scanning || modal)return;
            var pick=new Microsoft.Win32.SaveFileDialog{Title=T("backupPack"),Filter="ZIP|*.zip",
                FileName=Package.BackupName,OverwritePrompt=false};
            if(pick.ShowDialog(this)!=true)return;
            string folder=store.Install.Get("Shaders"),file=pick.FileName;
            if(File.Exists(file)){Tell(T("attention"),T("backupExists"));return;}
            busy=true;building=new CancellationTokenSource();preparationClock.Restart();
            buildStatus=T("backupPack");Status();
            try {await Task.Run(()=>Package.BackupPack(folder,file,building.Token));}
            catch(OperationCanceledException){return;}
            catch(Exception e){Explain(e);return;}
            finally {EndPreparation();}
            Tell(T("backupPack"),T("backupSaved",file));
        }

        void EndPreparation()
        {
            preparationClock.Stop();building.Dispose();building=null;
            busy=false;buildStatus="";buildFraction=0;Status();
        }

        void BuildShaders()=>StartPreparation(false);
        void FindShaders()=>StartPreparation(true);

        async void StartPreparation(bool findLocal)
        {
            if(busy || scanning || modal)return;
            string path=null,existing=null;
            string parent=Path.GetDirectoryName(Package.BuiltPack);
            if(findLocal)
            {
                busy=true;Status();
                try {existing=await Task.Run(()=>Package.FindPack());}
                catch(Exception e){Explain(e);return;}
                finally {busy=false;Status();}
                if(string.IsNullOrEmpty(existing))
                {
                    if(Confirm(T("prepareAuto"),T("noLocalPack"),T("browse")))ChooseShaders();
                    return;
                }
                if(!Confirm(T("prepareAuto"),T("reusePack",existing),T("usePack")))return;
            }
            else
            {
                if(!Confirm(T("buildPack"),T("buildExplain"),T("chooseSource")))return;
                var pick=new Microsoft.Win32.OpenFileDialog{Title=T("chooseSource"),Filter="ZIP|*.zip",CheckFileExists=true};
                if(pick.ShowDialog(this)!=true)return;
                path=pick.FileName;
            }

            busy=true;building=new CancellationTokenSource();preparationClock.Restart();
            buildStatus=T("verifySource");buildFraction=0;Status();
            void Report(string key,int n,int total)=>Dispatcher.Invoke(()=>{
                buildStatus=key=="compileSource"?T(key,n,total):T(key);
                buildFraction=total>0?(double)n/total:0;
                Status();
            });
            try
            {
                string pack=path==null?existing:await Task.Run(()=>Package.Prepare(path,parent,Report,building.Token));
                Package.ActivatePack(store,pack,building.Token);
            }
            catch(OperationCanceledException) {return;}
            catch(Exception e) {Explain(e);return;}
            finally {EndPreparation();}
            await Scan(false,false,true);
        }
    }
}
