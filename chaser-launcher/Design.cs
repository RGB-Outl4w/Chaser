using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Chaser
{
    internal static class Design
    {
        public const string Transparent="#00000000";
        public static readonly FontFamily Typeface=new FontFamily("Segoe UI Variable Text, Segoe UI");
        public static readonly FontFamily DisplayFace=new FontFamily("Segoe UI Variable Display, Segoe UI");
        public const string Ink="#FFF1D6", Muted="#B6C0D4", Amber="#FFAB3D", Bg="#0D1220", Edge="#343E55",
            Surface="#1B2032", Field="#101625", Green="#78DE91", Red="#FF968A", Quiet="#909DB8";
        static readonly Dictionary<string,Brush> BrushesByName=new Dictionary<string,Brush>();
        public static Brush Paint(string hex)
        {
            if(!BrushesByName.TryGetValue(hex,out var brush))
            {
                brush=(Brush)new BrushConverter().ConvertFromString(hex);
                brush.Freeze(); BrushesByName[hex]=brush;
            }
            return brush;
        }
        public static ResourceDictionary Theme() => (ResourceDictionary)XamlReader.Parse(Files.Asset("Theme"));
        public static BitmapSource Art(string name)
        {
            using (var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                var decoder=BitmapDecoder.Create(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
                var frame=decoder.Frames.OrderByDescending(x=>x.PixelWidth).First();
                frame.Freeze();return frame;
            }
        }
        static readonly Dictionary<string,string> Paths=new Dictionary<string,string> {
            ["Presets"]="M3,10 L12,3 21,10 V20 H15 V13 H9 V20 H3 Z",
            ["Adapter"]="M2,5 H22 V17 H2 Z M6,17 V20 H16 V17 M5,11 A3,3 0 1 1 11,11 A3,3 0 1 1 5,11 M15,9 H19 M15,13 H19",
            ["Pulse"]="M2,12 H7 L10,4 14,20 17,12 H22",
            ["Search"]="M3,10 A7,7 0 1 1 17,10 A7,7 0 1 1 3,10 M15,15 L21,21",
            ["Refresh"]="M20,9 A8,8 0 1 0 19,17 M15,9 H20 V4",
            ["Link"]="M10,8 L13,5 C18,0 24,7 19,12 L16,15 M8,9 L5,12 C0,17 6,24 11,19 L14,16 M8,16 L16,8",
            ["Monitor"]="M2,4 H22 V17 H2 Z M12,17 V21 M7,21 H17",
            ["Profile"]="M8,8 A4,4 0 1 1 16,8 A4,4 0 1 1 8,8 M4,21 V19 C4,13 20,13 20,19 V21",
            ["Advanced"]="M2,5 H6 M10,5 H22 M6,5 A2,2 0 1 1 10,5 A2,2 0 1 1 6,5 M2,12 H14 M18,12 H22 M14,12 A2,2 0 1 1 18,12 A2,2 0 1 1 14,12 M2,19 H8 M12,19 H22 M8,19 A2,2 0 1 1 12,19 A2,2 0 1 1 8,19",
            ["Controls"]="M8,5 C5,5 4,6 3,10 L1.5,17 C1,21 3.5,21 5,19 L8,15.5 H16 L19,19 C21,21 23,20 22.5,17 L21,10 C20,6 19,5 16,5 L14,6 H10 Z M5,10 H9 M7,8 V12 M16,11 h0.3 M18,9 h0.3",
            ["Performance"]="M2,4 V20 H22 M5,14 L10,9 14,12 21,5 M16,5 H21 V10",
            ["Mods"]="M3,7 L12,2 21,7 12,12 Z M3,7 V17 L12,22 21,17 V7 M12,12 V22 M7.5,4.5 L16.5,9.5",
            ["Settings"]="M10,2 H14 L15,5 17,6 20,5 22,9 20,11 V13 L22,15 20,19 17,18 15,19 14,22 H10 L9,19 7,18 4,19 2,15 4,13 V11 L2,9 4,5 7,6 9,5 Z M8.7,12 A3.3,3.3 0 1 1 15.3,12 A3.3,3.3 0 1 1 8.7,12",
            ["Globe"]="M2,12 A10,10 0 1 1 22,12 A10,10 0 1 1 2,12 M2,12 H22 M4,6 H20 M4,18 H20 M12,2 C6,5 6,19 12,22 C18,19 18,5 12,2",
            ["Speed"]="M3,19 A10,10 0 1 1 21,19 M12,4 V7 M5,7 L7,9 M2,14 H5 M22,14 H19 M12,15 L18,8 M10.5,15 A1.5,1.5 0 1 1 13.5,15 A1.5,1.5 0 1 1 10.5,15",
            ["Balance"]="M2,13 L8,4 H16 L22,13 16,21 H8 Z M2,13 H22 M7,13 L10,8 M17,13 L14,18",
            ["Gem"]="M5,4 H19 L23,10 12,22 1,10 Z M1,10 H23 M9,4 L7,10 12,22 17,10 15,4",
            ["Chip"]="M5,5 H19 V19 H5 Z M8,2 V5 M12,2 V5 M16,2 V5 M8,19 V22 M12,19 V22 M16,19 V22 M2,8 H5 M2,12 H5 M2,16 H5 M19,8 H22 M19,12 H22 M19,16 H22",
            ["Play"]="M6,3 L20,12 6,21 Z", ["Tick"]="M5,12 L10,17 19,7",
            ["Folder"]="M2,6 V4 H9 L12,7 H22 V20 H2 Z M2,10 H22",
            ["Close"]="M5,5 L19,19 M5,19 L19,5", ["Min"]="M5,12 H19", ["Max"]="M5,5 H19 V19 H5 Z",
            ["Restore"]="M4,9 H15 V20 H4 Z M9,9 V4 H20 V15 H15",
            ["Plus"]="M4,12 H20 M12,4 V20", ["Back"]="M20,12 H4 M10,6 L4,12 10,18",
            ["Arrow"]="M4,12 H20 M14,6 L20,12 14,18", ["Info"]="M2,12 A10,10 0 1 1 22,12 A10,10 0 1 1 2,12 M12,11 V17 M12,7 V7.5"
        };
        public static FrameworkElement Icon(string id,double size,string color=Ink)
        {
            var grid=new Grid {Width=24,Height=24};
            grid.Children.Add(new Path { Data=Geometry.Parse(Paths[id]), Stroke=Paint(color), Fill=id=="Play"?Paint(color):null,
                StrokeThickness=id=="Tick"?2.2:1.55, StrokeStartLineCap=PenLineCap.Round, StrokeEndLineCap=PenLineCap.Round, StrokeLineJoin=PenLineJoin.Round });
            return new Viewbox {Width=size,Height=size,Child=grid,VerticalAlignment=VerticalAlignment.Center};
        }
        public static TextBlock Text(string text,double size=15,string color=Ink,bool bold=false,bool wrap=false) =>
            new TextBlock {Text=text, FontSize=size, Foreground=Paint(color), FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal,
                TextWrapping=wrap?TextWrapping.Wrap:TextWrapping.NoWrap,TextTrimming=wrap?TextTrimming.None:TextTrimming.CharacterEllipsis,
                VerticalAlignment=VerticalAlignment.Center};
        public static T Gap<T>(this T e,double l=0,double t=0,double r=0,double b=0) where T:FrameworkElement
        { e.Margin=new Thickness(l,t,r,b);return e; }
        static StackPanel Stack(Orientation direction,params UIElement[] es)
        {
            var p=new StackPanel { Orientation=direction };
            foreach(var e in es) if(e!=null)p.Children.Add(e);
            return p;
        }
        public static StackPanel H(params UIElement[] es) => Stack(Orientation.Horizontal,es);
        public static StackPanel V(params UIElement[] es) => Stack(Orientation.Vertical,es);
        public static Grid Cols(params double[] widths)
        {
            var g=new Grid();
            foreach(double n in widths)g.ColumnDefinitions.Add(new ColumnDefinition{Width=n==0?GridLength.Auto:n<0?new GridLength(-n,GridUnitType.Star):new GridLength(n)});
            return g;
        }
        public static Grid Rows(params double[] heights)
        {
            var g=new Grid();
            foreach(double n in heights)g.RowDefinitions.Add(new RowDefinition{Height=n==0?GridLength.Auto:n<0?new GridLength(-n,GridUnitType.Star):new GridLength(n)});
            return g;
        }
        public static T Place<T>(this Grid g,T e,int c=0,int r=0) where T:UIElement
        { Grid.SetColumn(e,c);Grid.SetRow(e,r);g.Children.Add(e);return e; }
        public static Border Box(UIElement child,string color=Surface,double pad=16,double radius=5,string edge=Edge) =>
            new Border {Child=child,Background=Paint(color),BorderBrush=Paint(edge),BorderThickness=new Thickness(1),
                CornerRadius=new CornerRadius(radius),Padding=new Thickness(pad)};
        public static TextBlock Kicker(string label) => Text(label.ToUpperInvariant(),12,Quiet,true);
        public static Grid Heading(string label,string icon=null)
        {
            var row=Cols(0,-1);
            if(icon!=null)row.Place(Icon(icon,22,Amber).Gap(0,0,10));
            else row.Place(new Path {Data=Geometry.Parse("M5,0 H9 L4,16 H0 Z"),Fill=Paint(Amber),VerticalAlignment=VerticalAlignment.Center}.Gap(0,1,9));
            row.Place(Text(label,19,Ink,true,true),1);
            return row;
        }
        public static Border Notice(FrameworkElement child)
        {
            var panel=Box(child,"#24232B",18,0,Transparent);
            panel.BorderThickness=new Thickness(3,0,0,0);
            panel.BorderBrush=Paint(Amber);
            return panel;
        }
        public static Border Divider() => new Border{Background=Paint(Edge),Height=1};
        public static Button Act(string label,Action action,bool primary=false,string icon=null)
        {
            var b=new Button { Content=label,VerticalContentAlignment=VerticalAlignment.Center,HorizontalContentAlignment=HorizontalAlignment.Center };
            AutomationProperties.SetName(b,label);
            if(primary)
            {
                b.Background=Paint(Amber);b.Foreground=Paint("#100F13");
                b.BorderBrush=Paint("#FFB44B");
            }
            if(icon!=null)b.Content=H(Icon(icon,17,primary?"#110F11":Ink).Gap(0,0,9),Text(label,14,primary?"#110F11":Ink,true));
            b.Click+=(s,e)=>action();
            return b;
        }
        public static ComboBox Pick(string label,IEnumerable<Item> choices,string id,Action<string> changed)
        {
            var list=choices.ToList();
            var cb=new ComboBox {ItemsSource=list,SelectedItem=list.FirstOrDefault(c=>c.Id==id),VerticalAlignment=VerticalAlignment.Center};
            AutomationProperties.SetName(cb,label);
            void Commit()
            {
                if(!(cb.SelectedItem is Item item) || item.Id==id)return;
                id=item.Id;changed(id);
            }
            cb.SelectionChanged+=(s,e)=>{if(!cb.IsDropDownOpen)Commit();};
            cb.DropDownOpened+=(s,e)=>cb.Tag=cb.SelectedIndex;
            cb.DropDownClosed+=(s,e)=>Commit();
            cb.PreviewKeyDown+=(s,e)=>{
                if(e.Key!=Key.Escape || !cb.IsDropDownOpen)return;
                if(cb.Tag is int original)cb.SelectedIndex=original;
                cb.IsDropDownOpen=false;
                e.Handled=true;
            };
            cb.PreviewMouseWheel+=(s,e)=>{
                if(cb.IsDropDownOpen)return;
                e.Handled=true;
                var parent=VisualTreeHelper.GetParent(cb) as UIElement;
                if(parent!=null)parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice,e.Timestamp,e.Delta){RoutedEvent=UIElement.MouseWheelEvent});
            };
            return cb;
        }
        public static Border Line(string name,string hint,FrameworkElement action,double width=242,bool badge=false)
        {
            if(action is Button)action.VerticalAlignment=VerticalAlignment.Center;
            if(!string.IsNullOrEmpty(hint) && string.IsNullOrEmpty(AutomationProperties.GetHelpText(action)))
                AutomationProperties.SetHelpText(action,hint);
            var g=Cols(-1,width);
            var label=Text(name,16,Ink,true,true);
            var heading=Cols(-1,0);
            heading.Place(label);
            if(badge)heading.Place(Text("VRAM",12,Amber,true).Gap(10),1);
            var col=V(heading);
            if(!string.IsNullOrEmpty(hint))col.Children.Add(Text(hint,14,Muted,false,true).Gap(0,4));
            col.VerticalAlignment=VerticalAlignment.Center;
            g.Place(col.Gap(0,0,16));g.Place(action,1);
            return new Border{Child=g,Padding=new Thickness(16,12,16,12), BorderThickness=new Thickness(0,0,0,1),BorderBrush=Paint("#30394E")};
        }
        public static ScrollViewer Scroll(UIElement child) =>
            new ScrollViewer{Content=child,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
                PanningMode=PanningMode.VerticalOnly,Focusable=false};
        // A section belongs to its scroll content, including optional and
        // translated sections. The page index follows the actual visual order.
        internal sealed class JumpTarget { internal string Title, Caption; }
        public static T Indexed<T>(T element,string title,string caption=null) where T:FrameworkElement
        {
            element.Tag=new JumpTarget{Title=title,Caption=caption??title};
            return element;
        }
        public static FrameworkElement Section(string title,params UIElement[] rows) => SectionLink(title,null,rows);
        public static FrameworkElement SectionLink(string title,string caption,params UIElement[] rows)
        {
            // Avoid drawing the final row rule across the rounded lower corners.
            if(rows.LastOrDefault() is Border last && last.BorderThickness==new Thickness(0,0,0,1))
                last.BorderThickness=new Thickness(0);
            return Indexed(V(Heading(title).Gap(1,2,0,11),Box(V(rows),Surface,0)).Gap(0,0,0,23),title,caption);
        }
    }
}
