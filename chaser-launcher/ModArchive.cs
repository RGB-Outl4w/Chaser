using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;

namespace Chaser
{
    // Local plugin archives only. No installation scripts or changes to Engine.
    internal sealed class ModArchive : IDisposable
    {
        const long Limit=512L*1024*1024;
        readonly ZipArchive zip;
        readonly Dictionary<string,ZipArchiveEntry> entries=new Dictionary<string,ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        public string Name,Hash;
        public string[] Plugins;
        // A filename is a compatibility hint only. The manifest cannot authorize plugins or paths.
        public bool HasViseManifest {get; private set;}
        string LayoutError=>HasViseManifest?"modsZipManifestLayout":"modsZipLayout";
        public long Bytes;
        public int Count=>entries.Count;
        public void Dispose(){zip.Dispose();}

        static void ValidatePart(string part)
        {
            if(part.Length==0 || part.Length>120 || part.Trim()!=part || part.EndsWith(".") ||
                part.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || part.Contains("~") ||
                part.Any(c=>char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format) ||
                Regex.IsMatch(part.Split('.')[0].TrimEnd(),@"^(CON|AUX|NUL|PRN|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])$",
                    RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
                throw new InvalidDataException("modsZipUnsafe");
        }
        public ModArchive(string file)
        {
            Files.PlainParents(file);
            if(new FileInfo(file).Length>Limit)throw new InvalidDataException("modsZipSize");
            Name=Path.GetFileName(file);
            ValidatePart(Name);
            zip=ZipFile.OpenRead(file);
            try
            {
                if(zip.Entries.Count>4096)throw new InvalidDataException("modsZipSize");
                var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var plugins=new List<string>();
                foreach(var e in zip.Entries)
                {
                    string path=e.FullName.Replace('/','\\');
                    bool dir=path.EndsWith("\\");
                    if(dir)path=path.Substring(0,path.Length-1);
                    if(path.Length>200 || !names.Add(path))throw new InvalidDataException("modsZipUnsafe");
                    foreach(string part in path.Split('\\'))ValidatePart(part);
                    int attrs=e.ExternalAttributes,kind=(attrs>>16)&0xf000;
                    if((attrs&0x400)!=0 || (kind!=0 && kind!=(dir?0x4000:0x8000)))
                        throw new InvalidDataException("modsZipUnsafe");
                    if(dir){if(e.Length!=0)throw new InvalidDataException("modsZipUnsafe");continue;}
                    if(e.Length<0 || e.Length>Limit-Bytes)throw new InvalidDataException("modsZipSize");
                    Bytes+=e.Length;
                    string leaf=Path.GetFileName(path);
                    if(leaf.Equals("vise.mod.json",StringComparison.OrdinalIgnoreCase))HasViseManifest=true;
                    if(Regex.IsMatch(leaf,@"^(xinput[^.]*|dinput8|dxgi|version|winmm|dsound|d3d1[12]|winhttp)\.dll$",
                        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
                        throw new InvalidDataException("modsZipLoader");
                    if(Regex.IsMatch(leaf,@"\.(exe|com|bat|cmd|ps1|msi|lnk|url|scr|vbs|hta|reg|sys|cpl|pif|js|wsf)$",
                        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
                        throw new InvalidDataException("modsZipUnsafe");
                    if(leaf.EndsWith(".luau",StringComparison.OrdinalIgnoreCase) && zip.Entries.Count==1)
                        throw new InvalidDataException("modScript");
                    if(ProviderCatalog.Current.Blocked(leaf))throw new InvalidDataException("modProxy");
                    if(ModLibrary.Plugin(leaf))plugins.Add(path);
                    entries.Add(path,e);
                }
                if(plugins.Count==0 || plugins.Count>32)throw new InvalidDataException(LayoutError);
                // Strip one common wrapper, keeping all paths relative to the plugins.
                string parent=Path.GetDirectoryName(plugins[0]);
                if(!string.IsNullOrEmpty(parent))
                {
                    string prefix=parent+"\\";
                    if(parent.Contains("\\") || entries.Keys.Any(k=>!k.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException(LayoutError);
                    entries=entries.ToDictionary(p=>p.Key.Substring(prefix.Length),p=>p.Value,StringComparer.OrdinalIgnoreCase);
                }
                if(plugins.Any(p=>!string.Equals(Path.GetDirectoryName(p),parent,StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException(LayoutError);
                Plugins=plugins.Select(p=>Path.GetFileName(p)).OrderBy(n=>n,StringComparer.OrdinalIgnoreCase).ToArray();
                Hash=Files.Hash(file);
            }
            catch{Dispose();throw;}
        }

        public void Extract(string dest,string old)
        {
            var buffer=new byte[65536];
            foreach(var pair in entries)
            {
                string path=Path.Combine(dest,pair.Key);
                Files.PlainParents(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var input=pair.Value.Open())
                {
                    long left=pair.Value.Length;
                    while(left>0)
                    {
                        int n=input.Read(buffer,0,(int)Math.Min(left,buffer.Length));
                        if(n==0)throw new InvalidDataException("modsZipUnsafe");
                        output.Write(buffer,0,n);
                        left-=n;
                    }
                    if(input.ReadByte()!=-1)throw new InvalidDataException("modsZipUnsafe");
                }
            }
            foreach(string name in Plugins)ModLibrary.Validate(Path.Combine(dest,name));
            if(old==null)return;
            // Keep local settings. The previous revision also remains intact.
            foreach(var source in Directory.GetFiles(old))
            {
                if(!Regex.IsMatch(source,@"\.(ini|cfg)$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))continue;
                Files.PlainParents(source);
                string target=Path.Combine(dest,Path.GetFileName(source));
                Files.PlainParents(target);
                File.Copy(source,target,true);
            }
        }
    }
}
