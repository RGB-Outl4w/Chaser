using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace Chaser
{
    internal static partial class Checks
    {
        static void ShaderRecovery(string verified,string source)
        {
            string root=Path.Combine(Output,"recovery-"+Files.Id());
            string parent=Path.Combine(root,"Шейдеры");
            Directory.CreateDirectory(root);
            string backup=Path.Combine(root,Package.BackupName);
            string corrupt=Path.Combine(root,"corrupt.zip");
            var none=CancellationToken.None;
            void Local(string stage,int n,int total)
            {
                if(stage!="verifySource")throw new Exception("unexpected compiler or network "+stage);
            }
            var story=Path.Combine(root,"Story");
            Check(Package.FindPack(story,parent)=="" && !Directory.Exists(parent) &&
                !Directory.Exists(story),"no pack, override or cache on clean installation");
            Reject(()=>Package.Prepare(null,parent,Local,none),"sourceMismatch");
            var store=new Store(Path.Combine(root,"upgrade"),"en");
            Check(store.Install.Get("Shaders")=="" && !Directory.Exists(store.Cache),"fresh profile has no shader selection or cache");
            store.Install["Shaders"]=verified;store.SaveInstall();
            Files.Write(Path.Combine(store.Cache,"keep.txt"),"keep");
            string settings=Files.Hash(store.SettingsFile),profile=Files.Hash(store.ProfileFile);
            var upgraded=new Store(store.Root,"ru");
            Check(upgraded.Install.Get("Shaders")==verified && Files.Hash(upgraded.SettingsFile)==settings &&
                Files.Hash(upgraded.ProfileFile)==profile && File.ReadAllText(Path.Combine(upgraded.Cache,"keep.txt"))=="keep",
                "copy-over preserves selection, settings, profile and cache");
            var shell=new Shell(upgraded,new Locale("en"));
            shell.VerifyRecoveryActions();
            shell.Close();
            Package.BackupPack(verified,backup,none);
            var original=Files.Hash(backup);
            Check(Package.AcceptPrepared(verified,none)==verified,"stable external pack accepted in place");
            using(var cancel=new CancellationTokenSource())
            {
                string pending=Path.Combine(root,"cancelled.zip");
                try
                {
                    Package.BackupPack(verified,pending,cancel.Token,n=>cancel.Cancel());
                    throw new Exception("cancelled backup completed");
                }
                catch(OperationCanceledException) {}
                Check(!File.Exists(pending) && !Directory.EnumerateFiles(root,"*.partial").Any() &&
                    Files.Hash(backup)==original,"cancelled backup preserves existing ZIP and removes partial");
            }
            Reject(()=>Package.BackupPack(verified,backup,none),"unsafePath");
            File.WriteAllText(corrupt,"interrupted zip");
            Reject(()=>Package.Prepare(corrupt,parent,Local,none),"sourceMismatch");
            File.Delete(corrupt);
            using(var zip=ZipFile.Open(corrupt,ZipArchiveMode.Create)) {}
            Reject(()=>Package.Prepare(corrupt,parent,Local,none),"sourceMismatch");
            Check(!Directory.EnumerateFileSystemEntries(parent).Any(),"missing sources rejected before tools");
            foreach(string replacement in new[]{"duplicate","traversal","damaged"})
            {
                File.Copy(backup,corrupt,true);
                using(var zip=ZipFile.Open(corrupt,ZipArchiveMode.Update))
                {
                    var first=zip.Entries[0].FullName;
                    string name=zip.Entries[1].FullName;
                    zip.Entries[1].Delete();
                    using(var stream=zip.CreateEntry(replacement=="traversal"?"../escaped":replacement=="duplicate"?first:name).Open())
                        stream.WriteByte(0);
                }
                Reject(()=>Package.Prepare(corrupt,parent,Local,none),"sourceMismatch");
                Check(!Directory.EnumerateFileSystemEntries(parent).Any() && !File.Exists(Path.Combine(root,"escaped")),
                    replacement+" rejected without partial pack");
            }
            // The offline suite has no source archive and must not invoke a compiler.
            if(source!=null)
            using(var abort=new CancellationTokenSource())
            {
                try
                {
                    Package.Prepare(source,parent,(key,n,total)=>{
                        if(key=="compileSource" && n==1)abort.Cancel();
                    },abort.Token);
                    throw new Exception("cancellation ignored");
                }
                catch(OperationCanceledException) {}
                Check(abort.IsCancellationRequested && !Directory.EnumerateFileSystemEntries(parent).Any(),
                    "interrupted compile leaves no selected output or staging");
            }
            using(var cancel=new CancellationTokenSource())
            {
                try
                {
                    Package.Prepare(backup,parent,(k,n,t)=>cancel.Cancel(),cancel.Token);
                    throw new Exception("cancelled restore completed");
                }
                catch(OperationCanceledException) {}
                Check(!Directory.EnumerateFileSystemEntries(parent).Any(),"cancelled restore cleared staging");
            }
            var clean=Package.Prepare(backup,Path.Combine(root,"fresh"),Local,none);
            Package.CheckManifest(clean,"pack",true);
            string legacy=Path.Combine(story,"previous","target","chaser","shader-replace");
            Directory.CreateDirectory(Path.GetDirectoryName(legacy));
            Directory.Move(clean,legacy);
            clean=legacy;
            Check(Package.FindPack(story,parent)==legacy,"offline Story discovery");
            Check(Directory.GetFiles(clean,"*.dxil").Length==108 && Directory.GetFiles(clean).Length==177,"fresh install recovered without network or compiler");
            string old=Path.Combine(parent,"shader-replace","old.dxil");
            Files.Write(old,"preserve");
            var leftover=Path.Combine(parent,"output-interrupted","partial.dxil");
            Files.Write(leftover,"partial");
            Check(Package.Prepared(parent)==null,"stale staging ignored");
            string ready=Package.Prepare(backup,parent,Local,none);
            Package.CheckManifest(ready,"pack",true);
            Check(File.ReadAllText(old)=="preserve" && Directory.GetFiles(ready).Length==177,
                "offline restore preserves previous version");
            Check(Package.FindPack(Path.Combine(root,"empty"),parent)==ready,"offline managed pack discovery");
            Reject(()=>Package.Prepare(corrupt,parent,Local,none),"sourceMismatch");
            Check(Package.Prepared(parent)==ready && upgraded.Install.Get("Shaders")==verified &&
                Files.Hash(upgraded.SettingsFile)==settings,"invalid explicit import rejected even with a valid active pack");
            Reject(()=>Package.StageVerifiedPack(parent,none,output=>{
                Files.Write(Path.Combine(output,"partial.dxil"),"incomplete");
            }),"buildFailed");
            try
            {
                Package.StageVerifiedPack(parent,none,output=>{
                    Files.Write(Path.Combine(output,"partial.dxil"),"failed");
                    throw new IOException("producer failure");
                });
                throw new Exception("producer failure ignored");
            }
            catch(IOException e) when (e.Message=="producer failure") {}
            using(var cancel=new CancellationTokenSource())
            {
                try
                {
                    Package.StageVerifiedPack(parent,cancel.Token,output=>{
                        Files.Write(Path.Combine(output,"partial.dxil"),"interrupted");
                        cancel.Cancel();
                    });
                    throw new Exception("producer cancellation ignored");
                }
                catch(OperationCanceledException) {}
            }
            Check(Package.Prepared(parent)==ready && Directory.GetDirectories(parent,"output-*").Length==1
                && File.ReadAllText(leftover)=="partial","failed and cancelled producers preserve prior selection and unrelated staging");
            using(var locked=File.Open(upgraded.SettingsFile,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                try {Package.ActivatePack(upgraded,ready,none);throw new Exception("locked settings replaced");}
                catch(IOException) {}
            }
            Check(upgraded.Install.Get("Shaders")==verified && Files.Hash(upgraded.SettingsFile)==settings,
                "failed activation preserves previous selection in memory and on disk");
            Package.ActivatePack(upgraded,ready,none);
            Check(new Store(store.Root,"en").Install.Get("Shaders")==ready && Files.Hash(store.ProfileFile)==profile,
                "verified selection persists without profile changes");
            string copy=Path.Combine(root,"copy.zip");
            Package.BackupPack(ready,copy,none);
            Check(original==Files.Hash(backup) && original==Files.Hash(copy),"reproducible personal backup");
            using(var abort=new CancellationTokenSource())
            {
                abort.Cancel();
                try {Package.AcceptPrepared(ready,abort.Token);throw new Exception("cancelled selection");}
                catch(OperationCanceledException) {}
                Check(Package.AcceptPrepared(ready,none)==ready,"cancelled selection keeps verified pack");
            }
        }
    }
}
