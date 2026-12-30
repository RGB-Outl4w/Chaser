using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using static Chaser.Design;

namespace Chaser
{
    internal sealed partial class Shell
    {
        void ArrangeSections()
        {
            if(compactHeader==null)return;
            bool home=page=="Presets";
            bool compact=sectionJump!=null && ((FrameworkElement)Content).ActualWidth<1050;
            if(sectionJump!=null)
            {
                bool hadFocus=sectionJump.IsKeyboardFocusWithin || indexLinks.IsKeyboardFocusWithin;
                bool changed=(sectionJump.Visibility==Visibility.Visible)!=compact;
                sectionJump.Visibility=compact?Visibility.Visible:Visibility.Collapsed;
                if(hadFocus && changed && IsActive)
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,new System.Action(()=>{
                        if(!IsActive || busy || scanning || modal || sectionJump==null)return;
                        if(sectionJump.IsVisible)sectionJump.Focus();
                        else indexLinks.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                    }));
            }
            pageHeader.Visibility=home || compact?Visibility.Collapsed:Visibility.Visible;
            compactHeader.Visibility=compact?Visibility.Visible:Visibility.Collapsed;
            pane.Margin=home?new Thickness(0):compact?new Thickness(24,60,12,0):new Thickness(258,18,12,0);
        }

        void BuildSectionIndex()
        {
            indexLinks.Children.Clear();
            compactHeader.Child=null;
            if(sectionJump!=null)
            {
                var heading=Cols(0,-1);
                var name=Text(title.Text,25,Ink,true);
                name.FontStyle=FontStyles.Italic;name.FontFamily=DisplayFace;
                heading.Place(name);
                heading.Place(Text(subtitle.Text,14,Muted,false,true).Gap(20,0),1);
                compactHeader.Child=heading.Gap(24,0,24);
            }
            if(!(pane.Content is ScrollViewer scroll) || !(scroll.Content is StackPanel list))return;
            var targets=list.Children.OfType<FrameworkElement>().Where(x=>x.Tag is JumpTarget).ToArray();
            if(targets.Length<2)return;
            var buttons=new Button[targets.Length];
            int selected=-1,requested=-1;
            for(int i=0;i<targets.Length;i++)
            {
                var target=targets[i];
                var section=(JumpTarget)target.Tag;
                string name=section.Caption;
                int number=i;
                var link=Act(name,()=>{
                    requested=number;
                    scroll.ScrollToVerticalOffset(number==0?0:target.TranslatePoint(new Point(),list).Y);
                    Select(number);
                    target.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                });
                if(name!=section.Title)
                {
                    link.ToolTip=section.Title;
                    AutomationProperties.SetHelpText(link,section.Title);
                }
                link.Padding=new Thickness(10,7,8,7);
                link.BorderThickness=new Thickness(0);
                link.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                var item=Cols(29,-1);
                item.Place(Text((i+1).ToString("00"),12,Quiet,true));
                item.Place(Text(name,14,Muted,true,true),1);
                link.Content=item;
                link.SetResourceReference(FocusVisualStyleProperty,"SidebarFocus");
                indexLinks.Children.Add(link.Gap(0,1,0,1));
                buttons[i]=link;
            }
            void UpdateSelection()
            {
                int next=0;
                for(int i=1;i<targets.Length;i++)
                    if(targets[i].TranslatePoint(new Point(),list).Y<=scroll.VerticalOffset+2)next=i;
                // Multiple short sections can share the last scroll offset.
                // Keep the link the user chose in that case.
                if(scroll.VerticalOffset>=scroll.ScrollableHeight-1)
                {
                    if(requested>=0 && targets[requested].TranslatePoint(new Point(),list).Y>=scroll.VerticalOffset-1)
                        next=requested;
                    else if(scroll.ScrollableHeight>0)next=targets.Length-1;
                }
                else requested=-1;
                Select(next);
            }
            void Select(int next)
            {
                if(next==selected)return;
                selected=next;
                for(int i=0;i<buttons.Length;i++)
                {
                    bool active=i==selected;
                    var button=buttons[i];
                    button.Background=Paint(active?Surface:Transparent);
                    var labels=((Grid)button.Content).Children;
                    ((TextBlock)labels[0]).Foreground=Paint(active?Amber:Quiet);
                    ((TextBlock)labels[1]).Foreground=Paint(active?Ink:Muted);
                    AutomationProperties.SetItemStatus(button,active?T("selected"):"");
                }
            }
            scroll.ScrollChanged+=(sender,e)=>{
                if(ReferenceEquals(e.OriginalSource,scroll) && pane.Content==scroll)UpdateSelection();
            };
            scroll.Loaded+=(sender,e)=>UpdateSelection();
        }
    }
}
