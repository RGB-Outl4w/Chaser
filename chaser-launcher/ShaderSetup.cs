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
        public static string MakePack(string archive,string parent,Action<int,int> progress,CancellationToken cancel)
        {
            string compiler=Compiler();
            if(Files.InCheckout(parent) || Files.Nested(parent,Files.Root))throw new InvalidDataException("unsafePath");
            if(Space.Available(parent,out _)<512*Space.MiB)throw new InvalidDataException("setupDisk");
            Files.Writable(parent);
            string input=Path.Combine(parent,"source-"+Files.Id()),output=Path.Combine(parent,"output-"+Files.Id());
            string ready=Path.Combine(parent,"shader-replace");
            if(Directory.Exists(ready))
            {
                try { CheckManifest(ready,"pack",true);return ready; }
                catch(InvalidDataException) { ready+="-"+Files.Id(); } // keep an older or incomplete copy intact
            }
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
        async void BuildShaders()
        {
            if(busy || scanning || !Confirm(T("buildPack"),T("buildExplain"),T("chooseSource")))return;
            try { Package.Compiler(); }catch(Exception e){Explain(e);return;}
            var pick=new Microsoft.Win32.OpenFileDialog{Title=T("chooseSource"),Filter="ZIP|*.zip",CheckFileExists=true};
            if(pick.ShowDialog(this)!=true)return;
            busy=true;building=new CancellationTokenSource();
            buildStatus=T("verifySource");Status();
            string path=pick.FileName;
            try
            {
                string pack=await Task.Run(()=>Package.MakePack(path,Path.GetDirectoryName(Package.BuiltPack),
                    (n,total)=>Dispatcher.Invoke(()=>{buildStatus=T("compileSource",n,total);Status();}),building.Token));
                store.Install["Shaders"]=pack;store.SaveInstall();
            }
            catch(OperationCanceledException) {return;}
            catch(Exception e) {Tell(T("attention"),T(Error(e)));return;}
            finally {building.Dispose();building=null;busy=false;buildStatus="";Status();}
            await Scan(false,true,true);
        }
    }
}
