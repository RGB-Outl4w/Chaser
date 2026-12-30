using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Chaser
{
    internal sealed class BenchMeasure
    {
        static readonly string[] Names={"Frames","ElapsedUs","P50","P95","P99","Worst","Over50","Over100","HitchUs","Local","Shared","Disturbed","Pairs","Delta","Delta95","Jumps"};
        static readonly Regex Result=new Regex(@"Chaser benchmark complete frames=(\d{1,5}) elapsed_us=(\d{1,10}) p50_us=(\d{1,10}) p95_us=(\d{1,10}) p99_us=(\d{1,10}) worst_us=(\d{1,10}) hitches=(\d{1,5}) severe=(\d{1,5}) hitch_us=(\d{1,10}) local_mb=(\d{1,8}) shared_mb=(\d{1,8}) disturbed=([01]) pairs=(\d{1,5}) median_delta=(\d{1,10}) p95_delta=(\d{1,10}) jumps=(\d{1,5})\s*\z");
        internal bool Ready,Started,Limit;
        internal bool LoadChecked {get;private set;}
        internal int SustainedPercent=>(int)((decimal)sustained*100);
        internal bool Background=>sustained>=0.2;
        internal bool Comparable=>Record!=null && LoadChecked && !Background && !Record.On("Disturbed");
        internal Bag Record {get;private set;}
        int peakRam,waits,worst,pressure,consecutive;
        long lastTotal,lastIdle,lastCpu;
        double older,previous,sustained;

        internal string Warning(Locale lang)
        {
            if(Record==null || Comparable)return "";
            string reason=Record.On("Disturbed")?lang.T("benchFocus"):"";
            string load=!LoadChecked?lang.T("benchNoLoad"):Background?lang.T("benchBusy",SustainedPercent):"";
            return string.Join("\n",new[]{reason,load,lang.T("benchDisturbed")}.Where(s=>s!=""));
        }

        internal void Memory(int mb)
        {
            if(Started && Record==null)peakRam=Math.Max(peakRam,mb);
        }
        // Establish the baseline inside the capture window. Never bridge a
        // failed counter read or a counter reset with a multi-tick average.
        internal void Cpu(long total,long idle,long cpu)
        {
            if(!Started || Record!=null)return;
            long dt=total-lastTotal;
            if(lastTotal>0 && dt>0 && idle>=lastIdle && idle-lastIdle<=dt && cpu>=lastCpu)
                Load(Math.Max(0,(dt-(idle-lastIdle)-(cpu-lastCpu))/(double)dt));
            else consecutive=0;
            lastTotal=total;lastIdle=idle;lastCpu=cpu;
        }
        internal void Load(double fraction)
        {
            if(!Started || Record!=null)return;
            if(++consecutive>=3)
            {
                LoadChecked=true;
                // Highest floor sustained for three consecutive intervals.
                double floor=Math.Min(fraction,Math.Min(older,previous));
                sustained=Math.Max(sustained,floor);
            }
            older=previous;previous=fraction;
        }
        internal void Stall(int ms)
        {
            if(!Started || Record!=null)return;
            waits++;worst=Math.Max(worst,ms);
        }
        internal void Pressure()
        {
            if(Started && Record==null)pressure++;
        }
        internal void Observe(string line)
        {
            if(Record!=null || line.Length>512 || line.Contains("title said:"))return;
            if(line.EndsWith("Chaser benchmark ready",StringComparison.Ordinal)){Ready=true;return;}
            if(!Ready)return;
            if(line.EndsWith("Chaser benchmark started",StringComparison.Ordinal)){Started=true;return;}
            if(!Started || Limit)return;
            if(line.EndsWith("Chaser benchmark sample limit",StringComparison.Ordinal)){Limit=true;return;}
            var match=Result.Match(line);
            if(!match.Success)return;
            var value=new Bag();
            for(int i=0;i<Names.Length;i++)
            {
                if(!int.TryParse(match.Groups[i+1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out int n))return;
                value[Names[i]]=n.ToString(CultureInfo.InvariantCulture);
            }
            if(!ValidSample(value))return;
            value["Ram"]=peakRam.ToString(CultureInfo.InvariantCulture);
            value["Waits"]=waits.ToString(CultureInfo.InvariantCulture);
            value["WorstWait"]=worst.ToString(CultureInfo.InvariantCulture);
            value["Pressure"]=pressure.ToString(CultureInfo.InvariantCulture);
            value["Background"]=Background?"1":"0";
            Record=value;
        }

        static bool Counts(Bag row,string[] names) => names.All(k=>
            int.TryParse(row.Get(k),NumberStyles.None,CultureInfo.InvariantCulture,out _));

        // Use the same bounds on live reports and on saved results. A
        // partial write must not become a zero-hitch or higher-FPS score.
        static bool ValidSample(Bag row)
        {
            if(!Counts(row,Names) || row.Number("Disturbed")>1 || !ValidPairs(row))return false;
            int n=row.Number("Frames"),worst=row.Number("Worst"),elapsed=row.Number("ElapsedUs");
            int late=row.Number("Over50"),severe=row.Number("Over100"),time=row.Number("HitchUs");
            return n>=2 && n<=16384 && elapsed>=60000000 && worst<=elapsed &&
                ((long)worst+1)*n>=elapsed && row.Number("P50")>0 &&
                row.Number("P50")<=row.Number("P95") && row.Number("P95")<=row.Number("P99") &&
                row.Number("P99")<=worst && late<=n && severe<=late && time<=elapsed &&
                (worst>=50000)==(late>0) && (worst>=100000)==(severe>0) &&
                time>=50000L*(late+severe) && time<=(long)worst*late && (late==0 || time>=worst);
        }

        static bool ValidPairs(Bag row)
        {
            if(row.On("Disturbed"))return row.Number("Pairs")==0 && row.Number("Delta")==0 &&
                row.Number("Delta95")==0 && row.Number("Jumps")==0;
            return row.Number("Pairs")==row.Number("Frames")-1 &&
                row.Number("Delta")<=row.Number("Delta95") && row.Number("Delta95")<=row.Number("Worst") &&
                row.Number("Jumps")<=row.Number("Pairs");
        }

        public Bag Finish(Bag profile,bool reused,string adapter,Bag session=null)
        {
            if(Record==null)return null;
            var row=Record.Copy();
            row["Schema"]="2";
            row["Reused"]=reused?"1":"0";
            row["Adapter"]=long.TryParse(adapter,out var luid)?luid.ToString(CultureInfo.InvariantCulture):"0";
            row["Utc"]=DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            foreach(string k in new[]{"Output","Upscaler","Scale","Model","Cap","Ray","Texture","Pacing","Reconstruct","Generation","Warp"})
                row[k]=profile[k];
            if(PortWatch.Active(profile))
            {
                bool observed=session!=null && PortWatch.Observed(profile,session);
                row["PortWatchMode"]=profile["Upscaler"];
                row["PortWatchFrame"]=!observed?"unknown":PortWatch.TargetSize(session)?"first":"mismatch";
                foreach(string k in new[]{"RenderW","RenderH","OutputW","OutputH"})
                    row[k]=observed?session[k]:"0";
            }
            return row;
        }
        internal static bool Valid(Bag row)
        {
            if(row.Get("Schema")!="2" || !ValidSample(row) ||
                !Counts(row,new[]{"Ram","Waits","WorstWait","Pressure","Background","Reused"}) ||
                row.Number("Background")>1 || row.Number("Reused")>1 ||
                row.Get("Generation")!="off" || row.Get("Warp")!="0")return false;
            // Preserve schema-2 history. 4K needs the exact tagged tester
            // settings and a matching evaluated SDK frame, never maxima.
            bool tester=row.ContainsKey("PortWatchMode") || row.ContainsKey("PortWatchFrame");
            if(tester && (row.Get("Output")!=PortWatch.Output || row.Get("PortWatchFrame")!="first" ||
                row.Get("PortWatchMode")!=row.Get("Upscaler") ||
                (row.Get("Upscaler")!="dlss" && row.Get("Upscaler")!="fsr") ||
                row.Get("Ray")!="hardware" || row.Get("Scale")!="quality" ||
                row.Get("Reconstruct")!="0" || !PortWatch.TargetSize(row)))return false;
            return Profiles.Options.Where(o=>(!tester || o.Key!="Output") &&
                new[]{"Output","Upscaler","Scale","Model","Cap","Ray","Texture","Pacing","Reconstruct"}
                .Contains(o.Key)).All(o=>o.Values.Contains(row.Get(o.Key)));
        }
        internal static double Fps(Bag row)=>row.Number("Frames")*1000000.0/row.Number("ElapsedUs");
    }
}
