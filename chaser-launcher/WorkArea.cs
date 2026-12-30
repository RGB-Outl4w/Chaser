using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Chaser
{
    internal sealed partial class Shell
    {
        // A WPF window with WindowStyle.None can cover the taskbar even
        // with WindowChrome. The monitor APIs below all use screen pixels.
        [StructLayout(LayoutKind.Sequential)]
        struct Edges
        {
            public int Left,Top,Right,Bottom;
            public int Width=>Right-Left;
            public int Height=>Bottom-Top;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct MonitorInfo { public int Size; public Edges Monitor,Work; public int Flags; }
        [StructLayout(LayoutKind.Sequential)]
        struct Position { public IntPtr Window,After; public int X,Y,Width,Height; public uint Flags; }
        [StructLayout(LayoutKind.Sequential)]
        struct AppBar { public int Size; public IntPtr Window; public int Message,Edge; public Edges Rect; public IntPtr Param; }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window,int flags);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromRect(ref Edges bounds,int flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfoW(IntPtr monitor,ref MonitorInfo info);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window,out Edges rect);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr window);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags);
        [DllImport("shell32.dll")] static extern UIntPtr SHAppBarMessage(uint message,ref AppBar bar);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window,int attribute,ref int value,int size);

        static Edges WithoutHiddenBar(Edges monitor,Edges work,int edges)
        {
            if(work.Equals(monitor))
            {
                if((edges&1)!=0 && work.Width>1)work.Left++;
                if((edges&2)!=0 && work.Height>1)work.Top++;
                if((edges&4)!=0 && work.Width>1)work.Right--;
                if((edges&8)!=0 && work.Height>1)work.Bottom--;
            }
            return work;
        }
        static bool MonitorWork(IntPtr monitor,out Edges work)
        {
            work=new Edges();
            var info=new MonitorInfo{Size=Marshal.SizeOf(typeof(MonitorInfo))};
            if(monitor==IntPtr.Zero || !GetMonitorInfoW(monitor,ref info))return false;
            int edges=0;
            if(info.Work.Equals(info.Monitor))
            {
                const uint getAutoHideBarEx=11;
                for(int edge=0;edge<4;edge++)
                {
                    var bar=new AppBar{Size=Marshal.SizeOf(typeof(AppBar)),Edge=edge,Rect=info.Monitor};
                    if(SHAppBarMessage(getAutoHideBarEx,ref bar)!=UIntPtr.Zero)edges|=1<<edge;
                }
            }
            work=WithoutHiddenBar(info.Monitor,info.Work,edges);
            return work.Width>0 && work.Height>0;
        }
        // DWMWA_BORDER_COLOR and CAPTION_COLOR use a BGR COLORREF.
        // Leave contrast themes to Windows. Unsupported attributes return
        // an HRESULT and the WPF frame remains usable on Windows 10.
        static int FrameColour(bool highContrast)
        {
            if(highContrast)return -1;
            var colour=(System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(Design.Bg);
            return colour.R | (colour.G<<8) | (colour.B<<16);
        }
        static void PaintFrame(IntPtr hwnd)
        {
            bool contrast=SystemParameters.HighContrast;
            int dark=contrast?0:1,round=2,colour=FrameColour(contrast);
            DwmSetWindowAttribute(hwnd,20,ref dark,sizeof(int));
            DwmSetWindowAttribute(hwnd,33,ref round,sizeof(int));
            DwmSetWindowAttribute(hwnd,34,ref colour,sizeof(int));
            DwmSetWindowAttribute(hwnd,35,ref colour,sizeof(int));
        }
        bool repaintQueued;
        void RestoreFrame()
        {
            if(repaintQueued)return;
            repaintQueued=true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>{
                var hwnd=new WindowInteropHelper(this).Handle;
                if(hwnd!=IntPtr.Zero)PaintFrame(hwnd);
                repaintQueued=false;
            }));
        }
        bool refitQueued;
        void QueueRefit()
        {
            if(refitQueued)return;
            refitQueued=true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>{
                refitQueued=false;
                var hwnd=new WindowInteropHelper(this).Handle;
                if(hwnd==IntPtr.Zero || !IsZoomed(hwnd) || IsIconic(hwnd))return;
                if(MonitorWork(MonitorFromWindow(hwnd,2),out var work) &&
                    GetWindowRect(hwnd,out Edges now) && !now.Equals(work))
                    SetWindowPos(hwnd,IntPtr.Zero,work.Left,work.Top,work.Width,work.Height,0x214); // no Z order change or activation
            }));
        }
        IntPtr WindowBounds(IntPtr hwnd,int message,IntPtr w,IntPtr l,ref bool handled)
        {
            const int positionChanging=0x46,settingsChanged=0x1a,displayChanged=0x7e,dpiChanged=0x2e0;
            const int themeChanged=0x31a,compositionChanged=0x31e;
            if(message==settingsChanged || message==themeChanged || message==compositionChanged)RestoreFrame();
            if(message!=positionChanging && message!=displayChanged && message!=settingsChanged && message!=dpiChanged)
                return IntPtr.Zero;
            if(!IsZoomed(hwnd) || IsIconic(hwnd))return IntPtr.Zero;
            if(message!=positionChanging){QueueRefit();return IntPtr.Zero;}
            if(l==IntPtr.Zero)return IntPtr.Zero;
            var p=(Position)Marshal.PtrToStructure(l,typeof(Position));
            const uint noSize=1,noMove=2;
            if((p.Flags&3)==3 || !GetWindowRect(hwnd,out Edges now))return IntPtr.Zero;
            int left=(p.Flags&noMove)!=0?now.Left:p.X,top=(p.Flags&noMove)!=0?now.Top:p.Y;
            int width=(p.Flags&noSize)!=0?now.Width:p.Width,height=(p.Flags&noSize)!=0?now.Height:p.Height;
            if(width<=0 || height<=0)return IntPtr.Zero;
            var next=new Edges{Left=left,Top=top,Right=left+width,Bottom=top+height};
            if(!MonitorWork(MonitorFromRect(ref next,2),out var work))return IntPtr.Zero;
            if(next.Left!=work.Left || next.Top!=work.Top)
            {
                p.X=work.Left;p.Y=work.Top;p.Flags&=~noMove;
            }
            if(next.Width!=work.Width || next.Height!=work.Height)
            {
                p.Width=work.Width;p.Height=work.Height;p.Flags&=~noSize;
            }
            Marshal.StructureToPtr(p,l,false);
            return IntPtr.Zero;
        }
        void FitCaptionlessWindow()
        {
            var hwnd=new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd).AddHook(WindowBounds);
            PaintFrame(hwnd);
        }
    }
}
