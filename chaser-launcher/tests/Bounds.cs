using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Chaser
{
    internal static partial class Checks
    {
        static void Maximized()
        {
            var window=new Shell(Fresh(Path.Combine(Output,"window-"+Files.Id())),new Locale("en"));
            try {window.VerifyBounds();}
            finally {window.Close();}
        }
    }

    internal sealed partial class Shell
    {
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window,int attribute,out int value,int size);
        internal void VerifyBounds()
        {
            loaded=true;
            ShowInTaskbar=false;
            ShowActivated=false;
            Opacity=0;
            Show();Pump();
            var hwnd=new WindowInteropHelper(this).Handle;
            Checks.Check(FrameColour(false)==0x20120d && FrameColour(true)==-1,"colour order and Windows contrast fallback");
            int reset=-1;
            if(!SystemParameters.HighContrast && DwmSetWindowAttribute(hwnd,34,ref reset,sizeof(int))==0 &&
                DwmGetWindowAttribute(hwnd,34,out int clear,sizeof(int))==0 && clear==reset)
            {
                bool consumed=false;
                WindowBounds(hwnd,0x1a,IntPtr.Zero,IntPtr.Zero,ref consumed);
                Pump();
                Checks.Check(!consumed && DwmGetWindowAttribute(hwnd,34,out int colour,sizeof(int))==0 &&
                    colour==FrameColour(false),"DWM border restored after a settings notification");
            }
            var screen=System.Windows.Forms.Screen.FromHandle(hwnd);
            var target=screen.WorkingArea;
            if(!GetWindowRect(hwnd,out Edges initial))throw new InvalidOperationException();
            WindowState=WindowState.Maximized;Pump();
            if(!GetWindowRect(hwnd,out Edges actual))throw new InvalidOperationException();
            Console.WriteLine("Maximized {0} {1} {2} {3} work {4} {5} {6} {7}",
                actual.Left,actual.Top,actual.Right,actual.Bottom,target.Left,target.Top,target.Right,target.Bottom);
            int margin=screen.WorkingArea==screen.Bounds?1:0;
            Checks.Check(Math.Abs(actual.Left-target.Left)<=margin && Math.Abs(actual.Top-target.Top)<=margin &&
                Math.Abs(actual.Right-target.Right)<=margin && Math.Abs(actual.Bottom-target.Bottom)<=margin,
                "maximized bounds match the monitor work area");
            // Simulate an oversized display change on our hidden window. Do
            // not change the user's resolution, DPI or taskbar preferences.
            SetWindowPos(hwnd,IntPtr.Zero,actual.Left,actual.Top,actual.Width+100,actual.Height+100,0x214);
            bool handled=false;
            foreach(int msg in new[]{0x1a,0x7e,0x2e0})
                WindowBounds(hwnd,msg,IntPtr.Zero,IntPtr.Zero,ref handled);
            Pump();
            Checks.Check(!handled && GetWindowRect(hwnd,out Edges refit) && actual.Equals(refit),
                "size clamps and deferred display/work-area refits preserve the work area");
            var other=new Edges{Left=-2560,Top=-500,Right=0,Bottom=940};
            var inset=WithoutHiddenBar(other,other,1|8);
            Checks.Check(inset.Left==-2559 && inset.Top==-500 && inset.Right==0 && inset.Bottom==939,
                "reserve the correct edges on a negative-coordinate monitor");
            var workspace=other;workspace.Top+=32;
            Checks.Check(WithoutHiddenBar(other,workspace,15).Equals(workspace),"keep nonempty taskbar margins");
            WindowState=WindowState.Normal;Pump();
            Checks.Check(GetWindowRect(hwnd,out Edges restored) && restored.Equals(initial) && WindowStyle==WindowStyle.None,"returns to captionless restored state");
        }
    }
}
