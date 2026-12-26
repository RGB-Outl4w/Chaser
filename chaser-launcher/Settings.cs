using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Forms=System.Windows.Forms;
using static Chaser.Design;

namespace Chaser
{
    internal sealed partial class Shell
    {
        static readonly string Story=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Chaser","Story");
        FrameworkElement Toggle(string key, bool fallback=false)
        {
            string value=store.Global.Get(key,fallback?"1":"0");
            return Pick(T("pref."+key),new[]{"1","0"}.Select(v=>new Item(v,T("value."+v))),value,s=>{
                store.Global[key]=s;store.SaveGlobal();Render(true);
            });
        }
        FrameworkElement Actions(params Button[] buttons)
        {
            var strip=new WrapPanel();
            foreach(var button in buttons)strip.Children.Add(button.Gap(0,0,9,8));
            return strip.Gap(14,13,6,6);
        }
        FrameworkElement Settings()
        {
            string Missing(string val)=>val.Length>0?val:T("choose");
            var list=V();
            if(failure=="" && space?.Blocked!=true && (problem=="badGame" || NeedsShaders))
            {
                bool select=problem=="badGame";
                var prepare=select?Act(T("locate"),ChooseGame,true,"Folder"):Act(T("prepareAuto"),FindShaders,true);
                list.Children.Add(Box(V(Text(T(select?"firstGame":"firstShaders"),19,Amber,true,true),
                    Text(T(select?"firstGameHint":"firstShadersHint"),14,Ink,false,true).Gap(0,6),
                    prepare.Gap(0,12,0,0)),"#282331",16).Gap(0,0,0,16));
            }
            else if(problem!="" || failure!="")
            {
                string key=failure!=""?failure:problem;
                list.Children.Add(Box(V(Text(T(key),16,Amber,true,true),Text(T(failure!=""?"recoverHint":"setupHint"),14,Muted,false,true).Gap(0,5)),"#282331",14).Gap(0,0,0,16));
            }
            var directory=Line(T("game"),Missing(store.Install.Get("Game")),Act(T("locate"),ChooseGame,false,"Folder"),188);
            var pack=Line(T("pack"),Missing(store.Install.Get("Shaders")),Act(T("browse"),ChooseShaders,false,"Folder"),188);
            var location=Line(T("storage"),store.DataRoot,Act(T("chooseLocation"),ChooseStorage),188);
            var install=Pick(T("instance"),store.Instances(),store.InstanceId,SelectInstance);
            var buttons=new List<Button> { Act(T("recheck"),async()=>await Scan(false,true,true),!NeedsShaders && problem!="badGame"),
                Act(T("buildPack"),BuildShaders),
                Act(T("newInstance"),NewInstance),Act(T("renameInstance"),RenameInstance) };
            if(store.Install.Get("Shaders").Length>0 && !NeedsShaders)
                buttons.Add(Act(T("backupPack"),BackupShaders));
            if(Directory.Exists(Path.Combine(Story,"data")) && !string.Equals(store.DataRoot,Story,StringComparison.OrdinalIgnoreCase))
                buttons.Add(Act(T("story"),()=>UseStorage(Story)));
            list.Children.Add(Section(T("installation"),Line(T("instance"),T("instanceHint"),install),
                directory,pack,location,Actions(buttons.ToArray())));
            if(Gpu?.Vendor==0x10de)
            {
                var apply=Act(T("nvApply"),async()=>await OfferProfile());
                apply.IsEnabled=nvState=="nvMissing";
                list.Children.Add(Section(T("nvTitle"),Line(T("nvLabel"),T(nvState),apply)));
            }
            list.Children.Add(SpaceView());
            var profile=Pick(T("profile"),store.ProfileList(),store.ProfileId,id=>{
                if(!Discard()){Render(true);return;}store.SelectProfile(id);ResetDraft();
            });
            var delete=Act(T("delete"),DeleteProfile);
            delete.IsEnabled=store.ProfileList().Count>1;
            var compare=Act(T("compare"),Compare);compare.IsEnabled=delete.IsEnabled;
            var save=Act(T("save"),Save,true);save.IsEnabled=Dirty;
            var back=Act(T("undo"),Revert);back.IsEnabled=undo!=null;
            var restore=Act(T("recover"),Recover);restore.IsEnabled=File.Exists(store.LastGood);
            list.Children.Add(Section(T("profiles"),
                Line(T("active"),T("profileHint"),profile),
                Actions(save,Act(T("duplicate"),Duplicate),Act(T("rename"),Rename),compare,delete,back,
                    Act(T("restore"),RestoreDefaults),Act(T("import"),Import),Act(T("export"),Export),restore),
                Line(T("rebuild"),T("rebuildHint"),Act(T("preserve"),RebuildCache),208)));
            list.Children.Add(Section(T("hardware"),
                Line(T("render"),RenderInfo(),AdapterPicker(),238),
                Line(T("display"),hw?.Owner(hw.Display)?.Name??T("unknown"),Text(DisplayLabel(),14,Ink,true)),
                Line(T("processor"),hw?.Cpu??"—",Text(Environment.ProcessorCount+" "+T("threads"),14,Muted)),
                Line(T("memory"),hw==null?"—":T("memInfo",Space.Size(hw.AvailableRam),Space.Size(hw.Commit)),Text(hw==null?"—":Space.Size(hw.TotalRam)+" RAM",14,Ink,true))));
            list.Children.Add(Section(T("preferences"),
                Line(T("pref.Direct"),T("directHint"),Toggle("Direct")),
                Line(T("pref.History"),T("historyHint"),Toggle("History",true)),
                Line(T("pref.Alerts"),T("alertsHint"),Toggle("Alerts",true)),
                Line(T("pref.Minimize"),T("minimizeHint"),Toggle("Minimize",true)),
                Line(T("about"),T("aboutHint"),Act(T("manual"),Readme))));
            return Scroll(list.Gap(0,3,11,8));
        }
        void Readme()
        {
            string file=Path.Combine(Files.Root,"README."+lang.Code+".md");
            if(!File.Exists(file))throw new InvalidDataException("badRuntime");
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"notepad.exe"),Runtime.Quote(file)){UseShellExecute=false});
        }
        string Folder(string title)
        {
            using(var picker=new Forms.FolderBrowserDialog{Description=title,ShowNewFolderButton=true})
                return picker.ShowDialog(new PickerOwner(this))==Forms.DialogResult.OK ? picker.SelectedPath:null;
        }
        sealed class PickerOwner:Forms.IWin32Window
        {
            public IntPtr Handle {get;}
            public PickerOwner(Window window) {Handle=new System.Windows.Interop.WindowInteropHelper(window).Handle;}
        }
        async void ChooseGame()
        {
            var open=new OpenFileDialog{Title=T("locate"),Filter=Package.GameFile+"|"+Package.GameFile,CheckFileExists=true};
            if(open.ShowDialog(this)!=true)return;
            string folder=Path.GetDirectoryName(open.FileName);
            if(!string.Equals(Path.GetFileName(open.FileName),Package.GameFile,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("badGame");
            if(store.Install.Get("Game")!="" && store.Install.Get("Game")!=folder &&
                !Confirm(T("game"),T("changeGame"),T("apply")))return;
            store.Install["Game"]=folder;store.SaveInstall();
            await Scan(false,true,true);
        }
        async void ChooseShaders()
        {
            try
            {
                string folder=Folder(T("packHint"));
                if(folder==null)return;
                if(Directory.Exists(Path.Combine(folder,"shader-replace")))folder=Path.Combine(folder,"shader-replace");
                Package.ActivatePack(store,folder,System.Threading.CancellationToken.None);
                await Scan(false,true,true);
            }
            catch(Exception e){Explain(e);}
        }
        void ChooseStorage()
        {
            string folder=Folder(T("chooseStorageHint"));
            if(folder!=null)UseStorage(folder);
        }
        async void UseStorage(string folder)
        {
            if (string.Equals(store.DataRoot,folder,StringComparison.OrdinalIgnoreCase))return;
            bool exists=Directory.Exists(Path.Combine(folder,"data")) || Directory.Exists(Path.Combine(folder,"cache"));
            if(!exists && Directory.EnumerateFileSystemEntries(folder).Any())throw new InvalidDataException("emptyOnly");
            if(exists && !Directory.Exists(Path.Combine(folder,"data","7952987A")) &&
                !Directory.Exists(Path.Combine(folder,"cache","pipelines")))throw new InvalidDataException("emptyOnly");
            foreach(var item in store.Instances().Where(x=>x.Id!=store.InstanceId))
            {
                var other=Bag.Read(Path.Combine(store.User,"Instances",item.Id,"instance.ini"));
                string path=other.Get("Location");
                if(string.IsNullOrEmpty(path))path=Path.Combine(store.Root,"Storage",item.Id);
                if(Files.Nested(folder,path) || Files.Nested(path,folder))throw new InvalidDataException("inUse");
            }
            if(!Confirm(T("storage"),T(exists?"existing":"newStorage")+"\n\n"+folder,T("use")))return;
            var before=store.Install.Copy();
            try
            {
                store.Install["Location"]=folder;
                Space.Check(store,draft);
                Files.Writable(folder);store.SaveInstall();
            }
            catch {store.Install=before;throw;}
            await Scan(false,true);
        }
        async void SelectInstance(string id)
        {
            if(!Discard()){Render(true);return;}
            store.SelectInstance(id,(code,good)=>Confirm(T("recovery"),T(good?"repairGood":"repairDefaults"),T("apply")));ResetDraft();
            failure=File.Exists(store.Pending)?"interrupted":"";
            if(failure!="")RecoverBindingFile();
            await Scan(false);
        }
        async void NewInstance()
        {
            if(!Discard())return;
            string name=Ask(T("newInstance"),T("newInstanceHint"),"");
            if(name==null)return;
            if(store.Instances().Any(i=>i.Name==name))throw new InvalidDataException("badName");
            string game=store.Install.Get("Game"),pack=store.Install.Get("Shaders");
            store.NewInstance(name);
            store.Install["Game"]=game;store.Install["Shaders"]=pack;store.SaveInstall();
            failure="";ResetDraft();await Scan(false);
        }
        void RenameInstance()
        {
            string name=Ask(T("renameInstance"),T("nameHint"),store.Install.Get("Name"));
            if(name==null)return;
            if(store.Instances().Any(i=>i.Id!=store.InstanceId && i.Name==name))throw new InvalidDataException("badName");
            store.Install["Name"]=name;store.SaveInstall();Render(true);
        }
        void Duplicate()
        {
            string name=Ask(T("duplicate"),T("duplicateHint"),"");
            if(name==null)return;
            store.Duplicate(draft,name);ResetDraft();
        }
        void Rename()
        {
            string name=Ask(T("rename"),T("nameHint"),draft.Get("Name"));
            if(name==null)return;
            if(store.ProfileList().Any(p=>p.Id!=store.ProfileId && p.Name==name))throw new InvalidDataException("badName");
            var b=store.Saved.Copy();b["Name"]=name;store.Save(b);draft["Name"]=name;
            if(undo!=null)undo["Name"]=name;Render(true);
        }
        void DeleteProfile()
        {
            if(!Confirm(T("delete"),T("deleteHint",store.Saved["Name"]),T("delete")))return;
            store.DeleteSelected();ResetDraft();
        }
        void Compare()
        {
            var options=store.ProfileList().Where(p=>p.Id!=store.ProfileId).ToList();
            if(options.Count==0)return;
            string id=options[0].Id;
            var cb=Pick(T("compare"),options,id,next=>id=next);
            if(!Dialog(T("compare"),T("compareHint"),T("compare"),cb))return;
            Bag other=store.ReadProfile(id);
            string diff=Changes(draft,other);
            Tell(draft.Get("Name")+"  →  "+other.Get("Name"),diff==""?T("same"):diff);
        }
        void Import()
        {
            var open=new OpenFileDialog{Filter=T("profile")+" (*.ini)|*.ini",CheckFileExists=true};
            if(open.ShowDialog(this)!=true)return;
            var candidate=Profiles.Import(Bag.Read(open.FileName,true));
            string diff=Changes(draft,candidate);
            string name=Ask(T("import"),T("importHint")+"\n\n"+(diff==""?T("same"):diff),"");
            if(name==null || !Discard())return;
            store.Duplicate(candidate,name);ResetDraft();
        }
        void Export()
        {
            var save=new SaveFileDialog { Filter=T("profile")+" (*.ini)|*.ini", FileName="Chaser-profile.ini", AddExtension=true };
            if(save.ShowDialog(this)!=true)return;
            if(Files.Nested(save.FileName,store.User) || Files.Nested(save.FileName,store.DataRoot))throw new InvalidDataException("unsafePath");
            Profiles.Export(draft).Save(save.FileName);statusOverride=T("exported");Status();
        }
        void Recover()
        {
            var good=Store.LoadProfile(store.LastGood);
            Preview(store.Overlay(draft,good),T("recover"),T("recoverHint"));
        }
        async void RebuildCache()
        {
            if(!Directory.Exists(store.Cache)){Tell(T("rebuild"),T("emptyCache"));return;}
            if(!Confirm(T("rebuild"),T("rebuildExplain"),T("preserve")))return;
            if(!NoOtherGame())return;
            Space.Check(store,draft);
            store.RotateCache();await Scan(false,true);
        }
    }
}
