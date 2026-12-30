using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Collections.Generic;
using static Chaser.Design;

namespace Chaser
{
    internal sealed partial class Shell
    {
        string CustomFile=>Path.Combine(store.InstanceDir,"Custom",store.ProfileId+".ini");
        internal static Bag CustomProposal(Bag active,Bag saved)
        {
            var custom=Profiles.Import(saved);
            var proposal=active.Copy();
            foreach(var o in Profiles.Options.Where(o=>o.Group!="input" && o.Key!="Skip" && o.Key!="Cache" && o.Key!="Panel"))
                proposal[o.Key]=custom[o.Key];
            return proposal;
        }
        void RestoreCustom()
        {
            Files.PlainParents(CustomFile);
            Preview(CustomProposal(draft,Bag.Read(CustomFile,true)),T("restoreCustom"),T("presetPreview"));
        }
        FrameworkElement DisplayChoice()
        {
            var items=new List<Item>{new Item("",T("lastDisplay")),new Item("primary",T("primaryDisplay"))};
            foreach(var s in System.Windows.Forms.Screen.AllScreens)
                items.Add(new Item(s.DeviceName,s.DeviceName.Replace(@"\\.\","")+"  "+s.Bounds.Width+" × "+s.Bounds.Height));
            string chosen=store.Install.Get("Display");
            if(!items.Any(i=>i.Id==chosen))items.Add(new Item(chosen,T("displayMissing")));
            return Line(T("displayChoice"),T("displayHelp"),Pick(T("displayChoice"),items,chosen,id=>{
                var old=store.Install.Copy();
                try{store.Install["Display"]=id;store.SaveInstall();}
                catch{store.Install=old;throw;}
                hw?.Screen(id);Render(true);
            }),226);
        }
        string TimeFile=>Path.Combine(store.InstanceDir,"played.ini");
        long ReadPlayed()
        {
            Files.PlainParents(TimeFile);
            if(!File.Exists(TimeFile))return 0;
            if(!long.TryParse(Bag.Read(TimeFile,true).Get("milliseconds"),out long ms) || ms<0)
                throw new InvalidDataException("badFile");
            return ms;
        }
        void AddPlayed(int ms)=>new Bag{["milliseconds"]=checked(ReadPlayed()+ms).ToString()}.Save(TimeFile);
        string Played()
        {
            try {long m=ReadPlayed()/60000;return T("playedTime",m/60,m%60);}
            catch{return T("timeWarning");}
        }
        void ResetPlayed()
        {
            if(Confirm(T("resetPlayed"),T("timeHint"),T("resetPlayed")))
            {
                new Bag{["milliseconds"]="0"}.Save(TimeFile);
                Render(true);
            }
        }
    }
}
