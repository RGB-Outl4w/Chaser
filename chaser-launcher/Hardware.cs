using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Forms = System.Windows.Forms;

namespace Chaser
{
    internal sealed class Gpu
    {
        public string Id, Key, Name, Driver;
        public int Vendor, Device, Uma, Dxr, Shader;
        public long Vram, Budget;
        public bool Default, Supported;
        public bool? MeshShaders;
        public bool Rtx => Vendor==0x10de && Name.IndexOf("RTX",StringComparison.OrdinalIgnoreCase)>=0;
        public override string ToString() => Name;
    }

    internal sealed class Hardware
    {
        public readonly List<Gpu> Adapters = new List<Gpu>();
        public readonly Dictionary<string,string> Outputs = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Hdr = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string Cpu, Display;
        public int Width, Height, Hertz;
        public bool CurrentMode;
        public bool TestDisplay=>CurrentMode && Width==3840 && Height==2160;
        public bool Avx2, SingleModule;
        public long TotalRam, AvailableRam, Commit;
        public Gpu Render(string choice) => choice=="auto" ? Adapters.FirstOrDefault(g=>g.Default) : Adapters.FirstOrDefault(g=>g.Key==choice);
        // Offer a D3D12 render choice on hybrid systems. Preserve Windows
        // display ownership and user-selected adapters, including explicit UMA.
        public Gpu DedicatedChoice(string choice,Bag profile)
        {
            if(choice!="auto" || Render(choice)?.Uma!=1)return null;
            return Adapters.Where(g=>g.Uma==0 && !g.Default && g.Vram>0 && Problem(g,profile)=="" &&
                Generation.SetupReason(g,profile)=="").OrderByDescending(g=>g.Budget).ThenByDescending(g=>g.Vram).FirstOrDefault();
        }
        public Gpu Owner(string display) => Outputs.TryGetValue(display,out string id) ? Adapters.FirstOrDefault(g=>g.Id==id) : null;
        [StructLayout(LayoutKind.Sequential)]
        struct Perf
        {
            public uint Size;
            public UIntPtr Committed, Limit, Peak, Physical, Free, Cache, Kernel, Paged, Nonpaged, Page;
            public uint Handles, Processes, Threads;
        }
        [DllImport("psapi.dll")] static extern bool GetPerformanceInfo(ref Perf p,uint n);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool EnumDisplaySettings(string name,int current,IntPtr mode);
        public void Memory()
        {
            var p = new Perf { Size=(uint)Marshal.SizeOf(typeof(Perf)) };
            if (!GetPerformanceInfo(ref p,p.Size)) { TotalRam=AvailableRam=Commit=-1; return; }
            long page=(long)p.Page.ToUInt64();
            TotalRam=(long)p.Physical.ToUInt64()*page;
            AvailableRam=(long)p.Free.ToUInt64()*page;
            Commit=Math.Max(0,((long)p.Limit.ToUInt64()-(long)p.Committed.ToUInt64())*page);
        }
        public void Screen(string display)
        {
            var monitor=Forms.Screen.AllScreens.FirstOrDefault(m=>m.DeviceName==display) ?? Forms.Screen.PrimaryScreen;
            Display=monitor.DeviceName;
            CurrentMode=false;
            Width=monitor.Bounds.Width; Height=monitor.Bounds.Height; Hertz=0;
            // DEVMODEW, dmSize and dmDisplayFrequency.
            var mode=Marshal.AllocHGlobal(220);
            try
            {
                Marshal.Copy(new byte[220],0,mode,220);
                Marshal.WriteInt16(mode,68,220);
                if (EnumDisplaySettings(Display,-1,mode))
                {
                    // Query physical desktop pixels. A listed but inactive
                    // DSR/VSR mode is insufficient. Never change the driver.
                    Width=Marshal.ReadInt32(mode,172);Height=Marshal.ReadInt32(mode,176);
                    Hertz=Marshal.ReadInt32(mode,184);
                    CurrentMode=string.IsNullOrEmpty(display) || display=="primary" || display==Display;
                }
            }
            finally { Marshal.FreeHGlobal(mode); }
        }
        public void Parse(string line)
        {
            var v=line.Split('|');
            if (v.Length==3 && v[0]=="hardware" && v[1]=="1") Avx2=v[2]=="1";
            if (v.Length==12 && v[0]=="gpu" && ulong.TryParse(v[1],out _))
            {
                string key=v[2]+"-"+v[3];
                var gpu=new Gpu {
                    Id=v[1],Key=key+"-"+Adapters.Count(a=>a.Key.StartsWith(key+"-",StringComparison.Ordinal)),
                    Vendor=int.Parse(v[2]),Device=int.Parse(v[3]),Vram=long.Parse(v[4]),Budget=long.Parse(v[5]),
                    Uma=int.Parse(v[6]),Supported=v[7]=="1",Dxr=int.Parse(v[8]),Shader=int.Parse(v[9]),
                    Default=v[10]=="1",Name=v[11],Driver="—"
                };
                Adapters.Add(gpu);
            }
            if (v.Length==3 && v[0]=="mesh" && (v[2]=="0" || v[2]=="1"))
            {
                var gpu=Adapters.FirstOrDefault(g=>g.Id==v[1]);
                if(gpu!=null)gpu.MeshShaders=v[2]=="1";
            }
            if (v.Length==4 && v[0]=="output")
            {
                Outputs[v[2]]=v[1];
                if (v[3]=="1") Hdr.Add(v[2]);
            }
        }
        public static Hardware Discover(string display)
        {
            var h=new Hardware();
            h.Memory(); h.Screen(display);
            h.Cpu=(Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0","ProcessorNameString","—") as string ?? "—").Trim();
            using (var proc = new Process { StartInfo=Runtime.ProcessInfo("chaser-hardware") })
            {
                proc.OutputDataReceived+=(s,e)=>{ if(e.Data!=null) try { h.Parse(e.Data); } catch (FormatException) {} catch (OverflowException) {} };
                proc.ErrorDataReceived+=(s,e)=>{};
                proc.Start(); proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
                Runtime.WaitProbe(proc,30000);
                if (proc.ExitCode!=0 || h.Adapters.Count==0) throw new InvalidDataException("noDevice");
            }
            try
            {
                using(var query=new ManagementObjectSearcher("SELECT Capacity FROM Win32_PhysicalMemory"))
                using(var modules=query.Get())h.SingleModule=modules.Count==1;
            }
            catch(Exception) { /* Unknown layout. */ }
            try
            {
                using (var searcher=new ManagementObjectSearcher("SELECT PNPDeviceID, DriverVersion FROM Win32_VideoController"))
                {
                    searcher.Options.Timeout=TimeSpan.FromSeconds(4);
                    foreach (ManagementObject item in searcher.Get())
                    using (item)
                    {
                        var id=item["PNPDeviceID"] as string ?? "";
                        foreach(var g in h.Adapters.Where(g=>id.IndexOf($"VEN_{g.Vendor:X4}&DEV_{g.Device:X4}",StringComparison.OrdinalIgnoreCase)>=0))
                        {
                            string version=item["DriverVersion"] as string ?? "—";
                            string digits=version.Replace(".","");
                            if (g.Vendor==0x10de && digits.Length>=5 && digits.All(char.IsDigit))
                                version=digits.Substring(digits.Length-5).Insert(3,".");
                            g.Driver=version;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is ManagementException || ex is COMException || ex is UnauthorizedAccessException) {}
            return h;
        }
        // Preview a usable native path on adapters the NVIDIA presets do not
        // fit. Never turn on a third-party runtime or change a saved profile.
        public static Bag ForAdapter(Gpu gpu,Bag profile)
        {
            var next=profile.Copy();
            if(gpu.Dxr<11)next["Ray"]="off";
            if(Experiments.GpuReason(gpu,next)!="")next["GpuTrial"]="off";
            if(gpu.Vendor!=0x10de){next["DriverCache"]="off";next["Background"]="0";}
            if(!gpu.Rtx)next["Warp"]="0";
            if(!gpu.Rtx || gpu.Dxr<11){next["Reconstruct"]="0";next["RawReflections"]="0";}
            if(Generation.NvidiaMulti(next.Get("Generation")) && !Generation.Multi(gpu))next["Generation"]="off";
            if(Generation.IntelMulti(next.Get("Generation")) && !Generation.Arc(gpu))next["Generation"]="off";
            if(!gpu.Rtx)
            {
                next["Reflex"]="off";
                if(next["Upscaler"]=="dlss")next["Upscaler"]="off";
                if(next["Upscaler"]=="off" || Generation.Dlss(next) || next["Generation"]=="opti")
                    next["Generation"]="off";
            }
            return next;
        }
        public string Problem(Gpu g, Bag b)
        {
            if (!Avx2) return "cpuMissing";
            if (g==null || !g.Supported || g.Shader<0x66) return "noDevice";
            if (!g.Rtx && b.Get("Upscaler")=="dlss") return "noDlss";
            if (!g.Rtx && b.Get("Reflex")!="off") return "noReflex";
            if (b.Get("Ray")=="hardware" && g.Dxr<11) return "noRt";
            if (b.On("Hdr") && !Hdr.Contains(Display)) return "noHdr";
            if(PortWatch.Active(b) && !TestDisplay)return "pwDisplay";
            if (b.Number("Card")>0 && (g.Uma!=0 || g.Vram<b.Number("Card")*Space.MiB)) return "cardLimit";
            string experiment=Experiments.Reason(g,b);
            if (experiment!="") return experiment;
            if (AvailableRam<0 || Commit<0) return "unknownRam";
            if (AvailableRam<5100*Space.MiB || Commit<9200*Space.MiB) return "lowRam";
            return "";
        }

        // Problem handles hard failures first. Only the PortWatch benchmark
        // shares Play's optional headroom prompts. Never alter the picture.
        internal bool ConfirmMemory(Gpu gpu,Bag profile,bool benchmark,Func<string,bool> confirm)
        {
            if(benchmark && !PortWatch.Active(profile))return true;
            if((AvailableRam<18500*Space.MiB || Commit<29*Space.GiB) && !confirm("lowRam"))return false;
            long budget=BudgetMiB(gpu,profile);
            return budget<=0 || Estimate(gpu,profile)<=budget || confirm("fit");
        }

        // Calibrated to six 1080p road samples (6,243–6,345 MiB). Only the
        // anchor is measured. Scale the output and internal surface estimate
        // independently. Never present shared memory as dedicated headroom.
        public static int Estimate(Gpu gpu, Bag b)
        {
            if (gpu==null || !gpu.Rtx || gpu.Uma!=0 || gpu.Budget<=0 || b.Get("Upscaler")!="dlss") return -1;
            var dims=b.Get("Output").Split('x');
            double pixels=int.Parse(dims[0])*int.Parse(dims[1])/(1920.0*1080);
            double ratio=double.Parse(Profiles.Ratio(b.Get("Scale")), CultureInfo.InvariantCulture);
            return (int)Math.Ceiling(6345+450*(pixels-1)+800*(pixels*ratio*ratio*2.25-1)
                - 220*b.Number("Texture") - (b.Get("Ray")=="off"?200:0));
        }
        public static long BudgetMiB(Gpu g,Bag b) => g==null || g.Uma!=0 || g.Budget==0 ? -1 :
            Math.Min(g.Budget/Space.MiB,b.Number("Card",int.MaxValue));
    }
}
