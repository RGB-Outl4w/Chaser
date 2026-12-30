using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Globalization;

namespace Chaser
{
    internal static class Saves
    {
        static readonly string[] Titles={"7952987A","00000000"};

        // Mirror xgamesave's container identity for the ASCII story slots.
        // Discovery never prunes staged or unreadable versions.
        static bool Complete(DirectoryInfo slot,DirectoryInfo version)
        {
            string v=version.Name;
            ulong number;
            if(v.Length<2 || v[0]!='v' || v[1]=='0' ||
                !ulong.TryParse(v.Substring(1),NumberStyles.None,CultureInfo.InvariantCulture,out number))return false;
            Files.Plain(version.FullName);
            var file=new FileInfo(Path.Combine(version.FullName,"manifest"));
            if(!file.Exists)return false;
            Files.Plain(file.FullName);
            using(var stream=file.OpenRead())
            using(var reader=new BinaryReader(stream))
            {
                if(stream.Length>1048576)return false;
                int field=0;
                var utf8=new UTF8Encoding(false,true);
                while(stream.Position<stream.Length)
                {
                    if(stream.Length-stream.Position<4)return false;
                    uint size=reader.ReadUInt32();
                    if(size>stream.Length-stream.Position)return false;
                    byte[] data=reader.ReadBytes((int)size);
                    string name;
                    try {name=utf8.GetString(data);}catch(DecoderFallbackException){return false;}
                    if(field==0)
                    {
                        if(name.Length!=8 || !name.StartsWith("SARC",StringComparison.OrdinalIgnoreCase) ||
                            name.Skip(4).Any(x=>x<'0'||x>'9'))return false;
                        ulong hash=0xcbf29ce484222325UL;
                        foreach(byte b in data)hash=unchecked((hash^b)*0x100000001b3UL);
                        if(!string.Equals(slot.Name,name+"~"+hash.ToString("x16"),StringComparison.OrdinalIgnoreCase))return false;
                    }
                    if(field>=2)
                    {
                        string blob=Path.Combine(version.FullName,(field-2).ToString(CultureInfo.InvariantCulture));
                        if(name.Length==0 || !File.Exists(blob))return false;
                        Files.Plain(blob);
                    }
                    field++;
                }
                return field>2;
            }
        }

        public static int Count(string root)
        {
            int count=0,visited=0;
            foreach(string title in Titles)
            {
                string saves=Path.Combine(root,"data",title,"saves");
                Files.PlainParents(saves);
                if(!Directory.Exists(saves))continue;
                foreach(var user in new DirectoryInfo(saves).EnumerateDirectories())
                {
                    Files.Plain(user.FullName);
                    foreach(var space in user.EnumerateDirectories())
                    {
                        Files.Plain(space.FullName);
                        foreach(var slot in space.EnumerateDirectories("SARC*"))
                        {
                            if(++visited>32768)throw new InvalidDataException("unsafePath");
                            Files.Plain(slot.FullName);
                            if(slot.EnumerateDirectories("v*").Any(v=>Complete(slot,v)))count++;
                        }
                    }
                }
            }
            return count;
        }

        public static string Backup(string root,string backups)
        {
            Files.PlainParents(backups);
            if(Files.Nested(backups,root))throw new InvalidDataException("unsafePath");
            string dest=Path.Combine(backups,DateTime.UtcNow.ToString("yyyyMMdd-HHmmss",CultureInfo.InvariantCulture)+"-"+Files.Id());
            string stage=dest+".partial";
            if(Directory.Exists(stage) || Directory.Exists(dest))throw new InvalidDataException("unsafePath");
            long bytes=0;
            int files=0;
            foreach(string title in Titles)
            {
                string saves=Path.Combine(root,"data",title,"saves");
                Files.PlainParents(saves);
                if(!Directory.Exists(saves))continue;
                Benchmark.Copy(saves,Path.Combine(stage,"data",title,"saves"),1,ref bytes,ref files,CancellationToken.None,true);
            }
            if(bytes==0 || Count(root)!=Count(stage))throw new InvalidDataException("backupFailed");
            Directory.Move(stage,dest);
            return dest;
        }
    }
}
