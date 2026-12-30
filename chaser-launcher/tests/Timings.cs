using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Chaser
{
    internal static partial class Checks
    {
        static void CheckDiscovery()
        {
            var plan=new ProcessStartInfo();
            var active=Profiles.Defaults();
            plan.EnvironmentVariables["CHASER_DISCOVERY"]="1";
            plan.EnvironmentVariables["CHASER_WITNESS24"]="1";
            plan.EnvironmentVariables["CHASER_WITNESS24_PATH"]="inherited";
            plan.EnvironmentVariables["LARP_NO_MODS"]="1";
            Session Open(Bag settings,string grant=null,bool mods=false,bool benchmark=false)
            {
                var s=new Session{Mods=mods};
                if(benchmark)s.Benchmark=new BenchMeasure();
                s.EnableDiscovery(settings,active,plan,grant);
                return s;
            }
            bool Closed()=>new[]{"CHASER_DISCOVERY","CHASER_WITNESS24","CHASER_WITNESS24_PATH"}
                .All(k=>plan.EnvironmentVariables[k]==null);
            var user=Directory.CreateDirectory(Path.Combine(Output,Files.Id())).FullName;
            var reports=Path.Combine(user,"Sessions");
            var root=Path.Combine(user,"Diagnostics24");
            const string id="20261001-000000-001";
            Check(Open(new Bag {["Discovery"]="1"}).Discovery==null && Closed() &&
                DiagnosticPlay.TakeSlot(user,reports,"../bad")==null && !Directory.Exists(root),
                "ordinary play, cancellation and invalid ID cannot grant a capture");
            string grant=DiagnosticPlay.TakeSlot(user,reports,id);
            Check(grant==Path.Combine(root,"slot-1.txt") && !File.Exists(grant) &&
                File.ReadAllText(Path.ChangeExtension(grant,".lease"))=="session="+id+"\n","stable session lease");
            var on=new Bag {["History"]="1"};
            Check(Open(on,grant,true).Discovery==null && Open(on,grant,false,true).Discovery==null &&
                Open(new Bag {["History"]="0"},grant).Discovery==null && Closed(),"no mods, benchmarks or history bypass");
            active["Generation"]="opti";
            Check(Open(on,grant).Discovery==null && Closed(),"no opti diagnostics");
            active["Generation"]="3x";
            plan.EnvironmentVariables.Remove("LARP_NO_MODS");
            Check(Open(on,grant).Discovery==null && Closed(),"clean environment required");
            plan.EnvironmentVariables["LARP_NO_MODS"]="1";
            var s=Open(on,grant);
            Check(s.Discovery!=null && s.Timings==null && plan.EnvironmentVariables["CHASER_DISCOVERY"]=="1" &&
                plan.EnvironmentVariables["CHASER_WITNESS24"]=="1" && plan.EnvironmentVariables["CHASER_WITNESS24_PATH"]==grant,
                "opt-in discovery and witness path on 3x");
            File.WriteAllText(Path.Combine(root,"slot-2.txt"),"keep");
            for(int i=3;i<=8;i++)Check(DiagnosticPlay.TakeSlot(user,reports,id)==Path.Combine(root,"slot-"+i+".txt"),
                "exclusive recording lease");
            Check(Open(on,DiagnosticPlay.TakeSlot(user,reports,id)).Discovery==null && Closed() &&
                File.ReadAllText(Path.Combine(root,"slot-2.txt"))=="keep","exhaustion closed without replacing any evidence");
            Check(DiagnosticPlay.Idle("50, 25, 2000\r\n") && !DiagnosticPlay.Idle("65, 0, 0") &&
                !DiagnosticPlay.Idle("0, 26, 0") && !DiagnosticPlay.Idle("0, 0, 2001") &&
                !DiagnosticPlay.Idle("N/A, 0, 1") && !DiagnosticPlay.Idle("1, 0, 0\n1, 0, 0"),"strict single idle GPU gate");
            long ram=18500*Space.MiB,commit=29*Space.GiB,disk=DiagnosticPlay.ReserveBytes,cache=20*Space.GiB;
            Check(DiagnosticPlay.Fits(ram,commit,disk,cache) && !DiagnosticPlay.Fits(ram-1,commit,disk,cache) &&
                !DiagnosticPlay.Fits(ram,commit-1,disk,cache) && !DiagnosticPlay.Fits(ram,commit,disk-1,cache) &&
                !DiagnosticPlay.Fits(ram,commit,disk,cache-1),"diagnostic floors enforced independently");
            string line=" INFO larp_gpu::discovery: Chaser discovery program=6d7fe7745ab9c6d8 stage=compute kind=direct frame=123 x=4 y=3 z=1 count=2";
            s.Observe(line+" private");
            s.Observe(line.Replace("x=4","x=0"));
            s.Observe(line.Replace("direct","indirect"));
            s.Observe(line.Replace("y=3","y=4294967296"));
            s.Observe(line.Replace("direct","indirect").Replace("4 y=3 z=1","0 y=0 z=0"));
            s.Observe(line);
            var folder=Path.Combine(Output,Files.Id());
            var host=typeof(Session).Assembly.Location;
            Check(!s.Discovery.Save(folder,"../bad",host) && s.Discovery.Save(folder,id,host),"discovery session identity");
            var lines=File.ReadAllLines(Path.Combine(folder,"discovery-0.csv"));
            Check(lines.Length==4 && lines[2].EndsWith(",indirect,123,0,0,0,2") && lines[3].EndsWith(",direct,123,4,3,1,2")
                && lines[0].Contains(Files.Hash(host)),"strict shape, hash and no raw text");
            for(int i=0;i<300;i++)s.Observe(line);
            for(int i=1;i<8;i++)Check(s.Discovery.Save(folder,id,host),"bounded discovery slot");
            var last=Path.Combine(folder,"discovery-7.csv");
            Check(!s.Discovery.Save(folder,id,host) && !WorkloadLog.HasRoom(folder) && new FileInfo(last).Length<65536 &&
                File.ReadAllLines(last).Length==258 && File.ReadLines(last).First().EndsWith("limited=1") &&
                File.ReadAllLines(Path.Combine(folder,"discovery-0.csv")).SequenceEqual(lines),"discovery bounded, prior sessions preserved");
            string marker=Path.ChangeExtension(grant,".stop");
            File.WriteAllText(marker,"keep");
            s.StopRecording();
            s.Observe(line);
            Check(!s.StopRequested && s.Discovery==null && File.ReadAllText(marker)=="keep",
                "failed stop marker never overwrites evidence and drops pending report");
            var clean=Open(on);
            clean.StopRecording();
            Check(!clean.StopRequested && !clean.DiagnosticSession && clean.Discovery==null,"ordinary play ignores diagnostic stop");
        }

        static void CheckDelivery()
        {
            const string sample=" INFO larp_gpu::stages::delivery: Chaser delivery first=61 focused=60 ok=60 ids=60 ticks=60 tick_us=1123 peak_tick_us=56 fg_us=91 present_us=4023 covered=60 outputs=120 singles=0 doubles=60 hudless=60 resets=0 dxgi=60 presents=119 refreshes=120";
            var profile=Profiles.Defaults();
            var plan=new ProcessStartInfo();
            plan.EnvironmentVariables["LARP_NO_MODS"]="1";
            var off=new Session();
            off.Observe(sample);
            Check(off.Finish(0,profile,"").Number("DxgiIntervals")==0,"delivery summaries require timing opt-in");
            var s=new Session();
            s.EnableTimings(new Bag {["Timings"]="1"},profile,plan);
            string block(int first)=>sample.Replace("first=61","first="+first);
            s.Observe(sample);
            s.Observe(sample);
            s.Observe(block(1));
            s.Observe(block(121).Replace("focused=60","focused=59"));
            s.Observe(block(181).Replace("ok=60","ok=59"));
            s.Observe(block(241).Replace("outputs=120","outputs=361"));
            s.Observe(block(301).Replace("presents=119","presents=1.19e2"));
            s.Observe(block(361).Replace("presents=119","presents=4294967295"));
            s.Observe(block(421)+" private");
            s.Observe(block(481).Replace("dxgi=60","dxgi=59"));
            s.Observe(block(541).Replace("presents=119","presents=0").Replace("covered=60 outputs=120 singles=0 doubles=60","covered=20 outputs=37 singles=3 doubles=17"));
            s.Observe(block(601).Replace("covered=60 outputs=120 singles=0 doubles=60","covered=0 outputs=0 singles=0 doubles=0"));
            var row=Session.Numeric(s.Finish(0,profile,""));
            Check(row.Number("DxgiPresents")==238 && row.Number("DxgiIntervals")==120,
                "DXGI totals require complete, focused, accepted and advancing blocks");
            Check(row.Number("SdkOutputs")==277 && row.Number("SdkIntervals")==140,
                "SDK coverage is independent of queued DXGI counts and deduplicated");
            Check(!row.On("FgReported") && row.Number("AverageUs")==0 && row.Number("Frames")==0,
                "delivery counts never certify generation or increase native FPS");
        }

        static void CheckTimings()
        {
            CheckDiscovery();
            CheckDelivery();
            var dir=Path.Combine(Output,Files.Id());
            var settings=new Bag();
            var active=new Bag {["Name"]="PRIVATE",["Generation"]="off",["Scale"]="near90"};
            Session Start(bool mods=false,bool bench=false)
            {
                var s=new Session {Mods=mods};
                if(bench)s.Benchmark=new BenchMeasure();
                var plan=new ProcessStartInfo();
                plan.EnvironmentVariables["LARP_NO_MODS"]=mods?"0":"1";
                plan.EnvironmentVariables.Remove("CHASER_QUEUE_TOTALS");
                plan.EnvironmentVariables["CHASER_SLOW_KEYS"]="12345678901234567890123456789012";
                plan.EnvironmentVariables.Remove("CHASER_FRAME_CHECK");
                s.EnableTimings(settings,active,plan);
                Check((s.Timings!=null)==(plan.EnvironmentVariables["CHASER_QUEUE_TOTALS"]=="1" &&
                    plan.EnvironmentVariables["CHASER_FRAME_CHECK"]=="1"),"timing probes require eligible session");
                return s;
            }
            Check(Start().Timings==null,"timings off by default");
            settings["Timings"]="1";settings["History"]="0";
            Check(Start().Timings==null,"history off stops detailed timings");
            settings["History"]="1";
            Check(Start(true).Timings==null && Start(false,true).Timings==null,"mods and benchmarks excluded from session timing files");
            active["Generation"]="opti";
            Check(Start().Timings==null,"external generation excluded");
            active["Generation"]="off";
            var session=Start();
            Check(session.Timings!=null,"timings enabled");
            string prefix=" INFO larp_gpu::host: ";
            session.Observe(prefix+"PRIVATE");
            const string gpu=" WARN larp_gpu::host::cardwait: card wait ";
            string saw=gpu+"snapshot wait=7 seconds=";
            session.Observe(saw+"5 queue=1 target=45 gfx=55 compute=44 copy=9 line_known=0 PRIVATE");
            session.Observe(saw+"20 queue=1 target=45 gfx=55 compute=44 copy=9");
            session.Observe(gpu+"ended wait=7 ms=20100 what=PRIVATE");
            session.Observe(gpu+"ended wait=7 ms=20100");
            session.Observe(gpu+"ended wait=0 ms=1200");
            session.Observe(gpu+"snapshot wait=8 seconds=5");
            const string frozen=" WARN larp_gpu::stall::freeze: freeze: frame 123 ";
            session.Observe(frozen+"has not ended after 2200 ms; PRIVATE");
            session.Observe(frozen+"took 2400 ms; card_ms=1000 disk_ms=2100 ; longest waits: PRIVATE paging_ms=999 ");
            var incident=Start();
            incident.Observe("Chaser incident access");
            incident.Observe("Chaser incident card-wait-unobserved");
            incident.Observe("Chaser incident card-wait-observed");
            var fault=incident.Finish(1,active,"");
            Check(fault.Number("FirstException")==unchecked((int)0xc0000005) && fault.Number("GpuWaitFault")==2,
                "fault wait evidence does not replace the first incident");
            var counts=Start();
            counts.Observe(saw+"5"); counts.Observe(saw+"20"); counts.Observe(gpu+"snapshot wait=8 seconds=5");
            counts.Observe(gpu+"ended wait=7 ms=20100"); counts.Observe(gpu+"ended wait=7 ms=20100");
            counts.Observe(frozen+"has not ended after 2200 ms;"); counts.Observe(frozen+"took 2400 ms;");
            counts.Observe("Chaser incident card-wait-observed");
            var result=counts.Finish(1,active,"");
            Check(result.Number("GpuWaitOpen")==1 && result.Number("GpuWaitEnded")==1 && result.Number("GpuWaitMaxMs")==20100 &&
                result.Number("GpuWaitFault")==1 && result.Number("Waits")==0 && result.Number("Freezes")==1 &&
                result.Number("FreezeMaxMs")==2400,"GPU wait IDs, freezes and pipeline waits are independent");
            session.Observe(prefix+"submission detail for long frame dt_ms=62.4 submit_lock_ms=1 prep_setup_ms=1 prep_refresh_ms=1 prep_send_ms=8 send_tiles_ms=0 send_mips_ms=2.35 send_textures_ms=3 send_objects_ms=0 send_pieces_ms=0 send_buffers_ms=0 send_copy_queue_ms=1 send_card_ms=1 send_close_ms=0.65 async_submit_ms=1 sync_submit_ms=0 relay_wait_ms=0 top_relay_reason=PRIVATE");

            session.Observe(prefix+"Chaser copy totals end=99 frames=15 fed_bytes=PRIVATE lists=3 signals=2 dependencies=1 queue_waits=1");
            session.Observe(prefix+"Chaser copy totals end=101 frames=30 fed_bytes=734 lists=3 signals=2 dependencies=1 queue_waits=1");
            session.Observe(prefix+"Chaser slow frame frame=109 interval_us=55000 present_us=50 prepare_us=230 gpu_wait_us=17 copy_us=5 readback_us=1 pipeline_wait_us=0 draws=123");
            session.Observe(prefix+"Chaser submission totals end=121 frames=30 draws=3301.125 prepare_ms=1.125 host_wait_ms=0.25 dropped_count=0 indirect_count=3");
            session.Observe(" INFO larp_gpu::stages::delivery: Chaser delivery first=61 focused=60 ok=60 ids=60 ticks=60 tick_us=1123 peak_tick_us=56 fg_us=91 present_us=4023 covered=60 outputs=120 singles=0 doubles=60 hudless=60 resets=0 dxgi=60 presents=119 refreshes=120");
            session.Observe(" INFO larp_gpu::stages::transition: Chaser present block first=62 intervals_us=["+string.Join(", ",Enumerable.Repeat("33333",60))+"]");
            session.Observe(" INFO larp_gpu::pipeline::make: pipeline: stall on draw/dispatch ms=78 kind=\"compute\" rts=0 made_here=false frame=89 being_made=13 key=\"12345678901234567890123456789012\"");
            session.Observe(" INFO larp_gpu::cardmem: card memory summary x card_mb=5001 budget_mb=7050 target_mb=6000 refused=0 level=0 interval_samples=900 over_target=73 at_budget=2 min_headroom_mb=Some(-5) interval_refused=1");
            session.Sample(1111,7200*Space.MiB,10500*Space.MiB,990,945);
            session.Observe(" INFO larp_gpu::pipeline::created: Chaser predictive graphics preload known=26 base=1600 extra=0 limit=1600 recent=3178 fallback=false");
            session.Observe(" INFO larp_gpu::cardmem: card memory summary pools=Textures 820, PRIVATE 55, Streamed 1750, RayTracing 340, Streamed 11 textures_bytes_placed_count_bytes_held_count_bytes=[1] free_in_layer_heaps_mb=14 card_mb=6882 budget_mb=7000 target_mb=6782 heaps_mb=2176 taken_mb=2020 kept_mb=44 moved=5 moved_mb=9 dropped=1 no_room=12 pool_mb=1300 pool_budget_mb=1550 refused=0 level=3 pipelines=2100 cold_enabled=1 cold_checks=3 cold_groups=1 cold_bytes=1048576 residency= shared_mb=943 shared_budget_mb=15400 retired_alias_lt10_mb=8 retired_alias_10_60_mb=64 retired_alias_ge60_mb=12 evicted_copy_ge60_mb=23 copy_sample_mb=6210 copy_cap_mb=5000 copy_room_mb=0 alias_layouts=2 fg_pairs_busy=1 target_high_total=31 target_failed_total=0 alias_high_total=12 alias_normal_total=8 alias_failed_total=0 paging_refused_total=4 gpu_in_flight=3 alias_late_objects=4 target_discards_total=9 discard_reads_total=2 slab_live_mb=76 slab_held_mb=96 geometry_tiles_mb=752 stale_tables_total=1 interval_samples=900 over_target=898 at_budget=0 min_headroom_mb=Some(10) interval_refused=0");
            session.Observe(" INFO larp_gpu::cardmem: card memory summary x card_mb=5051 budget_mb=7000 target_mb=6800 heaps_mb=1PRIVATE cold_bytes=18446744073709551616 copy_room_mb=7PRIVATE shared_mb=-1 refused=0 level=0");
            const string id="20250101-020304-";
            Check(session.Timings.Save(dir,id+"000"),"numeric timing file written");
            string file=Directory.GetFiles(dir,"*.jsonl").Single();
            var data=File.ReadAllText(file);
            Check(data.Contains("\"send_mips_ms\":2.35") && !data.Contains("top_relay_reason"),"upload breakdown keeps only numeric fields");
            Check(!data.Contains("PRIVATE") && !data.Contains("12345678901234567890") && !data.Contains("larp_gpu") &&
                !data.Contains("\"end\":99") && data.Contains("\"fed_bytes\":734") && data.Contains("\"prepare_ms\":1.125"),"timings never include paths, raw output, profile names or pipeline keys");
            Check(data.Contains("\"outputs\":120") && data.Contains("\"gpu_wait_us\":17") && data.Contains("\"working_mib\":945") &&
                data.Contains("\"card_mib\":5001") && data.Contains("\"wait_ms\":78") && data.Contains("\"us\":[33333,33333"),"native intervals, SDK counts, queue waits and memory kept distinct");
            Check(data.Contains("\"min_headroom_mib\":-5") && data.Contains("\"at_budget\":2") && data.Contains("\"refused\":1"),"pressure between GPU snapshots survives");
            Check(data.Contains("\"gpu_wait\":{\"ended\":0,\"wait\":7,\"seconds\":5") &&
                data.Contains("\"disk_ms\":2100") && !data.Contains("\"paging_ms\":999") && data.Contains("\"compute\":44") && data.Contains("\"freeze\":{\"frame\":123,\"duration_ms\":2400,\"ended\":1"),
                "GPU queue snapshots and freeze timing persist without free text");
            Check(data.Contains("\"target_high_total\":31") && data.Contains("\"target_failed_total\":0"),"committed target priority counters");
            Check(data.Contains("\"alias_late_objects\":4") && data.Contains("\"discard_reads_total\":2") &&
                  data.Contains("\"slab_live_mib\":76") && data.Contains("\"geometry_tiles_mib\":752") &&
                  data.Contains("\"stale_tables_total\":1"),"allocation counters survive");
            Check(data.Contains("\"alias_normal_total\":8") && data.Contains("\"alias_failed_total\":0"),"heap priority changes survive");
            Check(data.Contains("\"shared_mib\":943") && data.Contains("\"retired_alias_ge60_mib\":12") &&
                data.Contains("\"evicted_copy_ge60_mib\":23") && data.Contains("\"copy_room_mib\":0") &&
                data.Contains("\"fg_pairs_busy\":1") && data.Contains("\"gpu_in_flight\":3") &&
                !data.Contains("\"evicted_copy_lt10_mib\"") && !data.Contains("\"copy_room_mib\":7") &&
                !data.Contains("\"shared_mib\":-1"),"residency ages, unavailable fields and zero copy headroom stay distinct");
            Check(data.Contains("\"heaps_mib\":2176") && data.Contains("\"taken_mib\":2020") &&
                data.Contains("\"kept_mib\":44") && data.Contains("\"pool_budget_mib\":1550") &&
                data.Contains("\"cold_bytes\":1048576") && data.Contains("\"cold_groups\":1") &&
                !data.Contains("18446744073709551616") && !data.Contains("\"heaps_mib\":1"),"bounded numeric residency breakdown");
            Check(data.Contains("\"pool_streamed_mib\":1750") && data.Contains("\"pool_raytracing_mib\":340") &&
                data.Contains("\"pool_textures_mib\":820") && !data.Contains("\"pool_streamed_mib\":11"),"only recognized memory pools captured once");
            Check(data.Contains("\"kind\":0") && data.Contains("\"being_made\":13") && data.Contains("\"made_here\":0") &&
                data.Contains("\"preload\":{\"known\":26") && data.Contains("\"recent\":3178"),"preload and stall causes without keys");
            Check(!session.Timings.Save(dir,"..") && File.ReadAllText(file)==data,"invalid timing ID rejected");
            File.WriteAllText(file,"PRIVATE");
            for(int i=1;i<=5;i++)Check(session.Timings.Save(dir,id+"00"+i),"rotate owned timing files");
            Check(Directory.GetFiles(dir,"*.jsonl").Length==3 && File.ReadAllText(file)=="PRIVATE","three slots, unrelated file never replaced");
            var limited=new TimingLog(active,256);
            for(int i=0;i<100;i++)limited.Memory(i,900,500,700,400);
            var tiny=Path.Combine(dir,"small");
            Check(limited.Save(tiny,id+"008") && File.ReadAllText(Directory.GetFiles(tiny).Single()).Contains("\"limited\":1"),"timing limit is reported");
            var tail=File.ReadAllText(Directory.GetFiles(tiny).Single());
            Check(tail.Contains("\"ms\":99,") && !tail.Contains("\"ms\":0,") &&
                tail.Contains("\"dropped_core\":98"),"oldest core rows roll over at a hard limit");
            var overflow=new TimingLog(active,900);
            overflow.Memory(10,1100,900,450,730);
            for(int i=0;i<80;i++)
                overflow.Observe(1000+i,prefix+"Chaser copy totals end=91 frames=30 fed_bytes=734 lists=4 signals=1 dependencies=3 queue_waits=1");
            overflow.Wait(8134,1825," frame=2486 made_here=true ","graphics_depth",false);
            overflow.Memory(8134,1200,850,400,720);
            overflow.Card(8200,6991,7000,3," kept_mb=64 cold_groups=2 ");
            var replay=Path.Combine(dir,"overflow");
            Check(overflow.Save(replay,id+"010"),"overfull timing log saved");
            string text=File.ReadAllText(Directory.GetFiles(replay).Single());
            int a=text.IndexOf("\"ms\":10,",StringComparison.Ordinal);
            int b=text.IndexOf("\"wait_ms\":1825",StringComparison.Ordinal);
            int c=text.IndexOf("\"private_mib\":1200",StringComparison.Ordinal);
            int d=text.IndexOf("\"cold_groups\":2",StringComparison.Ordinal);
            Check(a>=0 && a<b && b<c && c<d && text.Contains("\"dropped_detail\":") &&
                text.Contains("\"dropped_core\":0") && text.Contains("\"dropped_events\":0") &&
                text.Split('\n').Where(v=>v.StartsWith("{\"ms\":")).Sum(v=>v.Length+1)<=900,
                "detail yields to late waits, GPU and memory in arrival order");
            var another=Start();
            const string line=" INFO larp_gpu::pipeline::make: pipeline: stall on draw/dispatch ms=78 kind=\"compute\" frame=89 key=\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"";
            another.Observe(line);
            another.Observe(line);
            var detached=another.TakeTimings();
            another.Observe(line);
            var separate=Path.Combine(dir,"separate");
            Check(another.Timings==null && another.TakeTimings()==null && detached.Save(separate,id+"011"),
                "finished session releases the timing buffer and ignores late samples");
            var unknown=File.ReadAllText(Directory.GetFiles(separate).Single());
            Check(data.Contains("\"startup_hint\":1") && !unknown.Contains("aaaaaaaaaaaaaaaa") &&
                unknown.Split(new[]{"\"startup_hint\":0"},StringSplitOptions.None).Length==3,
                "startup hints remain distinct from waits learned during play");
            var original=Path.Combine(dir,"atomic.txt");
            File.WriteAllText(original,"original");
            try {
                Files.WriteAtomic(original,stream=>{stream.WriteByte(42);throw new IOException();},Files.Hash(original));
                throw new Exception("injected partial write succeeded");
            } catch(IOException) {}
            Check(File.ReadAllText(original)=="original" && !Directory.EnumerateFiles(dir,"*.tmp").Any(),
                "failed timing stream preserves existing data and cleans up staging");
            var blocked=Path.Combine(dir,"blocked");
            File.WriteAllText(blocked,"PRIVATE");
            Check(!limited.Save(blocked,id+"009") && File.ReadAllText(blocked)=="PRIVATE","unavailable timing folder never breaks play");
        }
    }
}
