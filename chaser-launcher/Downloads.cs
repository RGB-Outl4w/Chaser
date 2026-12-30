using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;
using System.Text.RegularExpressions;

namespace Chaser
{
    // Only public GitHub API and release endpoints. A pasted web page is
    // never fetched as a binary, and release assets are never executed here.
    internal static class Downloads
    {
        const string ReleaseHost="release-assets.githubusercontent.com";
        public static bool Allowed(Uri u,bool redirect)
        {
            if(!u.IsAbsoluteUri || u.Scheme!="https" || !u.IsDefaultPort || u.UserInfo!="" ||
                u.Fragment!="" || u.HostNameType!=UriHostNameType.Dns)return false;
            if(redirect)return u.Host==ReleaseHost || u.Host=="objects.githubusercontent.com" || u.Host=="media.githubusercontent.com";
            return u.Host=="api.github.com" || u.Host=="github.com" || u.Host=="raw.githubusercontent.com" || u.Host=="media.githubusercontent.com";
        }
        public static void Read(string url,Stream dest,long limit,bool site=false)
            =>ReadBounded(url,dest,limit,site,false);

        // Separate from asset downloads. Only a constructed API endpoint is accepted.
        internal static string MetadataUrl(string source)
        {
            if(Repo(source))source="https://github.com/"+source;
            var match=Regex.Match(source??"",@"\Ahttps://(github\.com|git\.vodka\.build|codeberg\.org)/([^/]+/[^/]+)/?\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
            string id=match.Groups[2].Value;
            if(!match.Success || !Repo(id))throw new InvalidDataException("modBadLink");
            string host=match.Groups[1].Value.ToLowerInvariant();
            return (host=="github.com"?"https://api.github.com/repos/":"https://"+host+"/api/v1/repos/")+id+"/releases/latest";
        }
        internal static string ReadTag(string json)
        {
            var value=new JavaScriptSerializer{RecursionLimit=20,MaxJsonLength=1048576}.Deserialize<Release>(json);
            if(value==null || !Token(value.tag_name))throw new InvalidDataException("modNoRelease");
            return value.tag_name;
        }
        public static string LatestTag(string source)
        {
            using(var data=new MemoryStream())
            {
                ReadBounded(MetadataUrl(source),data,1048576,false,true);
                return ReadTag(Encoding.UTF8.GetString(data.ToArray()));
            }
        }
        static void ReadBounded(string url,Stream dest,long limit,bool site,bool metadata)
        {
            ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
            Uri u=new Uri(url);
            for(int hop=0;hop<4;hop++)
            {
                if(metadata ? hop!=0 : site ? (hop!=0 || !ModSearch.AllowedPage(u)) : !Allowed(u,hop!=0))throw new InvalidDataException("downloadFailed");
                var req=(HttpWebRequest)WebRequest.Create(u);
                req.AllowAutoRedirect=false;
                req.UserAgent="Chaser/1.0.6.1";
                req.Timeout=25000;req.ReadWriteTimeout=25000;
                using(var response=(HttpWebResponse)req.GetResponse())
                {
                    if((int)response.StatusCode>=301 && (int)response.StatusCode<=308 &&
                        response.Headers["Location"]!=null)
                    {
                        u=new Uri(u,response.Headers["Location"]);continue;
                    }
                    if(response.StatusCode!=HttpStatusCode.OK || response.ContentLength>limit)
                        throw new InvalidDataException("downloadFailed");
                    long total=0;
                    var buffer=new byte[65536];
                    using(var input=response.GetResponseStream())
                    {
                        int n;
                        while((n=input.Read(buffer,0,buffer.Length))>0)
                        {
                            total+=n;
                            if(total>limit)throw new InvalidDataException("downloadMismatch");
                            dest.Write(buffer,0,n);
                        }
                    }
                    if(total==0 || response.ContentLength>=0 && total!=response.ContentLength)
                        throw new InvalidDataException("downloadMismatch");
                    return;
                }
            }
            throw new InvalidDataException("downloadFailed");
        }
        public static void FileFrom(string url,string path,long limit)
        {
            Files.PlainParents(path);
            using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                Read(url,output,limit);
        }
        internal sealed class Release
        {
            public string tag_name {get;set;}
            public Asset[] assets {get;set;}
        }
        internal sealed class Asset
        {
            public string name {get;set;}
            public string digest {get;set;}
            public long size {get;set;}
        }
        internal static bool Repo(string id)=>id!=null && Regex.IsMatch(id,@"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}\z") && !id.Contains("..");
        internal static bool Token(string name)=>name!=null && Regex.IsMatch(name,@"\A[a-zA-Z0-9_][a-zA-Z0-9_.+-]{0,126}\z") && !name.Contains("..");
        internal static Release Parse(string json)
        {
            var r=new JavaScriptSerializer{RecursionLimit=20,MaxJsonLength=1048576}.Deserialize<Release>(json);
            if(r==null || !Token(r.tag_name) || r.assets==null)throw new InvalidDataException("modNoRelease");
            r.assets=r.assets.Where(a=>a!=null && Token(a.name) && a.name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)
                && a.size>0 && a.size<=512L*1024*1024).ToArray();
            return r;
        }
        public static Release Latest(string id)
        {
            if(!Repo(id))throw new InvalidDataException("modBadLink");
            using(var json=new MemoryStream())
            {
                Read("https://api.github.com/repos/"+id+"/releases/latest",json,1048576);
                return Parse(Encoding.UTF8.GetString(json.ToArray()));
            }
        }
        internal static bool Direct(Uri u)=>Allowed(u,false) && u.Host=="github.com" && u.Query=="" &&
            Regex.IsMatch(u.AbsolutePath,@"\A/[\w-]+/[\w.-]+/releases/download/[\w.+-]+/[\w.+-]+\.zip\z",RegexOptions.IgnoreCase)
            && !u.AbsolutePath.Contains("..");
    }
}
