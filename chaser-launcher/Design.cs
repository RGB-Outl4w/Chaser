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
        public static LinearGradientBrush Fade(string a,string b,double angle=0) =>
            new LinearGradientBrush(((SolidColorBrush)Paint(a)).Color,((SolidColorBrush)Paint(b)).Color,angle);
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
            ["Presets"]="M2,7 L12,2 22,7 12,12 Z M2,12 L12,17 22,12 M2,17 L12,22 22,17",
            ["Advanced"]="M2,5 H6 M10,5 H22 M6,5 A2,2 0 1 1 10,5 A2,2 0 1 1 6,5 M2,12 H14 M18,12 H22 M14,12 A2,2 0 1 1 18,12 A2,2 0 1 1 14,12 M2,19 H8 M12,19 H22 M8,19 A2,2 0 1 1 12,19 A2,2 0 1 1 8,19",
            ["Controls"]="M8,5 C5,5 4,6 3,10 L1.5,17 C1,21 3.5,21 5,19 L8,15.5 H16 L19,19 C21,21 23,20 22.5,17 L21,10 C20,6 19,5 16,5 L14,6 H10 Z M5,10 H9 M7,8 V12 M16,11 h0.3 M18,9 h0.3",
            ["Performance"]="M3,21 V15 M9,21 V11 M15,21 V6 M21,21 V2",
            ["Mods"]="M3,7 L12,2 21,7 12,12 Z M3,7 V17 L12,22 21,17 V7 M12,12 V22 M7.5,4.5 L16.5,9.5",
            ["Settings"]="M10,2 H14 L15,5 17,6 20,5 22,9 20,11 V13 L22,15 20,19 17,18 15,19 14,22 H10 L9,19 7,18 4,19 2,15 4,13 V11 L2,9 4,5 7,6 9,5 Z M8.7,12 A3.3,3.3 0 1 1 15.3,12 A3.3,3.3 0 1 1 8.7,12",
            ["Globe"]="M2,12 A10,10 0 1 1 22,12 A10,10 0 1 1 2,12 M2,12 H22 M4,6 H20 M4,18 H20 M12,2 C6,5 6,19 12,22 C18,19 18,5 12,2",
            ["Speed"]="M3,19 A10,10 0 1 1 21,19 M12,4 V7 M5,7 L7,9 M2,14 H5 M22,14 H19 M12,15 L18,8 M10.5,15 A1.5,1.5 0 1 1 13.5,15 A1.5,1.5 0 1 1 10.5,15",
            ["Balance"]="M12,2 V21 M7,21 H17 M3,6 L12,5 21,6 M4.5,6 L1,14 A5,5 0 0 0 8,14 Z M1,14 H8 M19.5,6 L16,14 A5,5 0 0 0 23,14 Z M16,14 H23",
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
        public static Border Box(UIElement child,string color=Surface,double pad=16,double radius=11,string edge=Edge) =>
            new Border {Child=child,Background=Paint(color),BorderBrush=Paint(edge),BorderThickness=new Thickness(1),
                CornerRadius=new CornerRadius(radius),Padding=new Thickness(pad)};
        public static Border Divider() => new Border{Background=Paint(Edge),Height=1};
        public static Button Act(string label,Action action,bool primary=false,string icon=null)
        {
            var b=new Button { Content=label,VerticalContentAlignment=VerticalAlignment.Center,HorizontalContentAlignment=HorizontalAlignment.Center };
            AutomationProperties.SetName(b,label);
            if(primary)
            {
                b.Background=Fade("#FFB442","#FF9C2D",85);b.Foreground=Paint("#100F13");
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
            var g=Cols(-1,width);
            var label=Text(name,15,Ink,true,true);
            var col=V(badge?(UIElement)H(label,Text("VRAM",11,Amber,true).Gap(10,2)):label);
            if(!string.IsNullOrEmpty(hint))col.Children.Add(Text(hint,13,Muted,false,true).Gap(0,3));
            col.VerticalAlignment=VerticalAlignment.Center;
            g.Place(col.Gap(0,0,16));g.Place(action,1);
            return new Border{Child=g,Padding=new Thickness(16,11,16,11), BorderThickness=new Thickness(0,0,0,1),BorderBrush=Paint("#30394E")};
        }
        public static ScrollViewer Scroll(UIElement child) =>
            new ScrollViewer{Content=child,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
                PanningMode=PanningMode.VerticalOnly,Focusable=false};
        public static FrameworkElement Section(string title,params UIElement[] rows) =>
            V(Text(title,19,Ink,true).Gap(1,2,0,10),Box(V(rows),Surface,0)).Gap(0,0,0,21);
    }
}
