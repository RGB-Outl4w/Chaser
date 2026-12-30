using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Chaser
{
    // Bounded metadata only. The host can report submitted commands without
    // proving shader invocations, visible writes, or indirect work dimensions.
    internal sealed class WorkloadLog
    {
        const int Capacity=64*1024, MaxRows=256, Slots=8;
        const string Marker=" INFO larp_gpu::discovery: Chaser discovery ";
        static readonly Regex Record=new Regex(
            @"\Aprogram=([0-9a-f]{16}) stage=(compute|vertex) kind=(direct|indirect) frame=([0-9]{1,19}) x=([0-9]{1,10}) y=([0-9]{1,10}) z=([0-9]{1,10}) count=([0-9]{1,20})\z",
            RegexOptions.CultureInvariant);
        readonly StringBuilder rows=new StringBuilder();
        int count;
        bool limited;
        internal void Observe(long ms,string line)
        {
            if(line.Length>512 || ms<0)return;
            int at=line.IndexOf(Marker,StringComparison.Ordinal);
            if(at<0)return;
            if(count>=MaxRows){limited=true;return;}
            var match=Record.Match(line.Substring(at+Marker.Length));
            if(!match.Success)return;
            var g=match.Groups;
            if(!long.TryParse(g[4].Value,out _) || !uint.TryParse(g[5].Value,out uint x) ||
                !uint.TryParse(g[6].Value,out uint y) || !uint.TryParse(g[7].Value,out uint z) ||
                !ulong.TryParse(g[8].Value,out ulong n) || n==0)return;
            if(g[3].Value=="indirect" ? (x|y|z)!=0 : x==0 || y==0 || z==0)return;
            rows.Append(ms.ToString(CultureInfo.InvariantCulture));
            for(int i=1;i<=8;i++)rows.Append(',').Append(g[i].Value);
            rows.Append('\n');
            count++;
        }

        internal static bool HasRoom(string folder)
        {
            for(int i=0;i<Slots;i++)
            {
                string path=Path.Combine(folder,"discovery-"+i+".csv");
                if(!File.Exists(path) && !Directory.Exists(path))return true;
            }
            return false;
        }

        // Called only after WaitForExit drains redirected stderr. Never
        // overwrite prior reports or use a player-controlled filename.
        internal bool Save(string folder,string id,string host)
        {
            if(!Regex.IsMatch(id??"",@"\A[0-9]{8}-[0-9]{6}-[0-9]{3}\z"))return false;
            try
            {
                Files.PlainParents(folder);
                string text="# chaser-discovery-v1 session="+id+" host_sha256="+Files.Hash(host)+
                    " limited="+(limited?"1":"0")+"\nms,program,stage,kind,frame,x,y,z,count\n"+rows;
                if(Encoding.UTF8.GetByteCount(text)>Capacity)return false;
                for(int i=0;i<Slots;i++)
                {
                    string path=Path.Combine(folder,"discovery-"+i+".csv");
                    if(File.Exists(path) || Directory.Exists(path))continue;
                    Files.Write(path,text,"");
                    return true;
                }
            }
            catch(Exception){return false;}
            return false;
        }
    }
}
