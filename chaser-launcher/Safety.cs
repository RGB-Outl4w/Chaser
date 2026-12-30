using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Chaser
{
    internal sealed class Space
    {
        public const long MiB=1024L*1024, GiB=1024*MiB;
        public long Free, Hard, Target, Current, Decoded, SettingsFree;
        long missing;
        public string Volume, SettingsVolume;
        public bool Blocked => Free < Hard || SettingsFree < 128*MiB;
        public bool Warn => Free < Target || SettingsFree < 512*MiB;
        public static string Size(long bytes) => bytes < 0 ? "—" : (bytes / (double)GiB).ToString("0.00") + " GiB";

        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern bool GetDiskFreeSpaceEx(string folder,out ulong available,out ulong total,out ulong free);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern bool GetVolumePathName(string file, StringBuilder volume, int length);

        public static long Available(string directory,out string volume)
        {
            var dir=new DirectoryInfo(directory);
            while (dir != null && !dir.Exists) dir=dir.Parent;
            if (dir == null || !GetDiskFreeSpaceEx(dir.FullName,out ulong value,out _,out _))
                throw new InvalidDataException("unknownSpace");
            var mount=new StringBuilder(512);
            if (!GetVolumePathName(dir.FullName,mount,mount.Capacity)) throw new InvalidDataException("unknownSpace");
            volume=mount.ToString();
            return checked((long)value);
        }
        static long SizeOf(string path)
        {
            var file=new FileInfo(path);
            if (!file.Exists) return 0;
            Files.Plain(path);
            return file.Length;
        }
        // Only active cache components count as credit. Backups and unrelated
        // files have already reduced free space and must not earn any credit.
        static long Total(string dir)
        {
            if (!Directory.Exists(dir)) return 0;
            long total=0;
            var todo=new Stack<string>();
            todo.Push(dir);
            while (todo.Count != 0)
            {
                string here=todo.Pop();
                Files.Plain(here);
                foreach(var f in new DirectoryInfo(here).EnumerateFileSystemInfos())
                {
                    if ((f.Attributes & FileAttributes.ReparsePoint)!=0) throw new InvalidDataException("unsafePath");
                    if (f is FileInfo file) total=checked(total+file.Length);
                    else todo.Push(f.FullName);
                }
            }
            return total;
        }
        public static Space Plan(long free,long stateFree,long decoded,long shaders,long pipelines,long images,int cap)
        {
            // Reserve 2 GiB for the volume and a further 2 GiB for save growth,
            // indexes and new shaders in the planning warning. A full plan
            // exceeds observed use. It isn't a write quota or a reservation.
            long missing=Math.Max(0,GiB-shaders)+Math.Max(0,2*GiB-pipelines)+Math.Max(0,GiB-images);
            var space=new Space {
                Free=free, SettingsFree=stateFree, Decoded=decoded,
                Current=decoded+shaders+pipelines+images,
                missing=missing
            };
            space.UpdateCap(cap);
            return space;
        }
        public void UpdateCap(int cap)
        {
            long append=Math.Max(0,cap*GiB-Decoded);
            Hard=2*GiB+Math.Min(append,512*MiB)+Math.Min(missing,2*GiB);
            Target=4*GiB+append+missing;
        }
        public static Space Check(Store store,Bag b)
        {
            string root=store.DataRoot;
            if (Files.InCheckout(root) || Files.Nested(root,store.User) || Files.Nested(store.Root, root) ||
                Files.Nested(root, Path.Combine(store.Root,"Engine"))) throw new InvalidDataException("unsafePath");
            foreach(string k in new[]{"Game","Shaders"})
            {
                string other=store.Install.Get(k);
                if (other.Length>0 && (Files.Nested(root,other) || Files.Nested(store.Root,other) ||
                    Files.Nested(other,store.Cache) || Files.Nested(other,store.Data))) throw new InvalidDataException("unsafePath");
            }
            Files.PlainParents(root);
            Files.PlainParents(store.InstanceDir);
            Total(store.Data); // Reject nested save junctions. Saves never earn disk credit.
            foreach (string dir in new[]{store.Cache,Path.Combine(store.Cache,"dstorage")})
                if (Directory.Exists(dir)) Files.Plain(dir);
            string cache=store.Cache;
            long decoded=SizeOf(Path.Combine(cache,"dstorage","data.bin"));
            long shaders=Total(Path.Combine(cache,"shaders"));
            long pipelines=Total(Path.Combine(cache,"pipelines"));
            long images=Total(Path.Combine(cache,"images"));
            var result=Plan(Available(root,out string volume),Available(store.User,out string settings),
                decoded,shaders,pipelines,images,b.Number("Cache",8));
            result.Volume=volume;
            result.SettingsVolume=settings;
            return result;
        }
        public static void CheckWrites(Store store)
        {
            foreach(var d in new[]{store.User,store.InstanceDir,store.DataRoot,store.Cache,store.Data})
                Files.Writable(d);
        }
    }

    internal static partial class Package
    {
        public const string GameFile="game_scarlett_master.exe";
        public static readonly string Engine = Path.Combine(Files.Root,"Engine");
        public static readonly string Host = Path.Combine(Engine,"ChaserHost.exe");
        public static readonly string[] GameFiles = { GameFile,"MicrosoftGame.config","Bink2Scarlett.dll","XboxBvhBuilder.dll",
            "amd_fidelityfx_loader_xbox.dll","libHttpClient.GDK.dll","anim.rpf","audio.rpf","common.rpf","data.rpf",
            "levels.rpf","movies.rpf","navmeshes.rpf","packs.rpf","script.rpf","shaders.rpf","textures.rpf" };
        static readonly string[][] Manifest = Files.Asset("Manifest").Split(new[]{'\n','\r'},StringSplitOptions.RemoveEmptyEntries)
            .Select(s=>s.Split('|')).ToArray();

        internal const string DiagnosticName="ChaserDiag24_8bd9f1ce";
        internal static readonly string DiagnosticHost=Path.Combine(Engine,DiagnosticName+".exe");
        internal static bool WithDiagnosticHost => Manifest.Any(r=>r[0]=="engine" && r[1]==DiagnosticName+".exe");
        public static void Runtime()
        {
            if (!Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess || Environment.OSVersion.Version.Major<10)
                throw new InvalidDataException("osMissing");
            if(!new[]{"MSVCP140.dll","VCRUNTIME140.dll","VCRUNTIME140_1.dll"}
                .All(file=>File.Exists(Path.Combine(Environment.SystemDirectory,file))))
                throw new InvalidDataException("vcMissing");
            CheckManifest(Engine,"engine",true);
        }
        public static void CheckManifest(string root, string type, bool checkExtra)
        {
            string error = type=="engine" ? "badRuntime" : "badShaders";
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) throw new InvalidDataException(error);
            Files.PlainParents(root);
            var expected=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var row in Manifest.Where(r=>r[0]==type))
            {
                string p=Path.Combine(root,row[1]);
                if (!File.Exists(p)) throw new InvalidDataException(type=="pack" && !p.EndsWith(".dxil") ? "missingSidecar" : error);
                Files.Plain(p);
                string hash=Files.Hash(p);
                if (hash!=row[2] && !StableHost.Compatible(type,row[1],hash)) throw new InvalidDataException(error);
                expected.Add(Path.GetFullPath(p));
            }
            if (expected.Count==0) throw new InvalidDataException(error);
            if (!checkExtra) return;
            if (type=="pack")
            {
                if (Directory.GetFiles(root).Any(p=>!expected.Contains(Path.GetFullPath(p))
                    && new[]{".dxil",".interface",".views",".bindings"}.Contains(Path.GetExtension(p).ToLowerInvariant())))
                    throw new InvalidDataException("badShaders");
            }
            else
            {
                foreach(string child in Directory.GetDirectories(root))
                {
                    Files.Plain(child);
                    string name=Path.GetFileName(child).ToLowerInvariant();
                    // Older 16:10 runs could leave one empty work directory.
                    // It may not contain any files, links or subdirectories.
                    if(name=="ultrawide" && !Directory.EnumerateFileSystemEntries(child).Any())continue;
                    if ((name!="d3d12" && name!="dlss") || Directory.GetDirectories(child).Length!=0)
                        throw new InvalidDataException("staleRuntime");
                }
                foreach(string p in Directory.GetFiles(root,"*",SearchOption.AllDirectories))
                    if (!expected.Contains(Path.GetFullPath(p))) throw new InvalidDataException("staleRuntime");
            }
        }
        // Match the host's precedence even for case-sensitive directories.
        // Never treat a broken primary manifest as a valid secondary one.
        static string GameManifest(string game)
        {
            string primary=Path.Combine(game,"MicrosoftGame.config");
            if(File.Exists(primary))return primary;
            string alt=Path.Combine(game,"MicrosoftGame.Config.txt");
            string fallback=File.Exists(alt)?alt:null;
            foreach(string path in Directory.EnumerateFiles(game))
            {
                string name=Path.GetFileName(path);
                if(name.Equals("MicrosoftGame.config",StringComparison.OrdinalIgnoreCase))return path;
                if(fallback==null && name.Equals("MicrosoftGame.config.txt",StringComparison.OrdinalIgnoreCase))fallback=path;
            }
            return fallback??primary;
        }
        public static string[] MissingGameFiles(string game)
        {
            if(string.IsNullOrWhiteSpace(game) || !Directory.Exists(game) || !Path.IsPathRooted(game))
                return new[]{GameFile};
            return GameFiles.Where(name=>{
                try
                {
                    string path=name=="MicrosoftGame.config"?GameManifest(game):Path.Combine(game,name);
                    return !File.Exists(path) || new FileInfo(path).Length==0;
                }
                catch(IOException){return true;}
                catch(UnauthorizedAccessException){return true;}
            }).ToArray();
        }
        public static void Inputs(Store store)
        {
            string game=store.Install.Get("Game");
            if(MissingGameFiles(game).Length!=0)throw new InvalidDataException("badGame");
            if (Files.InCheckout(game) || Files.Nested(game,store.Root) || Files.Nested(store.Root,game))
                throw new InvalidDataException("unsafePath");
            string shaders=store.Install.Get("Shaders");
            if (shaders.Length==0 || !Path.IsPathRooted(shaders) || Files.Nested(shaders,store.Root))
                throw new InvalidDataException("badShaders");
            CheckManifest(shaders,"pack",true);
        }
        public static string FindPack()
        {
            string story=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Chaser","Story");
            return FindPack(story,Path.GetDirectoryName(BuiltPack));
        }
        internal static string FindPack(string story,string parent)
        {
            try
            {
                if (Directory.Exists(story))
                    foreach(var dir in Directory.GetDirectories(story).Take(16))
                    {
                        var pack=Path.Combine(dir,"target","chaser","shader-replace");
                        if (!Directory.Exists(pack)) continue;
                        try { CheckManifest(pack,"pack",true); return pack; }
                        catch (IOException) {} catch (InvalidDataException) {}
                    }
            }
            catch (UnauthorizedAccessException) {} catch (IOException) {}
            try { return Prepared(parent)??""; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException) { return ""; }
        }

        public static string FindGame(string pack)
        {
            string game=Environment.GetEnvironmentVariable("LARP_GAME_DIR");
            if (!string.IsNullOrEmpty(game) && File.Exists(Path.Combine(game,GameFile))) return game;
            // Read only a literal path from our legacy launcher. Never invoke
            // a script, expand variables or follow an arbitrary shortcut.
            if (string.IsNullOrEmpty(pack)) return "";
            var old=new DirectoryInfo(pack).Parent?.Parent?.Parent;
            if (old==null || old.Parent?.Name!="Story") return "";
            string script=Path.Combine(old.FullName,"scripts","chaser.ps1");
            if (!File.Exists(script)) return "";
            foreach (string line in File.ReadLines(script).Take(12))
            {
                var match=System.Text.RegularExpressions.Regex.Match(line,@"^\s*\[string\]\$Title\s*=\s*'([a-zA-Z]:\\[^']+)'\s*,\s*$");
                if (match.Success && File.Exists(Path.Combine(match.Groups[1].Value,GameFile))) return match.Groups[1].Value;
            }
            return "";
        }
    }
}
