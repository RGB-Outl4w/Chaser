using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static Chaser.Design;

namespace Chaser
{
    internal sealed class ModLink
    {
        public readonly Uri Address;
        public readonly string Repo;
        public readonly bool Direct;
        public ModLink(string text)
        {
            Uri u;
            if(text==null || text.Length>1024 || text.Any(char.IsControl) || text.Contains("\\") ||
                !Uri.TryCreate(text.Trim(),UriKind.Absolute,out u) || u.Scheme!="https" ||
                u.UserInfo!="" || !u.IsDefaultPort || u.HostNameType!=UriHostNameType.Dns)
                throw new InvalidDataException("modBadLink");
            Address=u;
            if(u.Host=="github.com")
            {
                if(Downloads.Direct(u)){Direct=true;return;}
                var path=u.AbsolutePath.Trim('/').Split('/');
                if(path.Length==3 && path[2]=="releases")path=path.Take(2).ToArray();
                var id=string.Join("/",path);
                if(Downloads.Repo(id)){Repo=id;return;}
            }
            if(!ProviderCatalog.Current.Accepts(u.Host))throw new InvalidDataException("modBadLink");
        }

        public string Dependency=>ProviderCatalog.Current.Notice(Address.AbsolutePath);
        public static void Verify(string file,Downloads.Asset asset)
        {
            if(asset!=null && (new FileInfo(file).Length!=asset.size ||
                !string.IsNullOrEmpty(asset.digest) && !string.Equals(asset.digest,"sha256:"+Files.Hash(file),StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("downloadMismatch");
        }
    }

    internal sealed partial class Shell
    {
        void OpenModPage(Uri uri,bool view=false)
        {
            if(!Confirm(T("modBrowser"),(view?"":T("modWebHint")+"\n\n")+uri.AbsoluteUri,T("fgWebsite")))return;
            try{Process.Start(new ProcessStartInfo(uri.AbsoluteUri){UseShellExecute=true});}
            catch(Exception){Tell(T("Mods"),T("fgBrowserFailed"));}
        }

        async void FindMod(ModPackage previous=null,string address=null,Action<ModRecipe> select=null)
        {
            if(busy || scanning || playing || modal || !NoOtherGame())return;
            var field=new TextBox{MaxLength=1024,MinWidth=290};
            if(previous==null && address==null && !Dialog(T("modLink"),T("modLinkHint")+"\n\n"+ProviderCatalog.Current.Hosts,T("moduleContinue"),field))return;
            busy=true;Status();
            string temp=null;
            ModLink link=null;
            try
            {
                link=new ModLink(previous==null?(address??field.Text):"https://github.com/"+previous.Repository);
                if(ModSearch.Detail(link.Address))
                {
                    var repoId=await Task.Run(()=>ModSearch.Resolve(link.Address));
                    if(repoId==null){OpenModPage(link.Address);return;}
                    if(!Confirm(link.Address.Host,link.Address.AbsolutePath+" → github.com/"+repoId+"\n\n"+T("browseSourceCheck"),T("moduleContinue")))return;
                    link=new ModLink("https://github.com/"+repoId);
                }
                else if(ModSearch.Index(link.Address) && link.Address.Query=="")
                {browsing=true;return;}
                var recipe=ModRecipe.Lookup(link.Repo);
                if(previous==null && recipe!=null)
                {
                    if(select!=null)select(recipe);
                    else await InstallPlan(recipe);
                    return;
                }
                if(link.Dependency=="modProxy" || link.Dependency=="modScript")
                {
                    Tell(T("modDependency"),ProviderText(link.Dependency));return;
                }
                if(link.Repo==null && !link.Direct)
                {
                    if(link.Dependency=="modHook" && !new ModLibrary(store.User).Entries(true).Contains(ProviderCatalog.Current.loader,StringComparer.OrdinalIgnoreCase))
                    {
                        if(Confirm(T("modDependency"),ProviderText("modHook"),T("browseReview")))await InstallPlan(ModRecipe.Hook);
                    }
                    else if(link.Dependency!="")Tell(T("modDependency"),ProviderText(link.Dependency));
                    OpenModPage(link.Address);return;
                }
                string url=link.Address.AbsoluteUri,tag=null;
                Downloads.Asset asset=null;
                if(link.Repo!=null)
                {
                    var release=await Task.Run(()=>Downloads.Latest(link.Repo));
                    tag=release.tag_name;
                    if(previous!=null && tag==previous.VersionTag)
                    {Tell(previous.Name,T("modCurrent")+" · "+tag);return;}
                    if(release.assets.Length==0){OpenModPage(link.Address);return;}
                    var choices=new ComboBox{ItemsSource=release.assets.Select(a=>a.name+" · "+((a.size+1048575)/1048576)+" MiB").ToArray(),SelectedIndex=0};
                    if(!Dialog(link.Repo,(previous==null?"":previous.VersionTag+" → ")+tag+"\n"+T("modAsset"),
                        T("modDownload"),choices) || choices.SelectedIndex<0)return;
                    asset=release.assets[choices.SelectedIndex];
                    url="https://github.com/"+link.Repo+"/releases/download/"+tag+"/"+asset.name;
                }
                else if(!Confirm(T("modDownload"),url+"\n\n"+T("modAsset"),T("modDownload")))return;
                string file=Path.GetFileName(new Uri(url).AbsolutePath);
                if(!Downloads.Token(file))throw new InvalidDataException("modBadLink");
                temp=Path.Combine(store.User,".mod-download-"+Files.Id());
                Files.PlainParents(temp);
                Directory.CreateDirectory(temp);
                string path=Path.Combine(temp,file);
                await Task.Run(()=>{
                    Downloads.FileFrom(url,path,512L*1024*1024);
                    ModLink.Verify(path,asset);
                });
                string repo=link.Repo;
                if(link.Direct)
                {
                    var pathParts=link.Address.AbsolutePath.Trim('/').Split('/');
                    repo=pathParts[0]+"/"+pathParts[1];
                    tag=pathParts[4];
                }
                await InstallZip(new ModLibrary(store.User),path,previous,repo,tag);
            }
            catch(System.Net.WebException ex)
            {
                using(var response=ex.Response as System.Net.HttpWebResponse)
                    Tell(T("Mods"),T(SourceError(response==null?0:(int)response.StatusCode)));
            }
            catch(Exception e)
            {
                if(e.Message=="downloadMismatch" || link==null)Tell(T("Mods"),T(link==null?"modBadLink":"downloadMismatch"));
                else try{OpenModPage(link.Address);}catch(Exception){Tell(T("Mods"),T("fgBrowserFailed"));}
            }
            finally
            {
                try{if(temp!=null && Directory.Exists(temp)){Files.PlainParents(temp);Directory.Delete(temp,true);}}
                catch(Exception){Tell(T("Mods"),T("modTemp"));}
                busy=false;Status();if(select==null || !browsing)Render(true);
            }
        }

        internal static string CompareTag(string prior,string latest)
        {
            if(string.Equals(prior,latest,StringComparison.Ordinal))return "modCurrent";
            Func<string,Version> parse=s=>{
                var raw=(s??"").TrimStart('v','V');
                if(!System.Text.RegularExpressions.Regex.IsMatch(raw,@"\A\d+(\.\d+){0,3}\z"))return null;
                if(!Version.TryParse(raw+string.Concat(Enumerable.Repeat(".0",3-raw.Count(ch=>ch=='.'))),out var v))return null;
                return v;
            };
            var before=parse(prior);var after=parse(latest);
            if(before==null || after==null)return "modDifferent";
            return before==after?"modCurrent":before<after?"modNewer":"modLocalNewer";
        }
        internal static string SourceError(int code)=>code==451?"mod451":"modUnavailable";
        async void CheckManualRelease()
        {
            if(busy || scanning || playing || modal)return;
            var source=new TextBox{MinWidth=290,MaxLength=220};
            var version=new TextBox{MaxLength=127};
            if(!Dialog(T("modManual"),T("modManualHelp"),T("modUpdates"),V(source,Text(T("modInstalled")),version)))return;
            string address=source.Text.Trim(), prior=version.Text.Trim();
            try{Downloads.MetadataUrl(address);}
            catch(InvalidDataException){Tell(T("modManual"),T("modManualHelp"));return;}
            busy=true;Status();
            try
            {
                var tag=await Task.Run(()=>Downloads.LatestTag(address));
                Tell(address,prior==""?tag:prior+" → "+tag+" · "+T(CompareTag(prior,tag)));
            }
            catch(System.Net.WebException ex)
            {
                using(var response=ex.Response as System.Net.HttpWebResponse)
                    Tell(address,T(SourceError(response==null?0:(int)response.StatusCode)));
            }
            catch(Exception){Tell(address,T("modUnavailable"));}
            finally{busy=false;Status();}
        }
        async void CheckModUpdates()
        {
            if(busy || scanning || playing || modal)return;
            busy=true;Status();
            try
            {
                var packages=ModPackage.List(new ModLibrary(store.User)).Where(p=>!p.Removed && p.Repository!="").ToArray();
                var repos=packages.Select(p=>p.Repository).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if(repos.Length==0){Tell(T("modUpdates"),T("modUntracked"));return;}
                if(!Confirm(T("modUpdates"),T("modQuery")+"\n\n"+string.Join("\n",repos),T("moduleContinue")))return;
                var lines=new System.Collections.Generic.List<string>();
                foreach(string repo in repos)
                {
                    try
                    {
                        var tag=await Task.Run(()=>Downloads.LatestTag(repo));
                        foreach(var p in packages.Where(x=>string.Equals(x.Repository,repo,StringComparison.OrdinalIgnoreCase)))
                            lines.Add(repo+" · "+p.VersionTag+" → "+tag+" · "+T(CompareTag(p.VersionTag,tag)));
                    }
                    catch(System.Net.WebException ex)
                    {
                        using(var response=ex.Response as System.Net.HttpWebResponse)
                            lines.Add(repo+" · "+T(SourceError(response==null?0:(int)response.StatusCode)));
                    }
                    catch(Exception){lines.Add(repo+" · "+T("modUnavailable"));}
                }
                Tell(T("modUpdates"),string.Join("\n",lines)+"\n\n"+T("modChooseUpdate"));
            }
            catch(Exception e){ModError(e);}
            finally{busy=false;Status();}
        }

        string ProviderText(string key)=>ProviderCatalog.Current.guidance.TryGetValue(key,out var copy)?copy.Text(lang.Code):T(key);

        void ModDependencies()
        {
            Tell(T("modDependency"),ProviderText("modHook")+"\n\n"+ProviderText("modScript")+"\n\n"+T("modProxy"));
        }
    }
}
