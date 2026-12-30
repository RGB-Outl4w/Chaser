using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using static Chaser.Design;

namespace Chaser
{
    internal sealed partial class Shell
    {
        bool browsing;
        FrameworkElement BrowseMods()
        {
            var back=Act(T("browseBack"),()=>{browsing=false;Render();},false,"Back");
            var provider=ProviderCatalog.Current;
            var source=new ComboBox{ItemsSource=provider.searchHost==null?new[]{"GitHub"}:new[]{provider.searchHost,"GitHub"},SelectedIndex=0};
            var query=new TextBox{MaxLength=64,VerticalContentAlignment=VerticalAlignment.Center};
            AutomationProperties.SetName(query,T("browseQuery"));
            AutomationProperties.SetName(source,T("browseSource"));
            var results=V();
            var grid=Cols(225,-1,0);
            grid.Place(source.Gap(0,0,9));
            grid.Place(query.Gap(0,0,9),1);
            Action<ModRecipe> select=null;
            var search=grid.Place(Act(T("browseSearch"),async()=>await SearchMods(source,query,results,select),true,"Search"),2);
            query.KeyDown+=(s,e)=>{if(e.Key==Key.Enter){e.Handled=true;search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}};
            source.SelectionChanged+=(s,e)=>results.Children.Clear();
            var top=Cols(-1,0);
            top.Place(Heading(T("browseTitle"),"Mods"));top.Place(back,1);
            var rows=V();
            var choices=ModRecipe.Catalog.Select(mod=>new CheckBox{Foreground=Paint(Ink),
                Content=Path.GetFileNameWithoutExtension(mod.File),VerticalAlignment=VerticalAlignment.Center}).ToArray();
            var review=Act(T("browseReview"),async()=>{
                if(busy || scanning || playing || modal || !NoOtherGame())return;
                busy=true;Status();
                try{await InstallPlan(ModRecipe.Catalog.Where((m,i)=>choices[i].IsChecked==true).ToArray());}
                finally{busy=false;Status();if(!browsing)Render();}
            },true);
            review.IsEnabled=false;
            var summary=Text(T("browsePick"),14,Muted,false,true);
            var requested=new System.Collections.Generic.HashSet<ModRecipe>();
            for(int i=0;i<choices.Length;i++)
            {
                var cb=choices[i];var mod=ModRecipe.Catalog[i];
                AutomationProperties.SetName(cb,mod.File);
                cb.Click+=(s,e)=>{
                    if(cb.IsChecked==true)requested.Add(mod);
                    else requested.Remove(mod);
                    var required=ModRecipe.Dependencies(requested);
                    for(int j=0;j<choices.Length;j++)
                    {
                        var entry=ModRecipe.Catalog[j];
                        choices[j].IsEnabled=!required.Contains(entry);
                        choices[j].IsChecked=required.Contains(entry) || requested.Contains(entry);
                    }
                    int count=choices.Count(x=>x.IsChecked==true);
                    review.IsEnabled=count>0;
                    summary.Text=count==0?T("browsePick"):T("browseCount",count)+(required.Count>0?" · "+T("browseRequired"):"");
                };
                var row=Cols(220,-1,0);
                row.Place(cb);
                row.Place(Text(mod.Description.Text(lang.Code),13,Muted,false,true).Gap(8,0,10),1);
                row.Place(Act(mod.Tag,()=>OpenModPage(new Uri("https://github.com/"+mod.Repo+"/releases/tag/"+mod.Tag),true)),2);
                rows.Children.Add(row.Gap(14,8,14,8));
            }
            select=mod=>{
                var box=choices[Array.IndexOf(ModRecipe.Catalog,mod)];
                results.Children.Clear();
                if(box.IsChecked!=true)
                {
                    box.IsChecked=true;
                    box.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                }
                box.BringIntoView();
            };
            var bottom=Cols(-1,0);
            bottom.Place(summary.Gap(0,0,10));bottom.Place(review,1);
            var layout=Rows(0,-1,0);
            layout.Place(top.Gap(0,0,0,10));
            layout.Place(Scroll(V(Box(V(Text(T("browseQuery"),14,Muted,false,true).Gap(0,0,0,9),grid)),
                provider.Recovered?Text(T("catalogInvalid"),14,Amber,false,true).Gap(0,8):null,
                results.Gap(0,10),choices.Length==0?null:Section(T("browsePlans"),Text(T("browseNote"),14,Muted,false,true).Gap(14,12,14,5),
                    rows)).Gap(0,3,11,14)),0,1);
            if(choices.Length>0)layout.Place(bottom.Gap(0,8,0,5),0,2);
            return layout.Gap(0,3,12,0);
        }

        async Task SearchMods(ComboBox source,TextBox query,StackPanel results,Action<ModRecipe> select)
        {
            if(busy || scanning || playing || modal)return;
            string term=query.Text.Trim(),code=lang.Code;
            bool site=ProviderCatalog.Current.searchHost!=null && source.SelectedIndex==0;
            results.Children.Clear();
            if(term.Length==0){query.Focus();return;}
            busy=true;Status();
            results.Children.Add(Text(T("browseLooking"),14,Muted));
            try
            {
                var hits=await Task.Run(()=>ModSearch.Search(site,code,term));
                results.Children.Clear();
                if(hits.Length==0)results.Children.Add(Text(T("browseEmpty"),14,Muted,false,true));
                foreach(var hit in hits)
                {
                    var link=new ModLink(hit.Url);
                    var recipe=ModRecipe.Lookup(link.Repo);
                    var controls=H(Act(T("browseView"),()=>OpenModPage(link.Address,true)).Gap(0,0,6),
                        Act(T("browseChoose"),()=>FindMod(null,hit.Url,select)));
                    results.Children.Add(Line(hit.Name,recipe!=null?recipe.Description.Text(lang.Code):site?link.Address.Host:T("browseUnknown"),controls,246));
                }
            }
            catch(Exception){results.Children.Clear();results.Children.Add(Text(T("browseError"),14,Amber,false,true));}
            finally
            {
                if(site)results.Children.Add(Act(T("browseMore")+" · "+ProviderCatalog.Current.searchHost,()=>OpenModPage(new Uri(ModSearch.Page(code,term)),true)).Gap(0,6));
                busy=false;Status();
            }
        }

        async Task InstallPlan(params ModRecipe[] recipes)
        {
            try
            {
                var lib=new ModLibrary(store.User);
                var plan=new ModPlan(lib,recipes);
                string kept=plan.Keep.Count==0?"":"\n\n"+T("browseKeep")+"\n"+string.Join("\n",plan.Keep.Select(m=>m.File+" · "+(plan.Exact(m)?m.Tag:T("browseOther"))));
                if(plan.Add.Count==0){Tell(T("browseReview"),kept.Trim());return;}
                string message=T("browseConfirm")+"\n\n"+string.Join("\n\n",plan.Add.Select(m=>
                    m.File+"   ·   "+m.Repo+"   "+m.Tag+"\n"+m.Asset+"\nSHA-256 "+m.Hash))+kept+"\n\n"+T("modsTrust");
                if(!Confirm(T("browseReview"),message,T("browseInstall")) || !NoOtherGame())return;
                string dir=Path.Combine(store.User,".mod-plan-"+Files.Id());
                await Task.Run(()=>plan.Install(dir,Downloads.FileFrom,()=>Dispatcher.Invoke(new Func<bool>(NoOtherGame))));
                browsing=false;
                Tell(T("Mods"),T("browseDone")+"\n\n"+string.Join("\n",plan.Add.Select(x=>x.File)));
            }
            catch(Exception ex)
            {
                Tell(T("Mods"),T(ex.Message=="browseConflict"?"browseConflict":ex.Message=="downloadMismatch"?"downloadMismatch":"browseFailed"));
            }
        }
    }
}
