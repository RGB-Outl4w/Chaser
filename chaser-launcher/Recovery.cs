using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Chaser
{
    internal sealed partial class Store
    {
        // Only repair a well-formed local profile with invalid settings. Never
        // repair an import, infer a path, or overwrite the original profile.
        static Bag RepairCandidate(string path)
        {
            try
            {
                var old=Bag.Read(path,true,out var stamp);
                if(!Files.ValidName(old.Get("Name")))return null;
                var copy=Profiles.Defaults();
                Profiles.MigrateLayout(old);
                copy.Merge(old);
                bool repaired=false;
                foreach(var option in Profiles.Options)
                {
                    if(option.Values.Contains(copy.Get(option.Key)))continue;
                    copy[option.Key]=option.Values[0];
                    repaired=true;
                }
                foreach(var key in copy.Keys.ToArray())
                {
                    var action=Profiles.BindingName(key);
                    if(action==null || Profiles.ValidBinding(action,copy[key]))continue;
                    copy.Remove(key);
                    repaired=true;
                }
                if(copy["Upscaler"]=="fsr" && Profiles.DlssOnlyScale(copy["Scale"]))
                {
                    copy["Scale"]="quality";
                    repaired=true;
                }
                if(copy.On("Hdr") && copy.Number("Nits")>0 && copy.Number("White")>copy.Number("Nits"))
                {
                    copy["Nits"]="auto";
                    repaired=true;
                }
                if(!repaired)return null;
                Profiles.Validate(copy);
                copy["RepairedFrom"]=Path.GetFileNameWithoutExtension(path)+"-"+stamp;
                return copy;
            }
            catch(Exception e) when (Damaged(e)){return null;}
        }

        public List<Item> Repairable()
        {
            var pending=new List<Item>();
            var done=new HashSet<string>();
            foreach(string path in Directory.GetFiles(ProfileDir,"*.ini"))
            {
                string id=Path.GetFileNameWithoutExtension(path);
                if(!Files.ValidId(id))continue;
                try {done.Add(LoadProfile(path).Get("RepairedFrom"));}
                catch(Exception e) when (Damaged(e))
                {
                    var p=RepairCandidate(path);
                    if(p!=null)pending.Add(new Item(id,p["Name"]));
                }
            }
            return pending.Where(row=>!done.Contains(row.Id+"-"+Files.Hash(Path.Combine(ProfileDir,row.Id+".ini")))).ToList();
        }

        public void RepairProfile(string id,string name)
        {
            ValidateId(id);
            if(!Repairable().Any(row=>row.Id==id))throw new InvalidDataException("settingsChanged");
            var p=RepairCandidate(Path.Combine(ProfileDir,id+".ini"));
            if(p==null)throw new InvalidDataException("settingsChanged");
            Duplicate(p,name);
        }
    }
}
