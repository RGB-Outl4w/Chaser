using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Chaser
{
    internal static class Generation
    {
        // Only the six release DLLs pinned in scripts/get-runtimes.ps1.
        static readonly string[][] Pins = {
            new[]{"sl.interposer.dll","B1D7395AEBD7B9722841D64DCF7433680020B6A8E421F851C16D5BA0C2182EDF"},
            new[]{"sl.common.dll","38EEA3B4209AFC455636EA372B5933D65FCC13BECEC6C84D101DCFC4D8648F75"},
            new[]{"sl.dlss_g.dll","3ED9538DF724993BEA8A050195A6A78B9C8C8A566D5B05ADE477AAB3C390E90F"},
            new[]{"sl.reflex.dll","443577E869352436FF7EC8F4D9C90418D3E95368436CE219261E0F4F07A38122"},
            new[]{"sl.pcl.dll","5698C38E722318681F215C9FE68E45B9BEDD51378ACC699D8EEE26E961E57770"},
            new[]{"nvngx_dlssg.dll","8D59D49B36410DD6B62FEF2503A5871D347415BD85D943FA0848563A95DD50C7"},
        };
        public static bool Eligible(Gpu gpu,Bag b) =>
            gpu!=null && gpu.Rtx && Regex.IsMatch(gpu.Name,@"RTX\s+(40|50)\d\d\b",RegexOptions.IgnoreCase)
            && b.Get("Cap")=="30" && b.Get("Upscaler")=="dlss" && b.Get("Reflex")!="off"
            && !b.On("Hdr") && !b.On("Vsync");
        public static bool Ready(Gpu gpu,Bag b,string user)
        {
            if(!Eligible(gpu,b))return false;
            try
            {
                string dir=Path.Combine(user,"Streamline");
                Files.PlainParents(dir);
                if(Directory.GetFileSystemEntries(dir).Length!=Pins.Length)return false;
                foreach(var pin in Pins)
                {
                    string path=Path.Combine(dir,pin[0]);
                    Files.Plain(path);
                    if(Files.Hash(path)!=pin[1])return false;
                }
                return true;
            }
            catch(Exception){return false;}
        }
    }
}
