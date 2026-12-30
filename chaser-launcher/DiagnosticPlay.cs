using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Chaser
{
    // A one-launch grant, never a profile or command-line setting. Slots
    // belong to the launcher, across all its instances. Keep leases even if
    // the host fails to start or exits before it sees a qualifying workload.
    internal static class DiagnosticPlay
    {
        internal const long ReserveBytes=490*Space.GiB+256*Space.MiB;
        const int Slots=8;
        internal static bool Idle(string csv)
        {
            var sample=Regex.Match(csv??"", @"\A([0-9]{1,3}), *([0-9]{1,3}), *([0-9]{1,6})(?:\r?\n)?\z");
            return sample.Success && int.Parse(sample.Groups[1].Value,CultureInfo.InvariantCulture)<65 &&
                int.Parse(sample.Groups[2].Value,CultureInfo.InvariantCulture)<=25 &&
                int.Parse(sample.Groups[3].Value,CultureInfo.InvariantCulture)<=2000;
        }

        internal static bool Fits(long available,long commit,long disk,long cacheFree) =>
            available>=18500*Space.MiB && commit>=29*Space.GiB &&
            disk>=ReserveBytes && cacheFree>=20*Space.GiB;

        internal static bool Ready(string user,long cacheFree,Gpu gpu)
        {
            try
            {
                if(gpu==null || gpu.Vendor!=0x10de)return false;
                string path=Path.Combine(Environment.SystemDirectory,"nvidia-smi.exe");
                Files.Plain(path);
                var info=new ProcessStartInfo(path,"--query-gpu=temperature.gpu,utilization.gpu,memory.used --format=csv,noheader,nounits"){
                    UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=Environment.SystemDirectory,
                    RedirectStandardOutput=true
                };
                using(var query=Process.Start(info))
                {
                    Runtime.WaitProbe(query,4000);
                    if(query.ExitCode!=0 || !Idle(query.StandardOutput.ReadToEnd()))return false;
                }
                var memory=new Hardware();
                memory.Memory();
                return Fits(memory.AvailableRam,memory.Commit,Space.Available(user,out _),cacheFree);
            }
            catch(Exception){return false;}
        }

        internal static string Reserve(string user,string sessions,string id)
        {
            try {return Space.Available(user,out _)>=ReserveBytes ? TakeSlot(user,sessions,id) : null;}
            catch(Exception){return null;}
        }

        internal static bool Save(WorkloadLog discovery,string sessions,string id,string host)
        {
            try {return Space.Available(sessions,out _)>=ReserveBytes && discovery.Save(sessions,id,host);}
            catch(Exception){return false;}
        }

        internal static bool RequestStop(string witness)
        {
            try
            {
                string marker=Path.ChangeExtension(witness,".stop");
                Files.PlainParents(Path.GetDirectoryName(marker));
                Files.Plain(Path.ChangeExtension(witness,".lease"));
                using(new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {}
                return true;
            }
            catch(Exception){return false;}
        }

        internal static string TakeSlot(string user,string sessions,string id)
        {
            try
            {
                if(!Regex.IsMatch(id??"",@"\A[0-9]{8}-[0-9]{6}-[0-9]{3}\z") || !Directory.Exists(user))return null;
                string root=Path.Combine(Path.GetFullPath(user),"Diagnostics24");
                Files.PlainParents(root);
                Files.PlainParents(sessions);
                // Reserve conservatively even when standalone discovery
                // reports from earlier releases occupy some report slots.
                if(!WorkloadLog.HasRoom(sessions))return null;
                Directory.CreateDirectory(root);
                Files.PlainParents(root);
                for(int i=1;i<=Slots;i++)
                {
                    string stem=Path.Combine(root,"slot-"+i.ToString(CultureInfo.InvariantCulture));
                    string lease=stem+".lease", output=stem+".txt";
                    if(File.Exists(stem+".stop") || Directory.Exists(stem+".stop"))continue;
                    if(File.Exists(output) || Directory.Exists(output) || File.Exists(lease) || Directory.Exists(lease))continue;
                    using(var file=new FileStream(lease,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        byte[] bytes=Files.Utf8.GetBytes("session="+id+"\n");
                        file.Write(bytes,0,bytes.Length);
                        file.Flush(true);
                    }
                    return output;
                }
            }
            catch(Exception){return null;}
            return null;
        }
    }
}
