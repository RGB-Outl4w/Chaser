using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Chaser
{
    // One session, assembled under Session's lock. Only the fixed labels below
    // and converted numeric values are persisted. No I/O on the game path.
    internal sealed class TimingLog
    {
        const int Capacity=6*1024*1024;
        const string Header="{\"chaserTiming\":1,\"session\":\"";
        static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
        readonly int limit;
        readonly string choices;
        // Preserve the wire format and the 6 MiB limit. Evict old submission
        // details before frame series, and rare events last. Sequence numbers
        // keep rows sharing a clock tick in host arrival order at save time.
        struct Sample
        {
            public long Order;
            public byte[] Bytes;
        }
        readonly Queue<Sample>[] rows={new Queue<Sample>(),new Queue<Sample>(),new Queue<Sample>()};
        readonly long[] dropped=new long[3];
        int used;
        long sequence;
        // Delivery blocks are emitted once per 60 native frames. Keep the
        // two counters independent, including their sample denominators.
        // Neither the SDK nor DXGI reports physical display scanout here.
        internal int DxgiIntervals {get;private set;}
        internal int DxgiPresents {get;private set;}
        internal int SdkIntervals {get;private set;}
        internal int SdkOutputs {get;private set;}
        int lastDelivery;
        void Delivery(int[] block)
        {
            // Same order as stages/delivery.rs Block::log and Series below.
            int first=block[0],focused=block[1],ok=block[2],ids=block[3];
            int covered=block[9],outputs=block[10],singles=block[11],doubles=block[12];
            int resets=block[14],dxgi=block[15],presents=block[16];
            if(first%60!=1 || first<=lastDelivery || focused!=60 || ok!=60 || ids>60 ||
                block[4]>60 || block[13]>60 || resets>60 || dxgi>60 || covered>ids ||
                covered>60-resets || singles>covered || doubles>covered-singles ||
                outputs<singles+2*doubles || outputs>singles+2*doubles+6*(covered-singles-doubles))return;
            lastDelivery=first;
            // A static or disjoint DXGI counter cannot establish delivery.
            // Queued presents can span a block boundary. Never derive them
            // from SDK totals or a requested generation multiplier.
            if(dxgi==60 && presents>0 && presents<=int.MaxValue-DxgiPresents && DxgiIntervals<=int.MaxValue-60)
            {
                DxgiIntervals+=60;
                DxgiPresents+=presents;
            }
            if(covered>0 && outputs<=int.MaxValue-SdkOutputs && covered<=int.MaxValue-SdkIntervals)
            {
                SdkIntervals+=covered;
                SdkOutputs+=outputs;
            }
        }
        static int Priority(string group)
        {
            switch(group)
            {
                case "preload":case "gpu":case "gpu_wait":case "freeze":case "pipeline":case "slow":return 2;
                case "memory":case "delivery":case "native":return 1;
                default:return 0;
            }
        }
        internal TimingLog(Bag active,int limit=Capacity)
        {
            this.limit=Math.Max(0,Math.Min(limit,Capacity));
            // Numeric choice indexes refer to the option lists in this build.
            choices=string.Join(",",Profiles.Options.Select(o=>"\""+o.Key+"\":"+
                Array.IndexOf(o.Values,active.Get(o.Key)).ToString(Inv)));
        }
        void Add(long ms,string group,string values)
        {
            int priority=Priority(group);
            string line="{\"ms\":"+ms.ToString(Inv)+",\""+group+"\":{"+values+"}}\n";
            // All field names are fixed ASCII, all values invariant numbers.
            if(line.Length>limit){dropped[priority]++;return;}
            for(int i=0;i<=priority && used+line.Length>limit;i++)
            {
                while(rows[i].Count>0 && used+line.Length>limit)
                {
                    used-=rows[i].Dequeue().Bytes.Length;
                    dropped[i]++;
                }
            }
            if(used+line.Length>limit){dropped[priority]++;return;}
            var bytes=Encoding.ASCII.GetBytes(line);
            rows[priority].Enqueue(new Sample{Order=sequence++,Bytes=bytes});
            used+=bytes.Length;
        }
        internal void Memory(long ms,int used,long available,long commit,long working)
        {
            Add(ms,"memory",FormattableString.Invariant($"\"private_mib\":{used},\"free_mib\":{available},\"commit_free_mib\":{commit},\"working_mib\":{working}"));
        }
        static readonly Regex Window=new Regex(@" interval_samples=([0-9]{1,9}) over_target=([0-9]{1,9}) at_budget=([0-9]{1,9}) min_headroom_mb=Some\((-?[0-9]{1,9})\) interval_refused=([0-9]{1,18})\s*\z");
        // Whitelisted allocator snapshots. Counters are cumulative. A cache entry
        // leaving the store does not guarantee its heap was returned to DXGI.
        static readonly string[] Residency={
            "shared_mb","shared_budget_mb","retired_alias_lt10_mb","retired_alias_10_60_mb","retired_alias_ge60_mb",
            "evicted_copy_lt10_mb","evicted_copy_10_60_mb","evicted_copy_ge60_mb","copy_sample_mb","copy_cap_mb",
            "copy_room_mb","alias_layouts","alias_reset_keys","alias_loose_keys","fg_pairs_idle","fg_pairs_busy",
            "target_high_total","target_failed_total","alias_high_total","alias_normal_total","alias_failed_total","paging_refused_total","gpu_in_flight",
            "alias_late_objects","target_discards_total","discard_reads_total","slab_live_mb","slab_held_mb","slab_swept_total",
            "direct_live_mb","direct_held_mb","card_copy_mb","card_hash_mb","geometry_tiles_mb","structure_tiles_mb","position_tiles_mb","stale_tables_total",
            "free_in_layer_heaps_mb","target_mb","heaps_mb","taken_mb","kept_mb","moved","moved_mb",
            "dropped","no_room","pool_mb","pool_budget_mb","pipelines","cold_enabled","cold_checks","cold_groups","cold_bytes"
        };
        static string Counters(string line,string[] names)
        {
            var fields=new StringBuilder();
            foreach(string name in names)
            {
                string prefix=" "+name+"=";
                int at=line.IndexOf(prefix,StringComparison.Ordinal);
                if(at<0)continue;
                at+=prefix.Length;
                int end=line.IndexOf(' ',at);
                if(end<0)end=line.Length;
                if(end-at>20 || !ulong.TryParse(line.Substring(at,end-at),NumberStyles.None,Inv,out ulong n))continue;
                fields.Append(",\"").Append(name.Replace("_mb","_mib")).Append("\":").Append(n.ToString(Inv));
            }
            return fields.ToString();
        }
        static readonly string[] Pools={
            "Streamed","Textures","Copies","FedHeap","Geometry","RayTracing","Bind","FrameGen",
            "Sharpen","RayReconstruction","Upload","ReadBack","Diagnostics","AliasPool"
        };
        // The host prints non-empty pools by size. Never assume a fixed order
        // or copy arbitrary labels from a log line into the timing file.
        static string PoolSizes(string line)
        {
            const string prefix=" pools=";
            int at=line.IndexOf(prefix,StringComparison.Ordinal);
            if(at<0)return "";
            at+=prefix.Length;
            int end=line.IndexOf(" textures_bytes_placed_",at,StringComparison.Ordinal);
            if(end<=at || end-at>512)return "";
            var fields=new StringBuilder();
            var seen=new bool[Pools.Length];
            foreach(string item in line.Substring(at,end-at).Split(','))
            {
                string[] pair=item.Trim().Split(' ');
                if(pair.Length!=2)continue;
                int index=Array.IndexOf(Pools,pair[0]);
                if(index<0 || seen[index] || !uint.TryParse(pair[1],NumberStyles.None,Inv,out uint n))continue;
                seen[index]=true;
                fields.Append(",\"pool_").Append(Pools[index].ToLowerInvariant()).Append("_mib\":").Append(n.ToString(Inv));
            }
            return fields.ToString();
        }
        internal void Card(long ms,int used,int budget,int pressure,string line)
        {
            string fields=FormattableString.Invariant($"\"card_mib\":{used},\"budget_mib\":{budget},\"pressure\":{pressure}");
            var w=Window.Match(line);
            if(w.Success)
            {
                long Value(int i)=>long.Parse(w.Groups[i].Value,Inv);
                fields+=FormattableString.Invariant($",\"samples\":{Value(1)},\"over_target\":{Value(2)},\"at_budget\":{Value(3)},\"min_headroom_mib\":{Value(4)},\"refused\":{Value(5)}");
            }
            Add(ms,"gpu",fields+Counters(line,Residency)+PoolSizes(line));
        }
        static readonly string[] QueueFields={"wait","seconds","queue","target","own_fence","gfx","gfx_sent",
            "compute","compute_sent","copy","copy_sent","cross_known","gfx_wait","compute_wait","line_known",
            "gfx_oldest","compute_oldest"};
        internal void GpuWait(long ms,string line,bool ended)
        {
            Add(ms,"gpu_wait","\"ended\":"+(ended?"1":"0")+Counters(line,ended?new[]{"wait","ms"}:QueueFields));
        }
        static readonly string[] FreezeFields={"card_ms","relay_ms","pipeline_ms","compiling_ms","paging_ms",
            "disk_ms","pending_pipelines","menu","building","pending_reads","oldest_read_ms","min_free_mb","budget_mb","card_mb"};
        internal void Freeze(long ms,ulong frame,int duration,bool ended,string line)
        {
            int end=line.IndexOf(" ; longest waits:",StringComparison.Ordinal);
            string fields=end>=0?Counters(line.Substring(0,end),FreezeFields):"";
            Add(ms,"freeze",FormattableString.Invariant($"\"frame\":{frame},\"duration_ms\":{duration},\"ended\":{(ended?1:0)}")+fields);
        }
        static readonly string[] WaitFields={"frame","rts","being_made"};
        static readonly string[] Kinds={"compute","graphics_depth","graphics_no_depth","quad_mask","bake"};
        internal void Wait(long ms,int duration,string line,string kind,bool hinted)
        {
            int index=Array.IndexOf(Kinds,kind);
            string fields=FormattableString.Invariant($"\"wait_ms\":{duration},\"kind\":{index},\"startup_hint\":{(hinted?1:0)}");
            if(line.Contains(" made_here=true "))fields+=",\"made_here\":1";
            else if(line.Contains(" made_here=false "))fields+=",\"made_here\":0";
            Add(ms,"pipeline",fields+Counters(line,WaitFields));
        }
        internal void Frames(long ms,int first,string[] values)
        {
            if(values.Length!=60 || first<=0)return;
            var parsed=new string[60];
            for(int i=0;i<60;i++)
            {
                if(!int.TryParse(values[i],NumberStyles.Integer,Inv,out int n) || n<=0)return;
                parsed[i]=n.ToString(Inv);
            }
            Add(ms,"native","\"first\":"+first.ToString(Inv)+",\"us\":["+string.Join(",",parsed)+"]");
        }

        // A missing field or unexpected value drops this sample only. Never copy
        // text received from the host, including device reports or plugin output.
        static readonly (string marker,string group,string[] fields)[] Series={
            ("larp_gpu::stages::delivery: Chaser delivery ","delivery","first focused ok ids ticks tick_us peak_tick_us fg_us present_us covered outputs singles doubles hudless resets dxgi presents refreshes".Split(' ')),
            ("larp_gpu::host: submission detail for long frame ","uploads","dt_ms submit_lock_ms prep_setup_ms prep_refresh_ms prep_send_ms send_tiles_ms send_mips_ms send_textures_ms send_objects_ms send_pieces_ms send_buffers_ms send_copy_queue_ms send_card_ms send_close_ms async_submit_ms sync_submit_ms relay_wait_ms".Split(' ')),
            ("larp_gpu::host: Chaser slow frame ","slow","frame interval_us present_us prepare_us gpu_wait_us copy_us readback_us pipeline_wait_us draws".Split(' ')),
            ("larp_gpu::host: Chaser submission totals ","submit","end frames draws prepare_ms host_wait_ms dropped_count indirect_count".Split(' ')),
            ("larp_gpu::host: Chaser copy totals ","copy","end frames fed_bytes lists signals dependencies queue_waits".Split(' ')),
            ("larp_gpu::host: Chaser relay totals ","relay","end frames ahead waits capacity capacity_us other_us".Split(' ')),
            ("larp_gpu::host: Chaser queue clock ","queue","end frames title_ms shared_ms sends_ms unknown_ms setup_ms empty_ms empty_while_submitter_working_ms submit_wait_ms both_ready_ms graphics_wait_ms compute_wait_ms".Split(' '))
        };
        internal void Observe(long ms,string line)
        {
            if(line.Length>1024 || (!line.Contains(": Chaser ") && !line.Contains(": submission detail for long frame ")))return;
            if(line.Contains("larp_gpu::pipeline::created: Chaser predictive graphics preload "))
            {
                string fields=Counters(line,new[]{"known","base","extra","limit","recent"});
                if(fields.Length>0)Add(ms,"preload",fields.Substring(1));
                return;
            }
            foreach(var series in Series)
            {
                int start=line.IndexOf(series.marker,StringComparison.Ordinal);
                if(start<0)continue;
                string[] values=line.Substring(start+series.marker.Length).TrimEnd().Split(' ');
                // Drop free-form relay descriptions. Only known numeric fields can reach disk.
                if(series.group=="uploads" && values.Length>series.fields.Length)Array.Resize(ref values,series.fields.Length);
                if(values.Length!=series.fields.Length)return;
                var delivery=series.group=="delivery"?new int[values.Length]:null;
                for(int i=0;i<values.Length;i++)
                {
                    string key=series.fields[i];
                    if(!values[i].StartsWith(key+"=",StringComparison.Ordinal) ||
                        !decimal.TryParse(values[i].Substring(key.Length+1),NumberStyles.AllowDecimalPoint|NumberStyles.AllowExponent,Inv,out var n) ||
                        n<0 || (key!="draws" && !key.EndsWith("_ms",StringComparison.Ordinal) && n!=decimal.Truncate(n)))return;
                    if(delivery!=null && !int.TryParse(values[i].Substring(key.Length+1),NumberStyles.None,Inv,out delivery[i]))
                        delivery=null; // Preserve the existing raw numeric trace, skip the summary.
                    values[i]="\""+key+"\":"+n.ToString("0.######",Inv);
                }
                if(delivery!=null)Delivery(delivery);
                Add(ms,series.group,string.Join(",",values));
                return;
            }
        }

        void WriteTo(Stream stream,string start)
        {
            void Text(string s)
            {
                byte[] bytes=Files.Utf8.GetBytes(s);
                stream.Write(bytes,0,bytes.Length);
            }
            Text(start);
            var iter=rows.Select(q=>q.GetEnumerator()).ToArray();
            var active=new bool[iter.Length];
            for(int i=0;i<iter.Length;i++)active[i]=iter[i].MoveNext();
            while(true)
            {
                int next=-1;
                for(int i=0;i<iter.Length;i++)
                    if(active[i] && (next<0 || iter[i].Current.Order<iter[next].Current.Order))next=i;
                if(next<0)break;
                byte[] bytes=iter[next].Current.Bytes;
                stream.Write(bytes,0,bytes.Length);
                active[next]=iter[next].MoveNext();
            }
            Text(dropped.Any(n=>n!=0)
                ?FormattableString.Invariant($"{{\"limited\":1,\"dropped_detail\":{dropped[0]},\"dropped_core\":{dropped[1]},\"dropped_events\":{dropped[2]}}}\n")
                :"{\"limited\":0}\n");
        }

        static bool ValidId(string id)=>id!=null && Regex.IsMatch(id,@"\A[0-9]{8}-[0-9]{6}-[0-9]{3}\z");
        // Replace the oldest of three owned slots. Check identity and content
        // again on write so a changed file cannot turn into our rotation target.
        internal bool Save(string folder,string id)
        {
            if(!ValidId(id))return false;
            try
            {
                Files.PlainParents(folder);
                string target=null,stamp=null,oldest=null;
                for(int i=0;i<3;i++)
                {
                    string path=Path.Combine(folder,"timing-"+i.ToString(Inv)+".jsonl");
                    if(!File.Exists(path) && !Directory.Exists(path)){target=path;stamp="";break;}
                    Files.Plain(path);
                    using(var previous=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
                    {
                        byte[] prefix=new byte[Header.Length+22];
                        if(previous.Length>Capacity+16384 || previous.Read(prefix,0,prefix.Length)!=prefix.Length)continue;
                        string header=Encoding.ASCII.GetString(prefix);
                        if(!header.StartsWith(Header,StringComparison.Ordinal))continue;
                        string saved=header.Substring(Header.Length,19);
                        if(!ValidId(saved) || header.Substring(Header.Length+19)!="\"}\n")continue;
                        if(oldest!=null && string.CompareOrdinal(oldest,saved)<=0)continue;
                        previous.Position=0;
                        target=path;stamp=Files.Hash(previous);oldest=saved;
                    }
                }
                if(target==null)return false;
                string start=Header+id+"\"}\n{\"choices\":{"+choices+"}}\n";
                Files.WriteAtomic(target,stream=>WriteTo(stream,start),stamp);
                return true;
            }
            catch(IOException){return false;}
            catch(UnauthorizedAccessException){return false;}
            catch(System.Security.SecurityException){return false;}
            catch(InvalidDataException){return false;}
        }
    }
}
