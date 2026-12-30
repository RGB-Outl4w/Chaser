using System;
using System.IO;
using System.Linq;

namespace Chaser
{
    internal static partial class Checks
    {
        static void SearchLive()
        {
            string query=Path.GetFileNameWithoutExtension(ModRecipe.Catalog[0].File);
            foreach(var mod in ModRecipe.Catalog)
            using(var data=new MemoryStream())
            {
                Downloads.Read("https://api.github.com/repos/"+mod.Repo+"/releases/tags/"+mod.Tag,data,1048576);
                string json=System.Text.Encoding.UTF8.GetString(data.ToArray());
                var release=new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Downloads.Release>(json);
                var asset=release.assets.Single(a=>a.name==mod.Asset);
                Check(asset.size==mod.Size && string.Equals(asset.digest,"sha256:"+mod.Hash,StringComparison.OrdinalIgnoreCase) &&
                    (mod!=ModRecipe.Hook || json.IndexOf(mod.PluginHash,StringComparison.OrdinalIgnoreCase)>=0),"author pins "+mod.File);
            }
            foreach(var code in new[]{"ru","en"})
            {
                var hit=ModSearch.Search(true,code,query).First(h=>h.Name==query);
                var repo=ModSearch.Resolve(new Uri(hit.Url));
                Check(ModRecipe.Lookup(repo)==ModRecipe.Catalog[0],code+" live catalogue search to author and plan");
            }
            Check(ModSearch.Search(false,"en",query).Any(h=>ModRecipe.Lookup(h.Name)==ModRecipe.Catalog[0]),"live GitHub search");
        }
        static void Browser()
        {
            ProviderTests();
            var provider=ProviderCatalog.Current;
            string index=provider.Origin+"/ru/"+provider.route;
            var url=new ModLink(index);
            Check(ModSearch.Index(url.Address) && !ModSearch.Detail(url.Address) && !Downloads.Allowed(url.Address,false),"index is not a binary source");
            Reject(()=>new ModLink(provider.Origin+".attacker.org/en/mods/x"),"modBadLink");
            Check(!ModSearch.AllowedPage(new Uri(provider.Origin+"/api/users")) &&
                !ModSearch.AllowedPage(new Uri(index+"/test/source?f=7")) &&
                !ModSearch.AllowedPage(new Uri(provider.Origin+"@attacker.org/en/mods/demo")) &&
                ModSearch.AllowedPage(new Uri(ModSearch.Page("ru","тест & demo"))),"public page paths only");
            string item="<a class=\"card\" data-mod=\"demo-1\" href=\"/ru/"+provider.route+"/demo-1\"><span>skip</span><h3>Test &amp; more</h3></a>";
            Check(ModSearch.Site(item+item+item.Replace("demo-1\" href","fake\" href")).Single().Name=="Test & more","deduplicate links and reject mixed slugs");
            string host="<a href=\"https://github.com/demo/mod\" target=\"_blank\" data-testid=\"source-host\">GitHub</a>";
            Check(ModSearch.Repository(host)=="demo/mod" && ModSearch.Repository(host+host)==null &&
                ModSearch.Repository(host.Replace("github.com","github.com.evil"))==null &&
                ModSearch.Repository(host.Replace("source-host","author"))==null,"use only a unique explicit author source");
            Check(ModSearch.GitHub(@"{""items"":[{""full_name"":""demo/mod""},{""full_name"":""../a""}]}").Single().Name=="demo/mod","filter search results");
            string root=Path.Combine(Output,Files.Id()),user=Path.Combine(root,"user");
            Directory.CreateDirectory(root);
            var lib=new ModLibrary(user);
            var first=new ModPlan(lib,ModRecipe.Catalog.Take(2));
            Check(first.Add.Count==3 && first.Add[0]==ModRecipe.Hook,"two selections share one dependency first");
            Check(ModRecipe.Catalog.All(m=>m.Hash.Length==64 && Downloads.Allowed(new Uri(m.Url),false)),"pinned GitHub assets");
            string loader=provider.loader,plugin=ModRecipe.Catalog[0].File;
            string zip=PluginZip(root,2,"bin/"+loader,"bin/Other.asi","install.bat"),asi=Path.Combine(root,"demo.asi");
            TestPlugin(asi,3);
            string expected=Path.Combine(root,"loader-payload");
            TestPlugin(expected,2);
            var hook=new ModRecipe("demo/hook","v1","hook.zip",loader,(int)new FileInfo(zip).Length,Files.Hash(zip),null,Files.Hash(expected));
            var child=new ModRecipe("demo/a","v1",plugin,plugin,(int)new FileInfo(asi).Length,Files.Hash(asi),null,Files.Hash(asi),hook);
            var parent=new ModRecipe("demo/b","v1","b.asi","b.asi",child.Size,child.Hash,null,child.Hash,child,hook);
            Check(ModRecipe.Dependencies(new[]{child,parent}).SetEquals(new[]{child,hook}),"shared and nested dependencies selected once");
            var plan=new ModPlan(lib,new[]{parent});
            Check(plan.Add.SequenceEqual(new[]{hook,child,parent}),"transitive dependency order");
            string stage=Path.Combine(root,"stage");
            Action<string,string,long> fetch=(u,path,limit)=>File.Copy(u==hook.Url?zip:asi,path);
            Reject(()=>plan.Install(stage,(u,p,l)=>File.Copy(zip,p),()=>true),"downloadMismatch");
            Check(!Directory.Exists(stage) && !lib.Entries(true).Any(),"bad child leaves no partial hook");
            Reject(()=>plan.Install(stage,fetch,()=>false),"browseConflict");
            Check(!Directory.Exists(stage) && !lib.Entries(true).Any(),"cancel before moving files");
            Directory.CreateDirectory(lib.FileFor("b.asi",true));
            try{plan.Install(stage,fetch,()=>true);throw new Exception("collision allowed");}catch(IOException){}
            Check(!lib.Entries(true).Any(),"late conflict rolls back new files");
            Directory.Delete(lib.FileFor("b.asi",true));
            plan.Install(stage,fetch,()=>true);
            Check(lib.Entries(true).Count()==3 && !File.Exists(Path.Combine(lib.Root,"install.bat")) &&
                !File.Exists(lib.FileFor("Other.asi",true)) && !Directory.Exists(stage),"install only reviewed files");
            Check(new ModPlan(lib,new[]{parent}).Keep.Count==3,"reuse existing files");
            lib.Toggle(loader,true);
            Reject(()=>new ModSelection(user).Dispose(),"browseMissing");
            Reject(()=>new ModPlan(lib,new[]{parent}),"browseConflict");
            Check(!lib.Entries(true).Contains(loader),"never reactivate a disabled dependency");
        }
    }
}
