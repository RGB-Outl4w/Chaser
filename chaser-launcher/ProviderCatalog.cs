using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Chaser
{
    // Providers supply plain data only. Transport, parsers, trust prompts and
    // file destinations stay in the launcher. No provider-defined expressions.
    internal sealed class ProviderCatalog
    {
        internal sealed class Copy
        {
            public string en {get;set;}
            public string ru {get;set;}
            public string Text(string language)=>language=="ru"?ru:en;
            public bool Valid()=>new[]{en,ru}.All(t=>!string.IsNullOrWhiteSpace(t) && t.Length<=480 &&
                !t.Any(c=>char.IsControl(c) || char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format));
        }
        internal sealed class Item
        {
            public string repo {get;set;}
            public string tag {get;set;}
            public string asset {get;set;}
            public string file {get;set;}
            public int size {get;set;}
            public string sha256 {get;set;}
            public string pluginHash {get;set;}
            public Copy description {get;set;}
            public string[] needs {get;set;}
        }
        internal sealed class Rule
        {
            public string prefix {get;set;}
            public string contains {get;set;}
            public string notice {get;set;}
        }
        public int schema {get;set;}
        public int revision {get;set;}
        public string searchHost {get;set;}
        public string route {get;set;}
        public string queryKey {get;set;}
        public string githubTopic {get;set;}
        public string[] browserHosts {get;set;}
        public string[] blockedFiles {get;set;}
        public string loader {get;set;}
        public string[] companions {get;set;}
        public Rule[] rules {get;set;}
        public Dictionary<string,Copy> guidance {get;set;}
        public Item[] recipes {get;set;}
        internal ModRecipe[] Plans=Array.Empty<ModRecipe>();
        internal bool Recovered;
        public const string FileName="ProviderCatalog.json";
        static readonly Lazy<ProviderCatalog> loaded=new Lazy<ProviderCatalog>(Load);
        public static ProviderCatalog Current=>loaded.Value;
        public string Origin=>"https://"+searchHost;
        public string Hosts=>string.Join(", ",new[]{"github.com",searchHost}.Concat(browserHosts)
            .Where(s=>!string.IsNullOrEmpty(s) && !s.StartsWith("www.",StringComparison.Ordinal)));
        public bool Accepts(string host)=>host=="github.com" || host==searchHost || browserHosts.Contains(host);
        public bool Blocked(string name)=>blockedFiles.Contains(name,StringComparer.OrdinalIgnoreCase);
        public bool Companion(string name)=>companions.Contains(name,StringComparer.OrdinalIgnoreCase);
        public string Notice(string path)
        {
            foreach(var r in rules)
                if(r.prefix!=null?path.StartsWith(r.prefix,StringComparison.OrdinalIgnoreCase):
                    path.IndexOf(r.contains,StringComparison.OrdinalIgnoreCase)>=0)return r.notice;
            return "";
        }

        static void Require(bool ok)
        {
            if(!ok)throw new InvalidDataException("catalogInvalid");
        }
        static bool Domain(string s)=>s!=null && s.Length<=253 &&
            Regex.IsMatch(s,@"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}\z") &&
            Uri.CheckHostName(s)==UriHostNameType.Dns && !s.EndsWith(".localhost",StringComparison.Ordinal);
        static bool SafeName(string name)=>Downloads.Token(name) &&
            !Regex.IsMatch(name,@"\A(?:con|nul|prn|aux|com[0-9]|lpt[0-9])(?:\.|\z)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        static bool Hash(string s)=>s!=null && Regex.IsMatch(s,@"\A[a-fA-F0-9]{64}\z");
        internal static ProviderCatalog Parse(string text)
        {
            var serializer=new JavaScriptSerializer{MaxJsonLength=131072,RecursionLimit=10};
            // No custom type resolver or executable templates. Reject unknown schema fields.
            var raw=serializer.Deserialize<Dictionary<string,object>>(text);
            Require(raw!=null && raw.Keys.All(k=>typeof(ProviderCatalog).GetProperty(k,
                BindingFlags.Instance | BindingFlags.Public)?.CanWrite==true));
            var c=serializer.ConvertToType<ProviderCatalog>(raw);
            Require(c!=null && c.schema==1 && c.revision>0 && Domain(c.searchHost));
            foreach(string token in new[]{c.route,c.queryKey,c.githubTopic})
                Require(token!=null && Regex.IsMatch(token,@"\A[a-z0-9_-]{1,32}\z"));
            Require(c.browserHosts!=null && c.browserHosts.Length<=32 && c.browserHosts.All(Domain));
            Require(c.blockedFiles!=null && c.companions!=null && c.blockedFiles.Concat(c.companions).All(n=>SafeName(n) && ModLibrary.Plugin(n)));
            Require(c.rules!=null && c.rules.Length<=64 && c.rules.All(r=>r!=null &&
                new[]{"modProxy","modScript","modHook"}.Contains(r.notice) && (r.prefix==null)!=(r.contains==null) &&
                Regex.IsMatch(r.prefix??r.contains,@"\A[a-z0-9_./-]{1,100}\z")));
            Require(c.guidance!=null && c.guidance.Count==2 && new[]{"modHook","modScript"}.All(k=>
                c.guidance.ContainsKey(k) && c.guidance[k]!=null && c.guidance[k].Valid()));
            Require(c.recipes!=null && c.recipes.Length>=1 && c.recipes.Length<=64);
            var names=new Dictionary<string,Item>(StringComparer.OrdinalIgnoreCase);
            var repos=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var assets=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long bytes=0;
            foreach(var m in c.recipes)
            {
                Require(m!=null && Downloads.Repo(m.repo) && repos.Add(m.repo) && Downloads.Token(m.tag) &&
                    SafeName(m.asset) && assets.Add(m.asset) && SafeName(m.file) && ModLibrary.Plugin(m.file) &&
                    !c.Blocked(m.file) && !ModLibrary.Proxy(m.file) && !names.ContainsKey(m.file));
                Require(m.size>0 && (bytes+=m.size)<=512L*1024*1024 && Hash(m.sha256) && Hash(m.pluginHash));
                Require(m.asset==m.file?string.Equals(m.sha256,m.pluginHash,StringComparison.OrdinalIgnoreCase):
                    m.asset.EndsWith(".zip",StringComparison.OrdinalIgnoreCase));
                Require(m.description!=null && m.description.Valid() && m.needs!=null && m.needs.Length<=16);
                names.Add(m.file,m);
            }
            Require(c.loader!=null && names.ContainsKey(c.loader) && c.loader.EndsWith(".dll",StringComparison.OrdinalIgnoreCase));
            var map=new Dictionary<string,ModRecipe>(StringComparer.OrdinalIgnoreCase);
            ModRecipe Build(string id)
            {
                Require(id!=null && names.ContainsKey(id));
                if(map.TryGetValue(id,out var found)){Require(found!=null);return found;}
                map.Add(id,null); // A second visit while building means a cycle.
                var m=names[id];
                return map[id]=new ModRecipe(m.repo,m.tag,m.asset,m.file,m.size,m.sha256,m.description,m.pluginHash,
                    m.needs.Select(Build).ToArray());
            }
            c.Plans=c.recipes.Select(m=>Build(m.file)).ToArray();
            return c;
        }

        static byte[] Resource(string name)
        {
            using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if(stream==null)return null;
                using(var data=new MemoryStream()){stream.CopyTo(data);return data.ToArray();}
            }
        }
        static byte[] Read(string path,int bound)
        {
            Files.PlainParents(path);Files.Plain(path);
            using(var input=new BinaryReader(File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read)))
            {
                Require(input.BaseStream.Length<=bound);
                return input.ReadBytes(bound+1);
            }
        }
        internal static ProviderCatalog Verify(byte[] data,byte[] sig)
        {
            Require(data!=null && data.Length<=131072 && sig!=null && sig.Length==384);
            using(var rsa=new RSACryptoServiceProvider())
            {
                rsa.PersistKeyInCsp=false;
                rsa.FromXmlString(Encoding.UTF8.GetString(Resource("ProviderKey")));
                Require(rsa.VerifyData(data,"SHA256",sig));
            }
            return Parse(new UTF8Encoding(false,true).GetString(data));
        }
        internal static ProviderCatalog LoadFrom(string folder)
        {
            var embedded=Resource(FileName);
            var fallback=embedded==null?new ProviderCatalog{browserHosts=Array.Empty<string>(),
                rules=Array.Empty<Rule>(),blockedFiles=Array.Empty<string>(),companions=Array.Empty<string>(),
                guidance=new Dictionary<string,Copy>()}:Verify(embedded,Resource(FileName+".sig"));
            try
            {
                string path=Path.Combine(folder,FileName);
                if(!File.Exists(path) && !File.Exists(path+".sig"))return fallback;
                var active=Verify(Read(path,131072),Read(path+".sig",384));
                Require(active.revision>=fallback.revision);
                return active;
            }
            catch(Exception e) when (e is IOException || e is UnauthorizedAccessException || e is CryptographicException ||
                e is ArgumentException || e is InvalidOperationException || e is InvalidDataException)
            {
                fallback.Recovered=true;
                return fallback;
            }
        }
        static ProviderCatalog Load()
        {
            var c=LoadFrom(AppDomain.CurrentDomain.BaseDirectory);
#if TESTS
            if(c.Plans.Length==0)return Checks.SampleCatalog();
#endif
            return c;
        }
    }
}
