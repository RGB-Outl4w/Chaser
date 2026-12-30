using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace Chaser
{
    internal static partial class Checks
    {
        static void VerifyBenchmark(Gpu gpu)
        {
            var s=new Store(Path.Combine(Output,"bench-fixture-"+Files.Id()),"en");
            s.Install["Game"]=Path.Combine(Output,"ExternalGame");
            s.Install["Shaders"]=Path.Combine(Output,"ExternalPack");
            s.SaveInstall();
            var token=CancellationToken.None;
            var p=s.Saved.Copy();
            p["Generation"]="opti";p["Warp"]="1";p["Adaptive"]="assist";
            p["Scale"]="near90";p["Cap"]="40";
            var collision=p.Copy();
            Profiles.SetBinding(collision,"A","F11");
            Reject(()=>Benchmark.Native(collision),"benchKey");
            string save=Path.Combine(s.Data,"7952987A","saves","a","story");
            string setting=Path.Combine(s.Data,"7952987A","settings.ini");
            string storage=Path.Combine(s.Data,"7952987A","storage","config");
            string plugin=Path.Combine(s.User,"Mods","never.asi");
            string extra=Path.Combine(s.Data,"7952987A","temp","temporary.dat");
            string cache=Path.Combine(s.Cache,"pipelines","chaser-waits.txt");
            Files.Write(save,"original");Files.Write(storage,"settings");Files.Write(setting,"fps=30");
            Files.Write(plugin,"invalid");Files.Write(extra,"temporary");Files.Write(cache,"learned");
            s.RecordGood();s.WriteBindings();
            var original=new[]{s.SettingsFile,s.ProfileFile,s.LastGood,s.Bindings,save,setting,storage,plugin,extra,cache}.ToDictionary(f=>f,Files.Hash);
            var cancelled=new CancellationToken(true);
            bool stopped=false;
            try {using(var ignored=new Benchmark(s,p,cancelled)){}}
            catch(OperationCanceledException){stopped=true;}
            Check(stopped && !Directory.Exists(Path.Combine(s.DataRoot,"Benchmarks")),"cancel before start creates nothing");
            string workspace,privateCache;
            using(var run=new Benchmark(s,p,token))
            {
                workspace=run.Test.Root;privateCache=run.Test.Cache;
                string testSave=Path.Combine(run.Test.Data,"7952987A","saves","a","story");
                Check(!run.WasPrepared && File.ReadAllText(testSave)=="original" &&
                    File.ReadAllText(Path.Combine(run.Test.Data,"7952987A","storage","config"))=="settings" &&
                    File.ReadAllText(Path.Combine(run.Test.Data,"7952987A","settings.ini"))=="fps=30" &&
                    !Directory.Exists(Path.Combine(run.Test.Data,"7952987A","temp")) && !Directory.Exists(Path.Combine(run.Test.User,"Mods")),
                    "disposable saves, settings and storage exclude unrelated files");
                File.WriteAllText(testSave,"different");
                var session=new Session{Benchmark=new BenchMeasure()};
                var plan=run.Plan(gpu,session);
                var e=plan.EnvironmentVariables;
                Check(e["CHASER_BENCHMARK"]=="60" && e["LARP_PERF_OVERLAY"]=="simple" && e["LARP_NO_MODS"]=="1" &&
                    e["LARP_MODS_DIR"]==null && e["CHASER_OPTISCALER"]==null && e["CHASER_ADAPTIVE"]==null &&
                    e["CHASER_SLOW_KEYS"]==null && e["LARP_FRAME_GENERATION"]=="0" && e["LARP_XESS_FG"]=="0" &&
                    e["LARP_FRAME_WARP"]=="off" && e["LARP_UPSCALER_SCALE"]=="0.9" && e["LARP_FRAME_RATE"]=="40" &&
                    e["LARP_DATA_DIR"]!=s.Data && e["LARP_CACHE_DIR"]!=s.Cache && e["LARP_MNK_BINDINGS"]!=s.Bindings &&
                    !session.FgAttempt && !session.Mods,"native only, no mod loader, injected input or player learning");
                Check(p["Generation"]=="opti" && p.On("Warp") && p["Adaptive"]=="assist" && !File.Exists(s.Pending),
                    "test leaves selected settings and recovery markers alone");
                Files.Write(Path.Combine(privateCache,"cache-sentinel"),"repeat");run.MarkPrepared();
            }
            Check(!Directory.Exists(workspace) && Directory.Exists(privateCache) &&
                original.All(pair=>Files.Hash(pair.Key)==pair.Value),"scratch removed, player files byte-identical");
            using(var run=new Benchmark(s,p,token))
            {
                Check(run.WasPrepared && run.Test.Root!=workspace && run.Test.Cache==privateCache &&
                    File.ReadAllText(Path.Combine(run.Test.Data,"7952987A","saves","a","story"))=="original",
                    "warm test uses isolated cache and a fresh starting save");
                run.Test.Saved["Generation"]="opti";
                Reject(()=>run.Plan(gpu,new Session()),"benchUnsafe");
            }
            using(var run=new Benchmark(s,p,token))
            {
                var guard=Path.Combine(run.Test.Root,".isolated");
                string id=File.ReadAllText(guard);
                Files.Write(guard,"changed");
                Reject(run.Dispose,"benchUnsafe");
                Files.Write(guard,id);
            }
            // The marker is advisory and never grants write access to another file.
            string prepared=Path.Combine(s.DataRoot,"Benchmarks","prepared");
            var owned=File.ReadAllText(prepared);
            Files.Write(prepared,"unknown marker");
            using(var run=new Benchmark(s,p,token))
            {
                Check(!run.WasPrepared,"unknown cache marker cannot identify a previous run");
                run.MarkPrepared();
            }
            Check(File.ReadAllText(prepared)=="unknown marker","unknown marker left alone");
            Files.Write(prepared,owned);
            File.Delete(Path.Combine(privateCache,"cache-sentinel"));
            using(var run=new Benchmark(s,p,token))Check(!run.WasPrepared,"empty benchmark cache after a cleanup");
            var invalid=new Store(Path.Combine(Output,"not-owned-"+Files.Id()),"en");
            Files.Write(Path.Combine(invalid.DataRoot,"Benchmarks","existing"),"private");
            Reject(()=>new Benchmark(invalid,invalid.Saved,token),"benchUnsafe");
            Check(File.ReadAllText(Path.Combine(invalid.DataRoot,"Benchmarks","existing"))=="private","foreign benchmark folder untouched");

            const string complete="Chaser benchmark complete frames=1800 elapsed_us=60000000 p50_us=33333 p95_us=33400 p99_us=39500 worst_us=120000 hitches=3 severe=1 hitch_us=230000 local_mb=6700 shared_mb=88 disturbed=0 pairs=1799 median_delta=200 p95_delta=5200 jumps=88";
            var seq=new BenchMeasure();
            var reading=new Session{Benchmark=seq};
            reading.Observe(complete);
            Check(seq.Record==null,"summary without host handshake rejected");
            reading.Observe(" INFO Chaser benchmark ready");
            reading.Sample(20111,0,0);
            reading.Observe(" INFO Chaser benchmark started");
            reading.Sample(8345,0,0);
            seq.Stall(115);seq.Pressure();
            reading.Observe(complete.Replace("60000000","12000"));
            reading.Observe(complete.Replace("p95_us=33400","p95_us=50000"));
            reading.Observe(complete.Replace("pairs=1799","pairs=1798"));
            reading.Observe(complete.Replace("jumps=88","jumps=1800"));
            reading.Observe(complete.Replace("median_delta=200","median_delta=5800"));
            reading.Observe(complete.Replace("disturbed=0","disturbed=1"));
            Check(seq.Record==null,"truncated or inconsistent sample rejected");
            reading.Observe(" INFO "+complete);
            var row=seq.Finish(Benchmark.Native(p),false,gpu.Id);
            Check(row.Number("Pairs")==1799 && row.Number("Delta")==200 && row.Number("Delta95")==5200 &&
                row.Number("Jumps")==88,"consecutive intervals retained in recorder order");
            Check(BenchMeasure.Valid(row) && BenchMeasure.Fps(row)==30 && row.Number("P99")==39500 &&
                row.Number("Over50")==3 && row.Number("HitchUs")==230000 && row.Number("Waits")==1 &&
                row.Number("Pressure")==1 && row.Number("Ram")==8345 && row.Number("Local")==6700 &&
                row["Scale"]=="near90" && !row.On("Background") && !row.Encode().Contains("original"),
                "native benchmark records window only and snapshots allowlisted settings");
            foreach(var bad in new[]{ "P50=-1","Worst=49000","P99=5000","P95=bad","HitchUs=120000",
                "Over100=4","ElapsedUs=4000000000","Disturbed=2","Background=yes","Ram=-120","Delta=-10","Over50=0" })
            {
                var altered=row.Copy();
                var parts=bad.Split('=');
                altered[parts[0]]=parts[1];
                Check(!BenchMeasure.Valid(altered),"inconsistent saved benchmark excluded "+parts[0]);
            }
            var missing=row.Copy();missing.Remove("HitchUs");
            Check(!BenchMeasure.Valid(missing),"truncated result excluded");
            VerifyBenchmarkLoad(complete);
        }

        static void VerifyBenchmarkLoad(string complete)
        {
            var seq=new BenchMeasure();
            seq.Observe("Chaser benchmark ready");seq.Observe("Chaser benchmark started");
            seq.Load(0.7);seq.Load(0.25);seq.Load(0.1);seq.Load(0.5);seq.Load(0.5);
            Check(!seq.Background,"transient load is not sustained");
            seq.Load(0.22);seq.Observe(complete.Replace("disturbed=0 pairs=1799 median_delta=200 p95_delta=5200 jumps=88",
                "disturbed=1 pairs=0 median_delta=0 p95_delta=0 jumps=0"));
            Check(seq.Record.On("Background") && seq.Record.On("Disturbed"),"background activity and focus loss retained");
            Check(seq.SustainedPercent==22 && !seq.Comparable,"sustained CPU floor excludes a transient peak");
            foreach(var lang in new[]{new Locale("en"),new Locale("ru")})
                Check(seq.Warning(lang).Contains(lang.T("benchFocus")) && seq.Warning(lang).Contains("22%") &&
                    !seq.Warning(lang).Contains(lang.T("benchNoLoad")),"benchmark disturbance reasons "+lang.Code);
            seq=new BenchMeasure();
            seq.Cpu(100,0,0);
            seq.Observe("Chaser benchmark ready");seq.Observe("Chaser benchmark started");
            seq.Cpu(200,20,50);seq.Cpu(300,40,100);seq.Cpu(400,60,150);
            seq.Cpu(0,0,0);
            seq.Cpu(600,100,250);seq.Cpu(700,120,300);seq.Cpu(800,140,350);
            seq.Observe(complete);
            Check(!seq.LoadChecked && !seq.Comparable && !seq.Background,
                "unavailable counters break the CPU sample chain and protect the previous result");
            foreach(var lang in new[]{new Locale("en"),new Locale("ru")})
                Check(seq.Warning(lang)==lang.T("benchNoLoad")+"\n"+lang.T("benchDisturbed"),
                    "unavailable CPU counters explained separately "+lang.Code);
            seq.Cpu(900,160,400);
            Check(!seq.LoadChecked,"late counter reading cannot qualify a completed run");
            seq=new BenchMeasure();
            seq.Observe("Chaser benchmark ready");seq.Observe("Chaser benchmark started");
            seq.Cpu(100,10,20);seq.Cpu(200,30,80);seq.Cpu(300,50,140);seq.Cpu(400,70,200);
            seq.Observe(complete);
            Check(seq.LoadChecked && seq.Background && seq.SustainedPercent==20 && !seq.Comparable,
                "sustained 20 percent counts after subtracting idle and game CPU");
            var english=new Locale("en");
            Check(seq.Warning(english)==english.T("benchBusy",20)+"\n"+english.T("benchDisturbed"),
                "CPU-only warning does not blame a focus change");
            seq=new BenchMeasure();
            seq.Observe("Chaser benchmark ready");seq.Observe("Chaser benchmark started");
            seq.Load(0.5);seq.Load(0.29);seq.Load(0.3);seq.Load(0.1);
            Check(seq.SustainedPercent==29,"display the strongest three-reading floor without truncating 29 to 28");
            seq=new BenchMeasure();
            seq.Observe("Chaser benchmark ready");seq.Observe("Chaser benchmark started");
            seq.Cpu(0,0,0);
            seq.Cpu(100,10,20);seq.Cpu(200,30,90);seq.Cpu(300,50,160);seq.Cpu(400,70,230);
            seq.Observe(complete);
            Check(seq.Comparable && !seq.Background && seq.SustainedPercent==10,
                "three quiet intervals after recovery qualify a clean run");
            Check(seq.Warning(new Locale("en"))=="","clean run has no disturbance warning");
            seq=new BenchMeasure();
            seq.Observe("Chaser benchmark ready");seq.Observe("Chaser benchmark started");
            seq.Observe("Chaser benchmark sample limit");seq.Observe(complete);
            Check(seq.Record==null,"incomplete capture cannot produce a score");
        }
    }
}
