using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using static Chaser.Design;

namespace Chaser
{
    internal static class Pad
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct State
        {
            public uint Packet;
            public ushort Buttons;
            public byte LT,RT;
            public short LX,LY,RX,RY;
            public int Navigation
            {
                get
                {
                    int bits=Buttons;
                    if(LY>19500)bits|=1;
                    if(LY< -19500)bits|=2;
                    if(LX< -19500)bits|=4;
                    if(LX>19500)bits|=8;
                    return bits;
                }
            }
        }
        [DllImport("xinput1_4.dll")] static extern uint XInputGetState(int index,out State state);
        static int slot=-1;
        static readonly Stopwatch timer=Stopwatch.StartNew();
        static long next;
        public static bool Read(out State state)
        {
            state=default;
            try
            {
                if(slot>=0 && XInputGetState(slot,out state)==0)return true;
                slot=-1;
                if(timer.ElapsedMilliseconds<next)return false;
                next=timer.ElapsedMilliseconds+2500;
                for(int i=0;i<4;i++)
                    if(XInputGetState(i,out state)==0){slot=i;return true;}
            }
            catch(DllNotFoundException){next=long.MaxValue;}
            return false;
        }
    }

    internal sealed partial class Shell
    {
        Window dialog;
        int previous;
        // WPF focuses a ComboBoxItem while its popup is open. Let Escape
        // close the picker before interpreting it as page or dialog navigation.
        static ComboBox FocusedPicker(IInputElement focus) => focus is ComboBoxItem item?
            ItemsControl.ItemsControlFromItemContainer(item) as ComboBox:focus as ComboBox;

        void Shortcuts(object sender,KeyEventArgs e)
        {
            if(modal || busy || scanning)return;
            if(Keyboard.Modifiers==ModifierKeys.Control)
            {
                if(e.Key==Key.S){Save();e.Handled=true;}
                if(e.Key==Key.Z){Revert();e.Handled=true;}
                if(e.Key==Key.Enter){_ = Launch();e.Handled=true;}
                if(e.Key==Key.Tab){Cycle(1);e.Handled=true;}
                if(e.Key>=Key.D1 && e.Key<=Key.D5){Navigate(pages[(int)e.Key-(int)Key.D1]);e.Handled=true;}
            }
            if(e.Key==Key.Escape && page!="Presets" && FocusedPicker(Keyboard.FocusedElement)?.IsDropDownOpen!=true)
            { Navigate("Presets");e.Handled=true; }
        }
        void Cycle(int step)
        {
            string target=pages[(Array.IndexOf(pages,page)+step+pages.Length)%pages.Length];
            Navigate(target);nav[target].Focus();
        }
        void PollPad()
        {
            var owner=dialog ?? (Window)this;
            if(!owner.IsActive || (busy && !modal) || (scanning && !modal)){previous=0;return;}
            bool online=Pad.Read(out var pad);
            if(padStatus!=null && page=="Controls" && padStatus.IsVisible)
                padStatus.Text=online?$"XInput  ·  L  {pad.LX/32768.0:0.00}  {pad.LY/32768.0:0.00}    R  {pad.RX/32768.0:0.00}  {pad.RY/32768.0:0.00}    LT {pad.LT}    RT {pad.RT}    0x{pad.Buttons:X4}":T("noPad");
            int active=online?pad.Navigation:0;
            int pressed=active & ~previous;
            previous=active;
            if(pressed!=0)PadAction(pressed);
        }
        internal void PadAction(int pressed) => DispatchPad(pressed,Keyboard.FocusedElement as UIElement);
        void DispatchPad(int pressed,UIElement focus)
        {
            if(focus is ComboBoxItem item)focus=ItemsControl.ItemsControlFromItemContainer(item) as UIElement;
            if(focus is ComboBox cb && cb.IsDropDownOpen)
            {
                if((pressed & 0x2000)!=0 && cb.Tag is int original)cb.SelectedIndex=original;
                if((pressed & 0x3000)!=0)cb.IsDropDownOpen=false;
                else if((pressed&15)!=0)
                    cb.SelectedIndex=Math.Max(0,Math.Min(cb.Items.Count-1,cb.SelectedIndex+((pressed&5)!=0?-1:1)));
                return;
            }
            if((pressed & 0x2000)!=0)
            {
                if(dialog!=null)dialog.DialogResult=false;
                else {Navigate("Presets");play.Focus();}
                return;
            }
            if(!modal)
            {
                if((pressed&0x100)!=0){Cycle(-1);return;}
                if((pressed&0x200)!=0){Cycle(1);return;}
                if((pressed&0x10)!=0){_ = Launch();return;}
            }
            if(focus==null || !focus.IsVisible)
            {
                if(modal)dialog?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                else nav[page].Focus();
                return;
            }
            if((pressed&0x1000)!=0)
            {
                if(focus is Button b && b.IsEnabled)b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else if(focus is ComboBox box)box.IsDropDownOpen=true;
                return;
            }
            if((pressed&15)==0)return;
            var direction=(pressed&1)!=0?FocusNavigationDirection.Up:(pressed&2)!=0?FocusNavigationDirection.Down:
                (pressed&4)!=0?FocusNavigationDirection.Left:FocusNavigationDirection.Right;
            if(!focus.MoveFocus(new TraversalRequest(direction)))
                focus.MoveFocus(new TraversalRequest((pressed&5)!=0?FocusNavigationDirection.Previous:FocusNavigationDirection.Next));
        }
        static Border DialogContent(string heading,string message,FrameworkElement child,bool combinedScroll,
            StackPanel actions,double maxHeight)
        {
            var title=Text(heading,22,Ink,true,true);
            title.FontFamily=DisplayFace;
            var header=Cols(35,-1);
            header.Place(Icon("Info",22,Amber));
            header.Place(title,1);
            // Reserve room for the title and confirmation buttons first. A
            // long localized message or mapping editor scrolls between them.
            var body=Rows(0,-1,0);
            body.Place(V(header,Divider().Gap(0,16,0,15)));
            var content=V(Text(message,15,Ink,false,true).Gap(0,0,10));
            if(combinedScroll && child!=null)content.Children.Add(child.Gap(0,13,12));
            var words=Scroll(content);
            if(!combinedScroll)words.MaxHeight=child==null?340:195;
            if(!combinedScroll && child!=null)
                body.Place(Scroll(V(words,child.Gap(0,16))),0,1);
            else body.Place(words,0,1);
            body.Place(V(Divider().Gap(0,15),actions.Gap(0,16)),0,2);
            var panel=Box(body,Field,22,0,"#53607C");
            panel.MaxHeight=maxHeight;
            return panel;
        }
        bool Dialog(string heading,string message,string yes,FrameworkElement child=null,bool cancel=true,bool combinedScroll=false)
        {
#if TESTS
            if (testRoute) { Console.WriteLine("Prompt: "+heading+"  "+message);return false; }
#endif
            if(modal)return false;
            var w=new Window {Owner=this,WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize,
                ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner,Title=heading,Icon=juice,
                Width=Math.Min(555,SystemParameters.WorkArea.Width-30),SizeToContent=SizeToContent.Height,
                MaxHeight=Math.Min(660,SystemParameters.WorkArea.Height-35),Background=Paint(Surface),Foreground=Paint(Ink),
                FontFamily=FontFamily,FontSize=15,UseLayoutRounding=true};
            var actions=H();
            actions.HorizontalAlignment=HorizontalAlignment.Right;
            Button no=null;
            if(cancel)
            {
                no=Act(T("cancel"),()=>w.DialogResult=false);no.IsCancel=true;actions.Children.Add(no.Gap(0,0,9));
            }
            var ok=Act(yes,()=>w.DialogResult=true,true);
            ok.MinWidth=108;ok.IsDefault=child is TextBox || !cancel;
            actions.Children.Add(ok);
            w.Content=DialogContent(heading,message,child,combinedScroll,actions,w.MaxHeight);
            w.Loaded+=(s,e)=>{ if(child is TextBox box){box.Focus();box.SelectAll();}
                else if(child is ComboBox cb)cb.Focus();else (no??ok).Focus(); };
            w.PreviewKeyDown+=(s,e)=>{if(e.Key==Key.Escape && FocusedPicker(Keyboard.FocusedElement)?.IsDropDownOpen!=true){w.DialogResult=false;e.Handled=true;}};
            modal=true;dialog=w;
            try{return w.ShowDialog()==true;}
            finally {modal=false;dialog=null;}
        }
        bool Confirm(string heading,string body,string yes)
        {
#if TESTS
            if(testRoute && Generation.Dlss(store.Saved) &&
                (heading==T("customHardware") || body==T("fgWarning")))return true;
#endif
            return Dialog(heading,body,yes);
        }
        void Tell(string heading,string body)=>Dialog(heading,body,T("ok"),null,false);
        string Ask(string heading,string body,string value)
        {
            var field=new TextBox {Text=value,MaxLength=45};
            if(!Dialog(heading,body,T("ok"),field))return null;
            if(!Files.ValidName(field.Text))throw new System.IO.InvalidDataException("badName");
            return field.Text.Trim();
        }
    }
}
