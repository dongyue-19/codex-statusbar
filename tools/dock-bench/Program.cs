using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

sealed class Editor:TextBox
{
    protected override AutomationPeer OnCreateAutomationPeer() => new EditorPeer(this);
    sealed class EditorPeer(Editor o):TextBoxAutomationPeer(o)
    {
        protected override string GetClassNameCore() => "ProseMirror ProseMirror-focused";
    }
}
sealed class ModelButton:Button
{
    protected override AutomationPeer OnCreateAutomationPeer() => new ModelPeer(this);
    sealed class ModelPeer(ModelButton o):ButtonAutomationPeer(o),IExpandCollapseProvider
    {
        public override object? GetPattern(PatternInterface patternInterface) =>
           patternInterface==PatternInterface.ExpandCollapse ? this : base.GetPattern(patternInterface);
        public void Expand(){}
        public void Collapse(){}
        public ExpandCollapseState ExpandCollapseState=>ExpandCollapseState.Collapsed;
    }
}

sealed class DockMock
{
    readonly Canvas panel=new(){Width=900,Height=120};
    readonly Image icon=new(){Width=20,Height=18};
    readonly ModelButton model=new(){Content="Model",Width=90,Height=28};
    public readonly Window Host=new(){ShowActivated=false,ShowInTaskbar=false,Focusable=false,WindowStyle=WindowStyle.None,
        ResizeMode=ResizeMode.NoResize,AllowsTransparency=true,Opacity=0.001,Background=Brushes.Transparent,
        Height=120,Width=900,Top=80,Left=-8400,WindowStartupLocation=WindowStartupLocation.Manual,IsHitTestVisible=false};
    public DockMock()
    {
        var edit=new Editor{Width=740,Height=32};
        var left=new Button{Width=60,Height=28,Content="Access"};
        icon.Source = new DrawingImage(new GeometryDrawing(Brushes.Black,null,new RectangleGeometry(new Rect(0,0,20,18)))); AutomationProperties.SetName(icon,"Context usage 10%");
        AutomationProperties.SetName(model,"Model");
        panel.Children.Add(edit);panel.Children.Add(left);panel.Children.Add(icon);panel.Children.Add(model);
        Canvas.SetLeft(edit,40);Canvas.SetTop(edit,8);
        Canvas.SetLeft(left,32);Canvas.SetTop(left,64);
        Host.Content=panel;
    }
    public (int x,int y) Move(int x,int y,bool context)
    {
        icon.Visibility=context?Visibility.Visible:Visibility.Collapsed;
        Canvas.SetLeft(icon,x);Canvas.SetTop(icon,y+5);
        Canvas.SetLeft(model,context?x+25:x);Canvas.SetTop(model,y);
        Host.UpdateLayout();
        var actual=(context?(FrameworkElement)icon:model).PointToScreen(default);
        return ((int)Math.Round(actual.X),(int)Math.Round(actual.Y));
    }
}

static class Program
{
    static object Get(object obj,string name)=>obj.GetType().GetProperty(name,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)!.GetValue(obj)!;
    static int code=0;
    [STAThread] public static int Main(string[] args)
    {
        var type=Assembly.LoadFrom(Path.GetFullPath(args[0])).GetType("CodexStatusbar.ComposerDockTracker",true)!;
        var ui=new DockMock();
        ui.Host.Show();ui.Host.UpdateLayout();
        var handle=new WindowInteropHelper(ui.Host).Handle;
        var dispatch=ui.Host.Dispatcher;
        var runner=new Thread(()=>
        {
            try
            {
                using var tracker=(IDisposable)Activator.CreateInstance(type,new object[]{new Func<IntPtr>(()=>handle)})!;
                var changed=type.GetEvent("GeometryChanged",BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public);
                int notes=0;
                if(changed?.EventHandlerType==typeof(Action))changed.GetAddMethod(true)!.Invoke(tracker,[new Action(()=>Interlocked.Increment(ref notes))]);
                var initial=dispatch.Invoke(()=>ui.Move(575,64,true));
                _ = AutomationElement.FromHandle(handle).FindAll(TreeScope.Descendants,System.Windows.Automation.Condition.TrueCondition);
                var clock=Stopwatch.StartNew();
                type.GetMethod("Start")!.Invoke(tracker,null);
                bool Step(string name,int w,int y,bool ctx,int budget=1400)
                {
                    long start=clock.ElapsedTicks;
                    var target=dispatch.Invoke(()=>ui.Move(w,y,ctx));
                    var desired=ctx?"UiaContext":"UiaModel";
                    double elapsed=0;string actual="";int x=0,top=0;
                    bool good=false;
                    while((elapsed=1000d*(clock.ElapsedTicks-start)/Stopwatch.Frequency)<budget)
                    {
                        var current=Get(tracker,"Latest");
                        actual=Get(current,"Source").ToString()!;
                        var r=Get(current,"ReferenceRect");
                        x=(int)Get(r,"X");top=(int)Get(r,"Y");
                        if(actual==desired && Math.Abs(target.x-x)<=1 && Math.Abs(target.y-top)<=1){good=true;break;}
                        Thread.Sleep(2);
                    }
                    Console.WriteLine($"{name,-13} {(good?"ok":"timeout"),-7} {elapsed,7:F1} ms  target={target.x},{target.y} got={x},{top} {actual} notes={notes} walks={Get(tracker,"WalkCount")} reads={Get(tracker,"FastReadCount")}");
                    Console.Out.Flush();
                    if (!good) code = 3;
                    return good;
                }
                if(!Step("warmup",575,64,true,2800)){code=2;return;}
                Thread.Sleep(650);
                if (args.Contains("--extended") && notes > 2)
                {
                    Console.Error.WriteLine($"Unexpected idle movement: {notes} geometry events");
                    code=5;
                }
                int i=0;
                foreach(int gap in new[]{97,183,59,252,116,301,205,78})
                {
                    Thread.Sleep(gap);
                    Step("context-"+i, i%2==0?665:575,i%3==0?52:64,true);
                    i++;
                }
                Thread.Sleep(530);
                Step("split-enter",501,68,false);
                Thread.Sleep(680);
                Step("model-only",543,60,false);
                Thread.Sleep(260);
                Step("restore",605,64,true);
                Thread.Sleep(220);
                Step("settled",590,52,true);
                if (args.Contains("--extended"))
                {
                    Thread.Sleep(320);
                    Step("same-hide",615,52,false);
                    Thread.Sleep(490);
                    Step("same-restore",590,52,true);
                    Thread.Sleep(430);
                    var before = (long)Get(tracker,"Revision");
                    var beforeWalks = (long)Get(tracker,"WalkCount");
                    for (var frame = 0; frame < 32; frame++)
                    {
                        var x = 590 - 4 * frame;
                        dispatch.Invoke(() => ui.Move(x,64,true));
                        Thread.Sleep(17);
                    }
                    Step("animation-end",462,64,true);
                    Thread.Sleep(260);
                    long delivered = (long)Get(tracker,"Revision") - before;
                    long rescans = (long)Get(tracker,"WalkCount") - beforeWalks;
                    Console.WriteLine($"animation 33 positions, {delivered} published changes, {rescans} full walks");
                    if (delivered < 12 || rescans > 6) code = 4;
                }
                Console.WriteLine($"total_ms={clock.ElapsedMilliseconds} geometry_events={notes}");
            }
            catch(Exception e){Console.Error.WriteLine(e);code=1;}
            finally{dispatch.BeginInvoke(new Action(()=>ui.Host.Close()));}
        }){IsBackground=true};
        runner.SetApartmentState(ApartmentState.MTA);runner.Start();
        ui.Host.Closed+=(_,_)=>dispatch.BeginInvokeShutdown(DispatcherPriority.Background);
        Dispatcher.Run();
        return code;
    }
}
