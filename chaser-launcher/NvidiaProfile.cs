using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Chaser
{
    // Read-only NVAPI DRS probe. Writes use the existing, manifest-checked host command.
    internal static class NvidiaProfile
    {
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("nvapi64.dll",EntryPoint="nvapi_QueryInterface",ExactSpelling=true)]
        static extern IntPtr Query(uint id);
        delegate int Init();
        delegate int Create(out IntPtr s);
        delegate int SessionCall(IntPtr s);
        delegate int Find(IntPtr s,[MarshalAs(UnmanagedType.LPWStr)]string name,out IntPtr profile,[In,Out]uint[] app);
        delegate int Lookup(IntPtr s,[MarshalAs(UnmanagedType.LPWStr)]string name,out IntPtr profile);
        delegate int Info(IntPtr s,IntPtr profile,[In,Out]uint[] info);
        delegate int Read(IntPtr s,IntPtr profile,uint id,[In,Out]uint[] value);
        static T Api<T>(uint id) where T:Delegate => Marshal.GetDelegateForFunctionPointer<T>(Query(id));
        static readonly Lazy<bool> Loaded=new Lazy<bool>(()=>Api<Init>(0x0150E828)()==0);
        // Match the native writer before offering a change. The new named
        // profile must be empty. An assigned profile must have one app.
        internal static bool CanConfigure(bool assigned,uint applications)=>applications==(assigned?1u:0u);
        public static string State()
        {
            try
            {
                if(!Loaded.Value || Api<Create>(0x0694D52E)(out var s)!=0)return "nvUnknown";
                try
                {
                    if(Api<SessionCall>(0x375DBD6B)(s)!=0)return "nvUnknown";
                    // Version 1 layouts and constants match larp-gpu/src/nvprofile.rs.
                    var app=new uint[3074];app[0]=65536+12296;
                    int found=Api<Find>(0xEEE566B2)(s,Package.Host,out var p,app);
                    if(found==-166)
                    {
                        int shared=Api<Lookup>(0x7E4A9A0B)(s,"Chaser (ChaserHost.exe)",out p);
                        if(shared==-163)return "nvMissing";
                        if(shared!=0)return "nvUnknown";
                    }
                    else if(found!=0)return "nvUnknown";
                    var v=new uint[3080];v[0]=65536+12320;
                    int result=Api<Read>(0x73BF8338)(s,p,0x001ABC0F,v);
                    if(result!=-160 && (result!=0 || v[1026]!=0))return "nvUnknown";
                    if(found==0 && result==0 && (v[2055]&0x40000000)!=0)return "nvActive";
                    var info=new uint[1029];info[0]=65536+4116;
                    if(Api<Info>(0x61CD6FD6)(s,p,info)!=0 || !CanConfigure(found==0,info[1027]))return "nvUnknown";
                    return "nvMissing";
                }
                finally{Api<SessionCall>(0xDAD9CFF8)(s);}
            }
            catch(Exception){return "nvUnknown";}
        }
        static int Run(bool elevate)
        {
            Package.Runtime();
            var info=new ProcessStartInfo(Package.Host,"nvprofile"){
                WorkingDirectory=Package.Engine,UseShellExecute=true,WindowStyle=ProcessWindowStyle.Hidden};
            if(elevate)info.Verb="runas";
            using(var child=Process.Start(info)){child.WaitForExit();return child.ExitCode;}
        }
        internal static string Apply(Func<string> probe,Func<bool,int> run)
        {
            var state=probe();
            if(state!="nvMissing")return state;
            int code=run(false);
            if(code==2 && probe()=="nvMissing")run(true);
            return probe();
        }
        public static string Apply()=>Apply(State,Run);

        // A driver update can remove a previously verified setting. A past
        // refusal is different and must not prompt again on every startup.
        internal static bool ShouldOffer(Bag global,string state,Func<int> previous)
        {
            if(state!="nvMissing")return false;
            if(!global.On("NvidiaOffered"))return true;
            return global.ContainsKey("NvLastActive") ? global.On("NvLastActive") : previous()==1;
        }
    }

    internal sealed partial class Shell
    {
        string nvState="nvUnknown";
        void SaveNvChoice()
        {
            try{store.SaveGlobal();}
            catch(Exception e) when(e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
            {
                statusOverride=T("nvPreferenceError");
            }
        }
        int PreviousHeap()
        {
            try{return Session.Recent(store.Metrics).Select(r=>r.Number("NvHeap")).FirstOrDefault(n=>n==1 || n==2);}
            catch(Exception e) when(e is IOException || e is UnauthorizedAccessException || e is InvalidDataException){return 0;}
        }
        async Task CheckProfileOffer()
        {
            if(nvState=="nvActive" && !store.Global.On("NvLastActive"))
            {
                store.Global["NvLastActive"]="1";
                SaveNvChoice();
            }
            if(failure=="" && NvidiaProfile.ShouldOffer(store.Global,nvState,PreviousHeap))
                await OfferProfile();
        }
        async Task OfferProfile()
        {
            if(busy || scanning || Gpu?.Vendor!=0x10de || nvState!="nvMissing" || !NoOtherGame())return;
            bool consent=Confirm(T("nvTitle"),T("nvConsent"),T("nvApply"));
            store.Global["NvidiaOffered"]="1";
            store.Global["NvLastActive"]="0";
            SaveNvChoice();
            if(!consent)return;
            busy=true;Status();
            try{nvState=await Task.Run(()=>NvidiaProfile.Apply());}
            catch(Exception){nvState=NvidiaProfile.State();}
            finally{busy=false;Render(true);}
            if(nvState=="nvActive"){store.Global["NvLastActive"]="1";SaveNvChoice();}
            Tell(T("nvTitle"),T(nvState=="nvActive"?"nvActive":"nvFailed"));
        }
    }
}
