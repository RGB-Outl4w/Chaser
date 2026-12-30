using System;
using System.IO;
using System.Linq;

namespace Chaser
{
    internal static partial class Checks
    {
        static void VerifyIncidents()
        {
            var post=new Session();
            const string selected="INFO larp_gpu::pipeline: shader replacement not used: screen effects are left out of this program, its replacement has them; the translation without them is used stage=";
            post.Observe(selected+"pixel");
            Check(post.FirstFailure=="","successful screen effect selection on classic engine");
            post.Observe(selected.Replace("INFO ","WARN "));
            Check(post.FirstFailure=="shaderFailure","mismatched severity is not a successful post-FX override");
            var attempts=new Attempts();
            attempts.Record(Attempts.Operation.Prepare,Attempts.Result.Failed,"buildFailed",4);
            attempts.Record(Attempts.Operation.Play,Attempts.Result.Cancelled);
            Check(attempts.LastFailure.Error=="buildFailed" && attempts.LastFailure.Warnings==4 &&
                attempts.Last.State==Attempts.Result.Cancelled,"cancelled retry keeps earlier failure");
            attempts.Record(Attempts.Operation.Play,Attempts.Result.Failed,@"C:\Users\private\directory");
            attempts.Record(Attempts.Operation.Driver,Attempts.Result.Succeeded);
            Check(attempts.Describe(attempts.LastFailure,x=>x)=="play · operationFailed" &&
                Package.CompilerWarning("example.hlsl:1:4: warning: data") && !Package.CompilerWarning("0 warnings"),
                "worker failure redaction and warning counts");
            var profile=Profiles.Defaults();
            profile["Generation"]="2x";
            const int access=unchecked((int)0xc0000005);
            const int breakpoint=unchecked((int)0x80000003);
            Bag Fail(int exit,bool attempted,params string[] lines)
            {
                var session=new Session{FgAttempt=attempted};
                foreach(string line in lines)session.Observe(line);
                return session.Finish(exit,profile,"17");
            }
            string signal="Chaser incident rtss-fg",warning="Chaser RTSS hook detected in DLSS frame generation";
            const string watchdog="Chaser incident watchdog-access";
            Check(Session.Failure(Fail(access,false,watchdog))=="watchdogFailure" &&
                Session.Failure(Fail(access,false,"guest "+watchdog))=="hostFailure" &&
                Session.Failure(Fail(access,false,"Chaser incident access",watchdog))=="hostFailure" &&
                Session.Failure(Fail(unchecked((int)0x887A0005),false,watchdog))=="gpuLost",
                "watchdog hint needs a first fault and retains device removal priority");
            var memory=new Session();
            memory.Sample(1,6000*Space.MiB,9100*Space.MiB);
            Check(memory.Notice=="lowCommit","commit capacity can run out before RAM");
            memory.Sample(1,5000*Space.MiB,9100*Space.MiB);
            Check(memory.Notice=="lowBoth","combined pressure");
            memory.Sample(1,5000*Space.MiB,9300*Space.MiB);
            Check(memory.Notice=="lowRam","physical pressure only");
            var effects=new Session();
            effects.Observe("screen-effect override: screen effects are left out of this program, its replacement has them; the translation without them is used");
            Check(effects.FirstFailure=="" &&
                Session.Failure(Fail(access,false,"shader replacement refused: incompatible"))=="shaderFailure" &&
                Session.Failure(Fail(access,false,"shader replacement not used: the program does not translate"))=="shaderFailure",
                "intentional screen effects preserve rejection checks");
            var compiler=Fail(access,false,"Chaser incident nv-site");
            Check(Session.Failure(compiler)=="nvSiteFailure" && compiler.Number("FirstException")==access &&
                Session.Failure(Fail(access,false,"guest Chaser incident nv-site"))=="hostFailure" &&
                Session.Failure(Fail(access,false,"Chaser incident access","Chaser incident nv-site"))=="hostFailure" &&
                Session.Failure(Fail(unchecked((int)0x887A0005),false,"Chaser incident nv-site"))=="gpuLost",
                "driver site is a fixed first-fault hint and preserves device removal");
            var story=Fail(breakpoint,false,"Chaser incident story-access","Chaser incident archive-assert");
            Check(Session.Failure(story)=="storyFailure" && Session.Report(story).Contains("First exception 0xC0000005") &&
                Session.Report(story).Contains("Exit 0x80000003"),"retain original fault apart from reporting exit");
            Check(Session.Failure(Fail(access,false,"guest Chaser incident story-access"))=="hostFailure","reject quoted signal");
            var crash=Fail(access,true,signal,@"C:\Users\private\save.data");
            Check(Session.Failure(crash)=="rtssFailure" && crash.On("OverlayStack") &&
                !Session.Report(crash).Contains("private"),"numeric overlay diagnosis and private report");
            var loaded=Fail(access,true,warning,"title said: "+signal);
            Check(Session.Failure(loaded)=="hostFailure" && loaded.On("RtssLoaded") && !loaded.On("OverlayStack") &&
                Session.Failure(Fail(1,true,signal))=="hostFailure" && Session.Failure(Fail(access,false,signal))=="hostFailure",
                "overlay warning alone never assigns crash cause");
            var archive=Fail(breakpoint,false,"Chaser incident archive-assert");
            Check(Session.Failure(archive)=="archiveFailure" && Session.Report(archive).Contains("STATUS_BREAKPOINT") &&
                Session.Failure(Fail(breakpoint,false,"zlib bad game"))=="hostFailure","allowlisted archive assertion");
            Check(Session.Failure(Fail(1,false,"Chaser incident panic"))=="panicFailure" &&
                Session.Failure(Fail(1,false,"E_OUTOFMEMORY","Chaser incident panic"))=="outOfMemory",
                "panic hint retains earlier memory failure");
        }
        static void VerifyRecovery()
        {
            var root=Path.Combine(Output,"recovery-"+Files.Id());
            var s=new Store(root,"en");
            var state=Path.Combine(s.User,"launcher.ini");
            var initial=s.InstanceId;
            var settings=s.SettingsFile;
            var previous=Files.Hash(settings);
            Files.Write(Path.Combine(s.Data,"save"),"untouched");
            var good=s.ProfileFile;
            var goodHash=Files.Hash(good);
            string languageValue=File.ReadAllText(state);
            Files.Write(state,"\uFEFF\uFEFF"+languageValue);
            s=new Store(root,"en");
            Check(s.InstanceId==initial && !s.Recovered,"multiple BOM launcher config");
            Files.Write(state,"bad");
            Reject(()=>s.SaveGlobal(),"settingsChanged");
            Reject(()=>new Store(root,"en",null,()=>false),"badFile");
            Check(File.ReadAllText(state)=="bad" && Files.Hash(settings)==previous &&
                !Directory.GetFiles(s.User,"*.bak").Any(),"external edits and declined recovery preserved");
            bool offered=false;
            using(var file=new FileStream(state,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                bool blocked=false;
                try {new Store(root,"en",null,()=>{offered=true;return true;});}
                catch(IOException){blocked=true;}
                Check(blocked && !offered,"locked file never offered as corrupt");
            }
            s=new Store(root,"en",null,()=>true);
            Check(s.Recovered && s.InstanceId==initial && s.ProfileFile==good && !s.Global.On("Direct") &&
                File.ReadAllText(Directory.GetFiles(s.User,"launcher.ini.unreadable-*.bak").Single())=="bad" &&
                Files.Hash(settings)==previous && Files.Hash(good)==goodHash &&
                File.ReadAllText(Path.Combine(s.Data,"save"))=="untouched","atomic launcher recovery preserves instance and user data");
            s=new Store(root,"ru");
            Check(!s.Recovered && s.InstanceId==initial && s.Global.Get("Language")=="en","recovered launcher survives restart");
            var wrong=s.Saved.Copy();
            wrong["Output"]="4k";
            wrong["Cap"]="500";
            wrong["Scale"]="near90";
            wrong["Hdr"]="1";wrong["Nits"]="400";wrong["White"]="500";
            wrong["Stream"]="7";wrong["Cache"]="12";wrong["Layout"]="Stock";wrong["Model"]="K";
            wrong["bind.Stock.A"]="Mouse1,0x01";
            wrong["bind.Stock.B"]="RShift";
            wrong["Extension"]="keep";
            wrong["Name"]="Tests";
            string id=Files.Id(),path=Path.Combine(s.ProfileDir,id+".ini");
            wrong.Save(path);
            var prior=Files.Hash(path);
            Check(s.ProfileList().Count==1 && s.Repairable().Single().Id==id,"inactive damaged profile can be recovered");
            Reject(()=>s.ReadProfile(id),"invalidProfile");
            s.RepairProfile(id,"Copy");
            var p=s.Saved;
            Check(s.ProfileId!=id && p["Name"]=="Copy" && p["Model"]=="K" && p["Scale"]=="near90" &&
                p["Output"]=="1920x1080" && p["Cap"]=="30" && p["Nits"]=="auto" &&
                p["Stream"]=="auto" && p["Cache"]=="8" && p["Extension"]=="keep" &&
                !p.ContainsKey("bind.Stock.A") && p["bind.Stock.B"]=="RShift" &&
                !s.Repairable().Any() && Files.Hash(path)==prior,"settings-level repairs keep unrelated values and the original file");
            s=new Store(root,"en");
            var active=s.ProfileFile;
            wrong.Save(active);
            string current=Files.Hash(s.SettingsFile);
            Reject(()=>s.Save(p),"settingsChanged");
            Reject(()=>new Store(root,"en",null,null,(lang,name)=>false),"invalidProfile");
            Check(Files.Hash(s.SettingsFile)==current && Files.Hash(active)==prior,"cancelled profile repair writes nothing");
            s=new Store(root,"en",null,null,(lang,name)=>lang=="en" && name=="Tests");
            Check(s.Recovered && s.ProfileFile!=active && s.Saved["Scale"]=="near90" && s.Saved["Model"]=="K" &&
                Files.Hash(active)==prior && !Profiles.Export(s.Saved).ContainsKey("RepairedFrom"),"repair active to independent copy without leaking metadata");
            var bad=s.Saved.Copy();bad["bind.stock.a"]="bad-key";
            Reject(()=>Profiles.Validate(bad),"invalidBinding");
            var bindings=s.Bindings;
            Files.Write(bindings,"A=Q\nB=0xFF\nnewer=1\nY=K\nbad line\ny=S\n");
            var previousBindings=Files.Hash(bindings);
            var original=Profiles.Map(s.Saved);
            Check(s.ReadBindings() && Profiles.Map(s.Saved)["A"]=="Q" && Profiles.Map(s.Saved)["Y"]==original["Y"] &&
                Profiles.Map(s.Saved)["B"]==original["B"] && Files.Hash(bindings)==previousBindings,
                "disambiguate mixed good, invalid and duplicate F10 edits without replacing the input");
            Check(s.WriteBindings() && Bag.Read(bindings).Get("newer")=="1" && !s.WriteBindings() &&
                Files.Hash(Directory.GetFiles(Path.GetDirectoryName(bindings),"*.bak").Single())==previousBindings,
                "one byte-exact backup before replacing malformed F10 bindings");
            Files.Write(state,"invalid during confirmation");
            Reject(()=>new Store(root,"en",null,()=>{Files.Write(state,"another edit");return true;}),"settingsChanged");
            Check(File.ReadAllText(state)=="another edit" && Directory.GetFiles(s.User,"launcher.ini.unreadable-*.bak").Length==1,
                "abandon stale recovery if editor replaces the file");
        }
    }
}
