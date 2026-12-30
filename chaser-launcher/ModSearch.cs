using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Chaser
{
    // Only search links are shown. No covers, descriptions, scripts or local index.
    internal sealed class ModHit
    {
        public readonly string Name,Url;
        public ModHit(string name,string url){Name=name;Url=url;}
    }

    internal static class ModSearch
    {
        internal sealed class Result { public Project[] items {get;set;} }
        internal sealed class Project { public string full_name {get;set;} }
        static readonly TimeSpan Limit=TimeSpan.FromSeconds(1);
        static ProviderCatalog Catalog=>ProviderCatalog.Current;
        static readonly Regex Cards=new Regex(@"<a class=""card"" data-mod=""([a-z0-9-]{1,120})"" href=""/(ru|en)/"+Regex.Escape(Catalog.route??"")+@"/\1""[^>]{0,300}>(?:(?!</a>).){0,12000}?<h3>([^<]{1,250})</h3>",RegexOptions.Singleline,Limit);
        static readonly Regex Source=new Regex(@"<a href=""https://github\.com/([a-zA-Z0-9._/-]{3,145})""[^<>]{0,180} data-testid=""source-host"">GitHub</a>",RegexOptions.None,Limit);
        public static bool Index(Uri u)=>u.Host==Catalog.searchHost && Regex.IsMatch(u.AbsolutePath,@"\A/(en|ru)/"+Catalog.route+@"/?\z");
        public static bool Detail(Uri u)=>u.Host==Catalog.searchHost && Regex.IsMatch(u.AbsolutePath,@"\A/(en|ru)/"+Catalog.route+@"/[a-z0-9-]{1,120}/?\z");
        public static bool AllowedPage(Uri u)=>u.Scheme=="https" && u.Host==Catalog.searchHost && u.IsDefaultPort &&
            u.UserInfo=="" && u.Fragment=="" && (Detail(u) && u.Query=="" ||
            Index(u) && u.Query.StartsWith("?"+Catalog.queryKey+"=",StringComparison.Ordinal) && u.Query.Length<=800 && !u.Query.Contains("&"));
        static string Read(string url,bool site)
        {
            using(var data=new MemoryStream())
            {
                Downloads.Read(url,data,2097152,site);
                return Encoding.UTF8.GetString(data.ToArray());
            }
        }
        public static string Repository(string html)
        {
            var m=Source.Matches(html);
            return m.Count==1 && Downloads.Repo(m[0].Groups[1].Value)?m[0].Groups[1].Value:null;
        }
        public static string Resolve(Uri u)
        {
            if(!Detail(u))return null;
            return Repository(Read(Catalog.Origin+u.AbsolutePath.TrimEnd('/'),true));
        }
        public static ModHit[] Site(string html)
        {
            return Cards.Matches(html).Cast<Match>().Take(30).Select(m=>new ModHit(
                WebUtility.HtmlDecode(m.Groups[3].Value).Trim(),
                Catalog.Origin+"/"+m.Groups[2].Value+"/"+Catalog.route+"/"+m.Groups[1].Value))
                .Where(h=>h.Name.Length>0 && h.Name.Length<=125 && !h.Name.Any(c=>char.IsControl(c) ||
                    char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format))
                .GroupBy(h=>h.Url).Select(g=>g.First()).ToArray();
        }
        public static ModHit[] GitHub(string json)
        {
            var r=new JavaScriptSerializer{RecursionLimit=20,MaxJsonLength=2097152}.Deserialize<Result>(json);
            if(r==null || r.items==null)throw new InvalidDataException();
            return r.items.Where(p=>p!=null && Downloads.Repo(p.full_name)).Select(p=>p.full_name)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(30).Select(id=>new ModHit(id,"https://github.com/"+id)).ToArray();
        }
        public static string Page(string code,string query)=>Catalog.Origin+"/"+(code=="ru"?"ru":"en")+"/"+Catalog.route+"?"+Catalog.queryKey+"="+Uri.EscapeDataString(query);
        public static ModHit[] Search(bool site,string code,string query)
        {
            if(string.IsNullOrWhiteSpace(query) || query.Length>64 || query.Any(char.IsControl))throw new InvalidDataException();
            if(site)return Site(Read(Page(code,query),true));
            string q=query.Replace(":"," ").Replace("\""," ");
            return GitHub(Read("https://api.github.com/search/repositories?per_page=24&q="+
                Uri.EscapeDataString(q+" "+Catalog.githubTopic+" in:name,description,topics"),false));
        }
    }
}
