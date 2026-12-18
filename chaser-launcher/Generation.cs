using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Chaser
{
    // Only copy named, verified runtime files from a user-selected SDK folder.
    // The launcher never runs an installer or scans the pack for plugins.
    internal sealed class Component
    {
        public readonly string Folder, Version, Url, Source;
        readonly string[][] files;

        public Component(string folder,string version,string url,string source,params string[][] pins)
        {
            Folder=folder;Version=version;Url=url;Source=source;files=pins;
        }
        public string Names => string.Join("\n",files.Select(f=>f[0]));
        static string Config => Files.Asset("OptiConfig").Replace("\r\n","\n");
        public bool Verified(string user)
        {
            try
            {
                string dir=Path.Combine(user,Folder);
                Files.PlainParents(dir);
                bool opti=Folder=="OptiScaler";
                if(Directory.GetFileSystemEntries(dir).Length!=files.Length+(opti?1:0))return false;
                foreach(var pin in files)
                {
                    string path=Path.Combine(dir,pin[0]);
                    Files.Plain(path);
                    if(Files.Hash(path)!=pin[1])return false;
                }
                if(opti)
                {
                    string path=Path.Combine(dir,"OptiScaler.ini");
                    Files.Plain(path);
                    if(Files.Hash(path)!=Files.Hash(Files.Utf8.GetBytes(Config)))return false;
                }
                return true;
            }
            catch(Exception){return false;}
        }
        public string Bundled(string root)
        {
            string path=Path.Combine(root,"Components",Folder);
            return Directory.Exists(path)?path:null;
        }
        public void Import(string user,string source)
        {
            Files.PlainParents(user);
            Files.PlainParents(source);
            string dest=Path.Combine(user,Folder);
            if(Directory.Exists(dest) || File.Exists(dest))throw new InvalidDataException("fgExisting");
            string stage=Path.Combine(user,".setup-"+Files.Id());
            string temp=Path.Combine(stage,Folder);
            try
            {
                Directory.CreateDirectory(temp);
                foreach(var pin in files)
                {
                    string from=Path.Combine(source,pin[0]);
                    if(!File.Exists(from))throw new InvalidDataException("fgWrongFiles");
                    Files.Plain(from);
                    if(Files.Hash(from)!=pin[1])throw new InvalidDataException("fgWrongFiles");
                    File.Copy(from,Path.Combine(temp,pin[0]));
                }
                if(Folder=="OptiScaler")Files.Write(Path.Combine(temp,"OptiScaler.ini"),Config);
                if(!Verified(stage))throw new InvalidDataException("fgWrongFiles");
                Directory.Move(temp,dest);
            }
            finally
            {
                if(Directory.Exists(temp))Directory.Delete(temp,true);
                if(Directory.Exists(stage))Directory.Delete(stage);
            }
        }
    }

    internal static class Generation
    {
        // Stable profile and numeric history IDs. 1.0.2 used "2x" for NVIDIA.
        public static readonly string[] Modes={"off","2x","fsr","xess","opti"};
        public static int Id(Bag b)=>Array.IndexOf(Modes,b.Get("Generation","off"));
        public static bool Requested(Bag b)=>Id(b)>0;
        static readonly Component Nvidia=new Component("Streamline","Streamline 2.14.16",
            "https://github.com/NVIDIA-RTX/Streamline/releases/tag/v2.14.16",@"bin\x64",
            new[]{"sl.interposer.dll","B1D7395AEBD7B9722841D64DCF7433680020B6A8E421F851C16D5BA0C2182EDF"},
            new[]{"sl.common.dll","38EEA3B4209AFC455636EA372B5933D65FCC13BECEC6C84D101DCFC4D8648F75"},
            new[]{"sl.dlss_g.dll","3ED9538DF724993BEA8A050195A6A78B9C8C8A566D5B05ADE477AAB3C390E90F"},
            new[]{"sl.reflex.dll","443577E869352436FF7EC8F4D9C90418D3E95368436CE219261E0F4F07A38122"},
            new[]{"sl.pcl.dll","5698C38E722318681F215C9FE68E45B9BEDD51378ACC699D8EEE26E961E57770"},
            new[]{"nvngx_dlssg.dll","8D59D49B36410DD6B62FEF2503A5871D347415BD85D943FA0848563A95DD50C7"});
        internal static readonly Component Amd=new Component("FSR","FidelityFX SDK 2.4.0",
            "https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/tree/7539ae8b6568ad29ed78a753404351daf3b5cca7/Kits/FidelityFX/signedbin",
            @"Kits\FidelityFX\signedbin",
            new[]{"amd_fidelityfx_loader_dx12.dll","E2191D3C0828BE45EB8AFFD4E3EC0378F2293ADC345B772A7170EDCF3B021ECB"},
            new[]{"amd_fidelityfx_upscaler_dx12.dll","AAD4FCCCCB29084A655F9A4F9F613BD22C8C03FB4A0F8840148CC6543B4CCACE"},
            new[]{"amd_fidelityfx_framegeneration_dx12.dll","E6843252F58B0341A0D80F6A20BC0D840643EE95BC48C22CAC08745344577BB6"});
        static readonly Component Intel=new Component("XeSS","XeSS SDK 3.0.2",
            "https://github.com/intel/xess/releases/tag/v3.0.2","bin",
            new[]{"libxess_fg.dll","EC5E0C65E075570C6EDE72618BB666D0BE0C2E10B2EA9762C0FE8CB8E375AB27"},
            new[]{"libxell.dll","D2030DCD694FDA8F2EC7E044B13E6DB8F0B56D4BA9113A5EFAD334E3F3DED8C7"});
        static readonly Component Opti=new Component("OptiScaler","OptiScaler 0.9.5",
            "https://github.com/optiscaler/OptiScaler/releases/tag/v0.9.5","OptiScaler.dll",
            new[]{"OptiScaler.dll","E2300905B2B7E6E14C8C4B02C0C555C4582FAFC92A2E36E117CE027B7E259D59"});
        public static IEnumerable<Component> Required(Bag b)
        {
            string mode=b.Get("Generation");
            if(b.Get("Upscaler")=="fsr" || mode=="fsr" || mode=="opti")yield return Amd;
            if(mode=="2x")yield return Nvidia;
            if(mode=="xess")yield return Intel;
            if(mode=="opti")yield return Opti;
        }

        public static bool OlderRtx(Gpu gpu)=>gpu!=null && gpu.Rtx &&
            Regex.IsMatch(gpu.Name,@"RTX\s+(20|30)\d\d\b",RegexOptions.IgnoreCase);
        public static string Reason(Gpu gpu,Bag b)
        {
            if(!Requested(b))return "fgDisabled";
            if(gpu==null || !gpu.Supported || gpu.Shader<0x66)return "noDevice";
            bool dlssOnly=b.Get("Generation")=="2x" || b.Get("Generation")=="opti";
            if(dlssOnly && !gpu.Rtx)return "fgRtx";
            if(Id(b)==1 && !Regex.IsMatch(gpu.Name,@"RTX\s+(40|50)\d\d\b",RegexOptions.IgnoreCase))return "fgNvidiaOnly";
            if(dlssOnly && b.Get("Upscaler")!="dlss")return "requiresDlss";
            if(b.Get("Upscaler")=="off" || (!gpu.Rtx && b.Get("Upscaler")!="fsr"))return "requiresUpscaler";
            if(!gpu.Rtx && b.Get("Reflex")!="off")return "noReflex";
            if(Experiments.NeedsNative(b))return "trialNative";
            if(b.Get("Cap")!="30")return "fgCap";
            if(b.On("Hdr"))return "fgHdr";
            if(b.On("Vsync"))return "fgSync";
            if(Id(b)==1 && b.Get("Reflex")=="off")return "fgReflex";
            return "";
        }
        public static Bag Compatible(Gpu gpu,Bag b)
        {
            var next=b.Copy();
            if(gpu.Rtx)
            {
                if(b.Get("Upscaler")=="off" || Id(b)==1 || Id(b)==4)next["Upscaler"]="dlss";
            }
            else
            {
                next["Upscaler"]="fsr";next["Reflex"]="off";
                if(next["Scale"]=="native")next["Scale"]="quality";
            }
            if(gpu.Dxr<11)next["Ray"]="off";
            next["Cap"]="30";next["Hdr"]="0";next["Vsync"]="0";
            if(next.Get("Adaptive")=="assist")next["Adaptive"]="off";
            if(Experiments.NeedsNative(next) || Experiments.GpuReason(gpu,next)!="")next["GpuTrial"]="off";
            if(Id(b)==1 && b.Get("Reflex")=="off")next["Reflex"]="on";
            return next;
        }
        public static bool Eligible(Gpu gpu,Bag b)=>Reason(gpu,b)=="";
        public static bool Ready(Gpu gpu,Bag b,string user)=>Eligible(gpu,b) && Required(b).All(c=>c.Verified(user));
    }
}
