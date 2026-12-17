using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Threading;

namespace Chaser
{
    internal static partial class Package
    {
        const string Sources="https://codeload.github.com/skuza-oss/vodka/zip/d29b40a85bc365f48fc734868b724cc357fd8242";
        const string Tools="https://api.nuget.org/v3-flatcontainer/microsoft.windows.sdk.cpp/10.0.26100.7705/microsoft.windows.sdk.cpp.10.0.26100.7705.nupkg";
        // One contiguous range contains all three deflated Redist/D3D/x64 entries.
        // These offsets are specific to this exact package. A mirror ignoring Range
        // may return the full pinned package. Neither response is trusted by size.
        const int First=55123776, Last=68227927, FullSize=160402494;
        const string RangeHash="EAB433F3AE78E8B9120DB45B618BCBABC37156F782879A7FC04CCA7394C84732";
        const string FullHash="FF455660BEE071A744715A9665666FA29C07681579D3D815959A9EEC5A556424";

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

        static void Fetch(string path,bool tools,Action<string,int,int> report,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            // The launcher uses the .NET Framework compiler directly. Legacy
            // framework defaults can otherwise negotiate only TLS 1.0.
            ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
            var req=(HttpWebRequest)WebRequest.Create(tools?Tools:Sources);
            req.UserAgent="Chaser-ShaderSetup/1.0.3-dev";
            req.AllowAutoRedirect=false;
            req.Timeout=30000;
            req.ReadWriteTimeout=30000;
            if(tools)req.AddRange(First,Last);
            string stage=tools?"fetchTools":"fetchSources";
            report(stage,0,0);
            cancel.ThrowIfCancellationRequested();
            using(var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel))
            using(limit.Token.Register(req.Abort))
            {
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                try
                {
                    using(var response=(HttpWebResponse)req.GetResponse())
                    {
                        bool range=tools && response.StatusCode==HttpStatusCode.PartialContent;
                        if(range ? response.Headers["Content-Range"]!="bytes 55123776-68227927/160402494" :
                            response.StatusCode!=HttpStatusCode.OK)throw new InvalidDataException("downloadFailed");
                        int max=tools?(range?Last-First+1:FullSize):32*1024*1024;
                        if(response.ContentLength>max)throw new InvalidDataException("downloadMismatch");
                        using(var data=response.GetResponseStream())
                        using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                        {
                            var buffer=new byte[65536];
                            int total=0,last=0;
                            while(true)
                            {
                                cancel.ThrowIfCancellationRequested();
                                int read=data.Read(buffer,0,buffer.Length);
                                if(read==0)break;
                                total+=read;
                                if(total>max)throw new InvalidDataException("downloadMismatch");
                                output.Write(buffer,0,read);
                                if(total-last>=512*1024)
                                {
                                    last=total;
                                    report(stage,total,(int)response.ContentLength);
                                }
                            }
                            if(total==0 || (tools && total!=max) ||
                                (response.ContentLength>=0 && total!=response.ContentLength))
                                throw new InvalidDataException("downloadMismatch");
                        }
                    }
                }
                catch(Exception e) when(e is WebException || e is IOException || e is ObjectDisposedException)
                {
                    cancel.ThrowIfCancellationRequested();
                    throw new InvalidDataException("downloadFailed",e);
                }
            }
        }

        internal static string ExtractTools(string path,string folder)
        {
            bool full=new FileInfo(path).Length==FullSize;
            if(Files.Hash(path)!=(full?FullHash:RangeHash))throw new InvalidDataException("downloadMismatch");
            using(var stream=File.OpenRead(path))
            {
                void Extract(string name,int offset,int size,string hash)
                {
                    stream.Position=offset-(full?0:First);
                    string file=Path.Combine(folder,name);
                    using(var input=new DeflateStream(stream,CompressionMode.Decompress,true))
                    using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                        input.CopyTo(output);
                    if(new FileInfo(file).Length!=size || Files.Hash(file)!=hash)
                        throw new InvalidDataException("downloadMismatch");
                }
                Extract("dxc.exe",55123776,250224,"9F436434F844BC5BB50995148D121DDA3DC1738C2B98B8B997B8A71C80CCAD7E");
                Extract("dxcompiler.dll",60089142,14316920,"B855EE494C60A5DD0638D4574BC4D728C87FAC5D415B9BE3122058B5ADEFDA77");
                Extract("dxil.dll",67550341,1509744,"2AE215743CA9C9C5CCFE4D53856E582C234A300A3186FC987C1D2BBE0738C50A");
            }
            return Path.Combine(folder,"dxc.exe");
        }

        public static string Prepare(string parent,string installed,Action<string,int,int> report,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            CheckDestination(parent);
            string existing=ReadyPack(parent);
            if(existing!=null)return existing;
            CheckScratch(parent);
            string scratch=Path.Combine(parent,"setup-"+Files.Id());
            try
            {
                Files.Writable(scratch);
                string zip=Path.Combine(scratch,"sources.zip");
                Fetch(zip,false,report,cancel);
                if(installed==null)
                {
                    string tools=Path.Combine(scratch,"tools.bin");
                    Fetch(tools,true,report,cancel);
                    cancel.ThrowIfCancellationRequested();
                    report("verifyTools",0,0);
                    installed=ExtractTools(tools,scratch);
                }
                report("verifySource",0,0);
                return CompilePack(zip,parent,(n,total)=>report("compileSource",n,total),cancel,installed);
            }
            finally {CleanTemporary(scratch);}
        }
    }
}
