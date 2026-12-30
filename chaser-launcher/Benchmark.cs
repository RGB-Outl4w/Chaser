using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Chaser
{
    // One reusable benchmark cache per installation. Each launch gets a
    // fresh copy of the title's state. No plugin directory or shared binding
    // file is ever copied and no link is used for writable data.
    internal sealed class Benchmark : IDisposable
    {
        const string Owner="Chaser isolated benchmark 1";
        readonly string workspace,root,id;
        readonly string components;
        internal readonly Store Test;
        internal readonly bool WasPrepared;
        string Marker=>Path.Combine(workspace,".isolated");
        string Ready=>Path.Combine(root,"prepared");
        bool disposed;

        public static Bag Native(Bag applied)
        {
            var p=applied.Copy();
            p["Generation"]="off";
            p["Warp"]="0";
            p["Adaptive"]="off";
            p["PanelKey"]="off";
            Profiles.Validate(p);
            if(Bindings.PanelConflicts(p,"F11").Any())throw new InvalidDataException("benchKey");
            return p;
        }

        internal Benchmark(Store original,Bag settings,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var profile=Native(settings);
            components=original.User;
            root=Path.Combine(original.DataRoot,"Benchmarks");
            id=Files.Id();
            workspace=Path.Combine(root,"run-"+id.Substring(0,16));
            if(Files.InCheckout(root) || Files.Nested(original.Root,root) || Files.Nested(root,original.User) ||
                Files.Nested(root,Path.Combine(original.Root,"Engine")) ||
                new[]{"Game","Shaders"}.Any(k=>original.Install.Get(k)!="" &&
                    (Files.Nested(root,original.Install[k]) || Files.Nested(original.Install[k],root))))
                throw new InvalidDataException("unsafePath");
            Files.PlainParents(root);
            string owner=Path.Combine(root,".chaser");
            if(Directory.Exists(root))
            {
                if(!File.Exists(owner))throw new InvalidDataException("benchUnsafe");
                Files.Plain(owner);
                if(new FileInfo(owner).Length>128 || File.ReadAllText(owner)!=Owner)throw new InvalidDataException("benchUnsafe");
            }
            else Files.Write(owner,Owner,"");
            string cache=Path.Combine(root,"cache");
            Files.PlainParents(cache);
            if(Directory.Exists(cache) && File.Exists(Ready))
            {
                Files.Plain(Ready);
                WasPrepared=new FileInfo(Ready).Length<=128 && File.ReadAllText(Ready)==Owner &&
                    Directory.EnumerateFileSystemEntries(cache).Any();
            }
            if(Directory.Exists(workspace))throw new InvalidDataException("benchUnsafe");
            Files.Write(Marker,id,"");
            try
            {
                Test=new Store(workspace,original,profile,cache);
                Space.CheckWrites(Test);
                Test.WriteBindings();
                long bytes=0;
                int files=0;
                foreach(string title in new[]{"7952987A","00000000"})
                {
                    var path=Path.Combine(original.Data,title);
                    if(!Directory.Exists(path))continue;
                    Files.PlainParents(path);
                    Copy(path,Path.Combine(Test.Data,title),0,ref bytes,ref files,cancel);
                }
            }
            catch {Dispose();throw;}
        }

        internal static void Copy(string from,string into,int depth,ref long bytes,ref int files,CancellationToken cancel,bool verify=false)
        {
            if(depth>32)throw new InvalidDataException("benchUnsafe");
            Files.Plain(from);
            Directory.CreateDirectory(into);
            foreach(var item in new DirectoryInfo(from).EnumerateFileSystemInfos())
            {
                cancel.ThrowIfCancellationRequested();
                if((item.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("unsafePath");
                string name=item.Name.ToLowerInvariant();
                if(depth==0 && name!="storage" && name!="saves" && name!="settings.ini")continue;
                if(++files>32768)throw new InvalidDataException("benchUnsafe");
                string output=Path.Combine(into,item.Name);
                if(item is DirectoryInfo)
                {
                    Copy(item.FullName,output,depth+1,ref bytes,ref files,cancel,verify);
                    continue;
                }
                using(var input=new FileStream(item.FullName,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    bytes=checked(bytes+input.Length);
                    if(bytes>2*Space.GiB || Space.Available(into,out _)<input.Length+2*Space.GiB)
                        throw new InvalidDataException("diskLow");
                    using(var dest=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        byte[] block=new byte[128*1024];
                        int n;
                        while((n=input.Read(block,0,block.Length))>0)
                        {
                            cancel.ThrowIfCancellationRequested();
                            dest.Write(block,0,n);
                        }
                    }
                    if(verify && Files.Hash(item.FullName)!=Files.Hash(output))throw new InvalidDataException("backupFailed");
                }
            }
        }

        internal ProcessStartInfo Plan(Gpu gpu,Session metrics)
        {
            if(disposed || Test.BenchmarkCache==null || !Files.Nested(Test.Cache,root) || !Files.Nested(Test.Data,workspace))
                throw new InvalidDataException("benchUnsafe");
            var plan=Runtime.Plan(Test,gpu,metrics,true,false,components);
            var e=plan.EnvironmentVariables;
            if(e["LARP_NO_MODS"]!="1" || e["LARP_MODS_DIR"]!=null || e["CHASER_OPTISCALER"]!=null ||
                e["LARP_FRAME_GENERATION"]!="0" || e["LARP_XESS_FG"]!="0" || e["LARP_FRAME_WARP"]!="off" ||
                e["LARP_INPUT_SCRIPT"]!=null || e["LARP_CACHE_DIR"]!=Test.Cache || e["LARP_DATA_DIR"]!=Test.Data ||
                !Files.Nested(e["LARP_MNK_BINDINGS"],workspace))
                throw new InvalidDataException("benchUnsafe");
            e["CHASER_BENCHMARK"]="60";
            e["LARP_PERF_OVERLAY"]="simple";
            e.Remove("CHASER_SLOW_KEYS");
            return plan;
        }

        public void MarkPrepared()
        {
            if(!disposed && !File.Exists(Ready))Files.Write(Ready,Owner,"");
        }

        static void Empty(string path)
        {
            Files.Plain(path);
            foreach(var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                Files.Plain(item.FullName);
                if(item is DirectoryInfo)Empty(item.FullName);
                else File.Delete(item.FullName);
            }
            Directory.Delete(path);
        }
        public void Dispose()
        {
            if(disposed)return;
            Files.PlainParents(workspace);
            Files.Plain(Marker);
            if(!Files.ValidId(id) || workspace!=Path.Combine(root,"run-"+id.Substring(0,16)) || !Files.Nested(workspace,root) ||
                new FileInfo(Marker).Length!=32 || File.ReadAllText(Marker)!=id)
                throw new InvalidDataException("benchUnsafe");
            Empty(workspace);
            disposed=true;
        }
    }
}
