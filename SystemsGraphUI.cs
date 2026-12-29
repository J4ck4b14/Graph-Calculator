using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace GraphCalculator
{
    // One workspace, with the old continuous resource-flow editor available as an alternative view.
    public partial class MainWindow
    {
        SystemsDesignerControl? _systemsDesigner;
        bool _showSystemsGraph = true;
        private void InitializeSystemsDesigner()
        {
            if (EconomyDesignerLeftPanel.Parent is not Grid left || left.Parent is not Border frame || frame.Parent is not Grid outer) return;
            _systemsDesigner = new SystemsDesignerControl(() => { _showSystemsGraph=false; RefreshSystemsDesignerVisibility(); });
            Grid.SetColumnSpan(_systemsDesigner, outer.ColumnDefinitions.Count);
            Grid.SetRowSpan(_systemsDesigner, Math.Max(1,outer.RowDefinitions.Count));
            Panel.SetZIndex(_systemsDesigner, 100);
            outer.Children.Add(_systemsDesigner);
            if(WorkspaceModeNavigator.Items[2] is ListBoxItem item)item.Content="Systems Designer";
            if(EconomyDesignerLeftPanel.Content is Panel panel)
            {
                var button=new Button{Content="Open systems graph",Margin=new Thickness(0,0,0,8),Padding=new Thickness(8,5,8,5)};
                button.Click+=(_,_)=>{_showSystemsGraph=true;RefreshSystemsDesignerVisibility();};
                panel.Children.Insert(0,button);
            }
            EconomyWorkspacePanel.IsVisibleChanged+=(_,_)=>RefreshSystemsDesignerVisibility();
            Closed+=(_,_)=>_systemsDesigner.Cancel();
            RefreshSystemsDesignerVisibility();
        }
        private void RefreshSystemsDesignerVisibility()
        {
            if(_systemsDesigner==null)return;
            bool show=_workspaceMode==WorkspaceMode.EconomyDesigner&&_showSystemsGraph;
            _systemsDesigner.Visibility=show?Visibility.Visible:Visibility.Collapsed;
            if(show){_economyPlaying=false;_economyTimer.Stop();}
            else
            {
                _systemsDesigner.Cancel();
                if(_workspaceMode==WorkspaceMode.EconomyDesigner&&IsLoaded){UpdateEconomyCamera();RenderEconomyDiagram();RenderEconomyChart();}
            }
        }
    }

    public sealed class SystemsDesignerControl : UserControl
    {
        const double NW=194,NH=110;
        static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
        static Brush FrozenBrush(byte r,byte g,byte b){var brush=new SolidColorBrush(Color.FromRgb(r,g,b));brush.Freeze();return brush;}
        static readonly Brush Exec=FrozenBrush(245,181,80), Data=FrozenBrush(100,164,244), Resource=FrozenBrush(55,204,173);
        SGProject project=SGExamples.AshenPass();
        SGGraph graph;
        SGNode? selected;
        SGWire? selectedWire;
        // The viewport owns input; the world retains its visuals in graph coordinates.
        readonly Grid canvas=new(){ClipToBounds=true,Focusable=true};
        readonly Grid world=new(){ClipToBounds=false,RenderTransformOrigin=new Point(0,0)};
        readonly Canvas wireLayer=new(){ClipToBounds=false};
        readonly Canvas nodeLayer=new(){ClipToBounds=false};
        readonly Border gridLayer=new(){IsHitTestVisible=false};
        readonly MatrixTransform cameraTransform=new();
        readonly System.Windows.Shapes.Path wirePreview=new(){IsHitTestVisible=false,Visibility=Visibility.Collapsed,StrokeThickness=2.5};
        readonly DrawingBrush gridBrush=new(){TileMode=TileMode.Tile,Stretch=Stretch.None,ViewboxUnits=BrushMappingMode.Absolute,ViewportUnits=BrushMappingMode.Absolute};
        readonly GeometryDrawing gridMark=new(){Geometry=new EllipseGeometry(new Point(1,1),.85,.85)};
        readonly Dictionary<string,NodeView> nodeViews=new();
        readonly Dictionary<SGWire,WireView> wireViews=new();
        readonly Dictionary<string,List<WireView>> incidentWires=new();
        Rect cullWindow=Rect.Empty;
        double detailZoom=double.NaN;
        sealed class NodeView
        {
            public required SGNode Node;
            public required Canvas Root;
            public required Border Body;
            public required TextBlock Subtitle;
            public required TranslateTransform Move;
            public required Point Origin;
            public readonly List<(Port Port,Ellipse Dot,TextBlock Label)> Ports=new();
        }
        sealed class WireView
        {
            public required SGWire Wire;
            public required Port From;
            public required Port To;
            public required System.Windows.Shapes.Path Line;
            public required System.Windows.Shapes.Path Hit;
            public Border? Label;
            public Rect Bounds;
        }
        readonly Canvas chart=new(){ClipToBounds=true,MinHeight=95};
        readonly StackPanel inspector=new(),library=new(),parameters=new();
        readonly ListBox graphs=new(),log=new();
        readonly TextBlock status=new(),title=new(),zoomLabel=new(),summary=new(),stateText=new();
        readonly ComboBox metric=new();
        readonly TextBox runs=new(){Text="500",Width=60},seed=new(){Width=70};
        readonly RowDefinition dashboardRow=new(){Height=new GridLength(230)};
        readonly Stack<SGProject> undo=new(),redo=new();
        readonly Dictionary<string,double> overrides=new(StringComparer.OrdinalIgnoreCase);
        readonly System.Windows.Threading.DispatcherTimer debounce=new(){Interval=TimeSpan.FromMilliseconds(450)};
        SGSession? session;
        SGResult? result;
        SGBatch? batch,baseline;
        CancellationTokenSource? active;
        int revision;
        bool refreshing,dirty,drag,panning,dragChanged;
        double zoom=1,ox=20,oy=20;
        Point anchor,mouse; double sx,sy;
        string? path;
        Port? pending;
        sealed record Port(SGNode Node,SGWireKind Kind,bool Output,string Name,double Y);
        readonly Dictionary<string,TextBox> fields=new();
        readonly Action legacy;
        public SystemsDesignerControl(Action legacyView)
        {
            legacy=legacyView;graph=project.RootGraph;SetResourceReference(BackgroundProperty,"AppBackgroundBrush");
            var root=new Grid{Margin=new Thickness(4)};Content=root;
            root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});root.RowDefinitions.Add(new(){Height=new GridLength(5)});root.RowDefinitions.Add(dashboardRow);root.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var top=new WrapPanel{Margin=new Thickness(0,0,0,7)};
            title.FontSize=17;title.FontWeight=FontWeights.SemiBold;title.Margin=new Thickness(5,5,12,5);top.Children.Add(title);
            top.Children.Add(Button("New",()=>Replace(SGProject.Empty(),null)));top.Children.Add(Button("Open…",Open));top.Children.Add(Button("Save…",Save));top.Children.Add(Button("Undo",()=>Restore(undo,redo)));top.Children.Add(Button("Redo",()=>Restore(redo,undo)));
            var demo=new ComboBox{Width=140,Margin=new Thickness(3),ItemsSource=new[]{"Examples…","Ashen Pass","Weighted rewards"},SelectedIndex=0};
            demo.SelectionChanged+=(_,_)=>{int i=demo.SelectedIndex;if(i>0){Replace(i==1?SGExamples.AshenPass():SGExamples.Loot(),null);demo.SelectedIndex=0;}};top.Children.Add(demo);
            top.Children.Add(Button("Validate",Validate));top.Children.Add(Button("Resource flows",legacy));root.Children.Add(top);
            var middle=new Grid();Grid.SetRow(middle,1);root.Children.Add(middle);
            middle.ColumnDefinitions.Add(new(){Width=new GridLength(182),MinWidth=140});middle.ColumnDefinitions.Add(new(){Width=new GridLength(5)});middle.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star),MinWidth=220});middle.ColumnDefinitions.Add(new(){Width=new GridLength(5)});middle.ColumnDefinitions.Add(new(){Width=new GridLength(255),MinWidth=190});
            var left=new DockPanel{LastChildFill=true};var header=new StackPanel{Margin=new Thickness(8)};
            header.Children.Add(Heading("Graphs"));graphs.MaxHeight=160;graphs.SelectionChanged+=(_,_)=>{if(!refreshing&&graphs.SelectedIndex>=0&&graphs.SelectedIndex<project.Graphs.Count)Navigate(project.Graphs[graphs.SelectedIndex].Id);};header.Children.Add(graphs);
            header.Children.Add(Button("+ Subgraph",AddGraph));header.Children.Add(Heading("Node library"));
            var search=new TextBox{Margin=new Thickness(0,3,0,3),ToolTip="Filter nodes"};search.TextChanged+=(_,_)=>PopulateLibrary(search.Text);header.Children.Add(search);
            DockPanel.SetDock(header,Dock.Top);left.Children.Add(header);left.Children.Add(Scroll(library));Put(middle,Box(left),0);
            Put(middle,new GridSplitter{Width=5,HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch},1);
            var center=new DockPanel();var tools=new WrapPanel{Margin=new Thickness(3)};tools.Children.Add(Button("−",()=>ZoomAt(.8,new(canvas.ActualWidth/2,canvas.ActualHeight/2))));tools.Children.Add(Button("+",()=>ZoomAt(1.25,new(canvas.ActualWidth/2,canvas.ActualHeight/2))));tools.Children.Add(Button("Fit",Fit));zoomLabel.Margin=new Thickness(5,6,8,0);tools.Children.Add(zoomLabel);
            var hint=Small("Drag ports to connect  ·  wheel zoom  ·  middle-drag pan");hint.Margin=new Thickness(4,6,0,0);tools.Children.Add(hint);DockPanel.SetDock(tools,Dock.Top);center.Children.Add(tools);
            canvas.SetResourceReference(Panel.BackgroundProperty,"GraphBackgroundBrush");
            gridBrush.Drawing=gridMark;gridLayer.Background=gridBrush;
            world.RenderTransform=cameraTransform;world.Children.Add(wireLayer);world.Children.Add(nodeLayer);
            canvas.Children.Add(gridLayer);canvas.Children.Add(world);canvas.Children.Add(wirePreview);
            center.Children.Add(canvas);Put(middle,Box(center),2);
            Put(middle,new GridSplitter{Width=5,HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch},3);
            Put(middle,Box(Scroll(inspector)),4);
            var splitter=new GridSplitter{Height=5,HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch};Grid.SetRow(splitter,2);root.Children.Add(splitter);
            var dash=new DockPanel();var controls=new WrapPanel{Margin=new Thickness(5)};
            controls.Children.Add(Button("Step",Step));controls.Children.Add(Button("Run",Run));controls.Children.Add(Button("Reset",Reset));controls.Children.Add(Small("Seed"));controls.Children.Add(seed);controls.Children.Add(Small("Agents"));controls.Children.Add(runs);controls.Children.Add(Button("Batch",()=>StartBatch(false)));controls.Children.Add(Button("Cancel",Cancel));controls.Children.Add(Button("Pin baseline",()=>{if(batch!=null){baseline=batch;DrawChart();Message("Baseline pinned.");}}));controls.Children.Add(Button("Hide / show",ToggleDashboard));DockPanel.SetDock(controls,Dock.Top);dash.Children.Add(controls);
            var tabs=new TabControl{Margin=new Thickness(3)};
            var analysis=new Grid();analysis.ColumnDefinitions.Add(new(){Width=new GridLength(210)});analysis.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
            Put(analysis,Scroll(parameters),0);var chartPanel=new DockPanel{Margin=new Thickness(6)};var chartHeader=new WrapPanel();metric.MinWidth=145;metric.SelectionChanged+=(_,_)=>DrawChart();chartHeader.Children.Add(metric);summary.Margin=new Thickness(8,5,0,0);chartHeader.Children.Add(summary);DockPanel.SetDock(chartHeader,Dock.Top);chartPanel.Children.Add(chartHeader);chart.SetResourceReference(Panel.BackgroundProperty,"GraphBackgroundBrush");chartPanel.Children.Add(chart);Put(analysis,chartPanel,1);
            tabs.Items.Add(new TabItem{Header="Dashboard",Content=analysis});
            var trace=new Grid();trace.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});trace.ColumnDefinitions.Add(new(){Width=new GridLength(260)});Put(trace,log,0);stateText.TextWrapping=TextWrapping.Wrap;stateText.Margin=new Thickness(8);Put(trace,Scroll(stateText),1);tabs.Items.Add(new TabItem{Header="Run trace",Content=trace});dash.Children.Add(tabs);Grid.SetRow(dash,3);root.Children.Add(Box(dash));Grid.SetRow((UIElement)root.Children[root.Children.Count-1],3);
            status.Margin=new Thickness(6,4,0,0);status.TextWrapping=TextWrapping.Wrap;Grid.SetRow(status,4);root.Children.Add(status);
            canvas.SizeChanged+=(_,_)=>UpdateCamera(true);chart.SizeChanged+=(_,_)=>DrawChart();
            canvas.MouseWheel+=(_,e)=>{ZoomAt(e.Delta>0?1.14:1/1.14,e.GetPosition(canvas));e.Handled=true;};
            canvas.MouseDown+=CanvasDown;canvas.MouseMove+=CanvasMove;canvas.MouseUp+=CanvasUp;canvas.LostMouseCapture+=(_,_)=>{if(!canvas.IsMouseCaptured)EndGesture();};
            canvas.KeyDown+=(_,e)=>{if(e.Key==Key.Delete){Delete();e.Handled=true;}else if(e.Key==Key.Escape){EndGesture();}};
            PreviewKeyDown+=(_,e)=>{if((Keyboard.Modifiers&ModifierKeys.Control)==0)return;if(e.Key==Key.S){Save();e.Handled=true;}else if(e.Key==Key.Z&&canvas.IsKeyboardFocusWithin){Restore(undo,redo);e.Handled=true;}else if(e.Key==Key.Y&&canvas.IsKeyboardFocusWithin){Restore(redo,undo);e.Handled=true;}};
            debounce.Tick+=(_,_)=>{debounce.Stop();StartBatch(true);};
            PopulateLibrary("");Refresh();Loaded+=(_,_)=>RefreshTheme();bool firstView=true;IsVisibleChanged+=(_,_)=>{if(IsVisible&&firstView){firstView=false;Dispatcher.BeginInvoke(new Action(Fit),System.Windows.Threading.DispatcherPriority.Loaded);}};
        }
        static void Put(Grid g,UIElement e,int col){Grid.SetColumn(e,col);g.Children.Add(e);}
        static Border Box(UIElement child){var b=new Border{Child=child,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(5)};b.SetResourceReference(Border.BackgroundProperty,"PanelBackgroundBrush");b.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");return b;}
        static ScrollViewer Scroll(UIElement e)=>new(){Content=e,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        static Button Button(string t,Action act){var b=new Button{Content=t,Padding=new Thickness(8,4,8,4),Margin=new Thickness(2)};b.Click+=(_,_)=>act();return b;}
        static TextBlock Small(string t){var x=new TextBlock{Text=t,FontSize=11,VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap};x.SetResourceReference(TextBlock.ForegroundProperty,"MutedTextBrush");return x;}
        static TextBlock Heading(string t)=>new(){Text=t,FontSize=14,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,7,0,4)};
        Brush Theme(string key)=>(TryFindResource(key) as Brush)??Brushes.Gray;
        static Brush WireBrush(SGWireKind kind)=>kind==SGWireKind.Execution?Exec:kind==SGWireKind.Data?Data:Resource;
        static string Number(double n)=>double.IsFinite(n)?n.ToString("0.####",Inv):"—";
        void Message(string text){status.Text=text;}
        void Refresh()
        {
            refreshing=true;title.Text=project.Name+(dirty?" *":"");seed.Text=project.Seed.ToString(Inv);graphs.ItemsSource=project.Graphs.Select(g=>g.Name).ToArray();graphs.SelectedIndex=project.Graphs.IndexOf(graph);refreshing=false;Inspect();BuildParameters();Draw();DrawChart();
        }
        void Snapshot(){undo.Push(project.Copy());while(undo.Count>40){var keep=undo.Take(40).Reverse().ToArray();undo.Clear();foreach(var p in keep)undo.Push(p);}redo.Clear();}
        void Changed(){dirty=true;revision++;Cancel();session=null;result=null;batch=null;title.Text=project.Name+" *";Message("Graph changed · validate or run to refresh results.");RenderTrace();DrawChart();}
        void Restore(Stack<SGProject> from,Stack<SGProject> to){if(from.Count==0)return;to.Push(project.Copy());string g=graph.Id;project=from.Pop();graph=project.Graphs.FirstOrDefault(x=>x.Id==g)??project.RootGraph;selected=null;selectedWire=null;overrides.Clear();Changed();Refresh();}
        void Replace(SGProject p,string? file){if(dirty&&MessageBox.Show("Discard unsaved graph changes?","Systems Designer",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;Cancel();project=p;graph=p.RootGraph;selected=null;selectedWire=null;path=file;undo.Clear();redo.Clear();overrides.Clear();baseline=null;Changed();dirty=false;Refresh();Fit();Message("Ready. Graph files use this workspace’s Open / Save buttons.");}
        void Open(){var d=new OpenFileDialog{Filter="Systems graph (*.gcsystem)|*.gcsystem|JSON (*.json)|*.json"};if(d.ShowDialog()!=true)return;try{var p=JsonSerializer.Deserialize<SGProject>(File.ReadAllText(d.FileName),SGProject.JsonOptions)??throw new InvalidDataException("Empty project");_ = p.RootGraph;if(p.Version!=1)throw new InvalidDataException("Unsupported project version");Replace(p,d.FileName);}catch(Exception ex){Message(ex.Message);}}
        void Save(){var d=new SaveFileDialog{Filter="Systems graph (*.gcsystem)|*.gcsystem",FileName=path==null?project.Name: System.IO.Path.GetFileName(path),DefaultExt=".gcsystem"};if(d.ShowDialog()!=true)return;try{File.WriteAllText(d.FileName,JsonSerializer.Serialize(project,SGProject.JsonOptions));path=d.FileName;dirty=false;title.Text=project.Name;Message("Saved "+path);}catch(Exception ex){Message(ex.Message);}}
        void Navigate(string id){graph=project.Graphs.Single(g=>g.Id==id);selected=null;selectedWire=null;Refresh();Fit();}
        void AddGraph(){Snapshot();var g=new SGGraph{Name="Subgraph "+project.Graphs.Count};var a=new SGNode{Kind=SGKind.Event,Name="Entry",X=50,Y=80};var b=new SGNode{Kind=SGKind.Return,Name="Return",X=310,Y=80};g.Nodes.AddRange(new[]{a,b});g.Wires.Add(new(){From=a.Id,To=b.Id});project.Graphs.Add(g);Changed();Navigate(g.Id);}
        void PopulateLibrary(string filter)
        {
            library.Children.Clear();library.Margin=new Thickness(6,0,6,6);
            foreach(var group in new[]{("Control",new[]{SGKind.Event,SGKind.Operation,SGKind.Branch,SGKind.Random,SGKind.Wait,SGKind.Call,SGKind.Return,SGKind.Stop}),("Resources",new[]{SGKind.Source,SGKind.Pool,SGKind.PoolRef,SGKind.Sink,SGKind.Converter}),("Data & analysis",new[]{SGKind.Variable,SGKind.Parameter,SGKind.StateRef,SGKind.Expression,SGKind.Memory,SGKind.Read,SGKind.Write,SGKind.Table,SGKind.Chart})})
            {
                var matches=group.Item2.Where(k=>k.ToString().Contains(filter,StringComparison.OrdinalIgnoreCase)).ToArray();if(matches.Length==0)continue;library.Children.Add(Heading(group.Item1));foreach(var k in matches){var b=Button("+  "+k,()=>Add(k,new Point((canvas.ActualWidth/2-ox)/zoom,(canvas.ActualHeight/2-oy)/zoom)));b.HorizontalContentAlignment=HorizontalAlignment.Left;library.Children.Add(b);}
            }
        }
        void Add(SGKind k,Point pos){Snapshot();var n=new SGNode{Kind=k,Name=k.ToString(),X=pos.X-NW/2,Y=pos.Y-NH/2};if(SGPorts.State(k)||k==SGKind.Memory){n.Key=k.ToString().ToLowerInvariant()+project.Graphs.Sum(g=>g.Nodes.Count);n.Name=n.Key;}if(k==SGKind.Pool){n.Unit=1;n.Maximum=1000;}if(k==SGKind.Call)n.Target=project.Graphs.FirstOrDefault(g=>g.Id!=project.Root)?.Id??"";if(k==SGKind.PoolRef||k==SGKind.StateRef)n.Key=project.Graphs.SelectMany(g=>g.Nodes).FirstOrDefault(n=>SGPorts.State(n.Kind)&&(k!=SGKind.PoolRef||n.Kind==SGKind.Pool))?.Key??"";graph.Nodes.Add(n);selected=n;selectedWire=null;Changed();Inspect();Draw();}
        void Delete(){if(selected==null&&selectedWire==null)return;Snapshot();if(selected!=null){string id=selected.Id;graph.Nodes.Remove(selected);graph.Wires.RemoveAll(w=>w.From==id||w.To==id);}else graph.Wires.Remove(selectedWire!);selected=null;selectedWire=null;Changed();Refresh();}
        void Field(string name,string value,bool multi=false){inspector.Children.Add(Small(name));var t=new TextBox{Text=value,Margin=new Thickness(0,2,0,7),AcceptsReturn=multi,TextWrapping=multi?TextWrapping.Wrap:TextWrapping.NoWrap,MinHeight=multi?60:24,VerticalScrollBarVisibility=multi?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled};fields[name]=t;inspector.Children.Add(t);}
        string Get(string k)=>fields[k].Text.Trim();
        double D(string k)=>double.Parse(Get(k),Inv);
        void Inspect()
        {
            inspector.Children.Clear();fields.Clear();inspector.Margin=new Thickness(10);
            if(selectedWire!=null){var w=selectedWire;inspector.Children.Add(Heading(w.Kind+" connection"));inspector.Children.Add(Small(graph.Nodes.Single(n=>n.Id==w.From).Name+" → "+graph.Nodes.Single(n=>n.Id==w.To).Name));inspector.Children.Add(Small("Port: "+w.Port));string name=w.Kind==SGWireKind.Data?"Input alias":w.Kind==SGWireKind.Resource?"Quantity expression":"Weight (Random output)";if(w.Kind!=SGWireKind.Execution||w.Port=="Pick"){Field(name,w.Rule);inspector.Children.Add(Button("Apply",()=>{Snapshot();w.Rule=Get(name);Changed();Draw();}));}inspector.Children.Add(Button("Delete connection",Delete));return;}
            if(selected==null){inspector.Children.Add(Heading("Graph settings"));Field("Project",project.Name);Field("Graph name",graph.Name);Field("Step limit",project.StepLimit.ToString(Inv));inspector.Children.Add(Button("Apply",()=>{try{int limit=int.Parse(Get("Step limit"),Inv);Snapshot();project.Name=Get("Project");graph.Name=Get("Graph name");project.StepLimit=limit;Changed();Refresh();}catch(Exception ex){Message(ex.Message);}}));inspector.Children.Add(Small("Execution: amber · Data: blue · Resources: teal. Drag a port to a compatible input."));return;}
            var n=selected;inspector.Children.Add(Heading(n.Kind.ToString()));Field("Name",n.Name);
            if(SGPorts.State(n.Kind)||n.Kind is SGKind.Memory or SGKind.PoolRef or SGKind.StateRef or SGKind.Read or SGKind.Write)Field("Key",n.Key);
            if(SGPorts.State(n.Kind)||n.Kind==SGKind.Memory)Field("Initial",n.Initial.ToString("G",Inv));
            if(n.Kind==SGKind.Parameter){Field("Minimum",n.Minimum.ToString("G",Inv));Field("Maximum",n.Maximum.ToString("G",Inv));}
            if(n.Kind==SGKind.Pool){Field("Maximum",n.Maximum.ToString("G",Inv));Field("Minimum unit (0 = continuous)",n.Unit.ToString("G",Inv));}
            if(n.Kind==SGKind.Memory)Field("Length",n.Length.ToString(Inv));
            if(n.Kind is SGKind.Branch or SGKind.Expression or SGKind.Read or SGKind.Write or SGKind.Table or SGKind.Wait or SGKind.Stop or SGKind.Chart)Field("Expression / index",n.Formula,true);
            if(n.Kind==SGKind.Operation){Field("Atomic assignments (key = expression)",n.Assignments,true);inspector.Children.Add(Small("All expressions read the pre-event state."));}
            if(n.Kind==SGKind.Write)Field("Value expression",n.Value);
            if(n.Kind==SGKind.Read)Field("Destination key",n.Target);
            if(n.Kind==SGKind.Table)Field("Numeric CSV (state keys in header)",n.Table,true);
            ComboBox? target=null;
            if(n.Kind==SGKind.Call){inspector.Children.Add(Small("Subgraph"));var list=project.Graphs.Where(g=>g.Id!=project.Root).ToArray();target=new ComboBox{ItemsSource=list,DisplayMemberPath="Name",SelectedValuePath="Id",SelectedValue=n.Target};inspector.Children.Add(target);inspector.Children.Add(Button("Open subgraph",()=>{if(project.Graphs.Any(g=>g.Id==n.Target))Navigate(n.Target);}));}
            if(n.Kind is SGKind.Source or SGKind.Sink or SGKind.Converter)inspector.Children.Add(Small("Resource wire expressions determine quantities; all transfers commit or none do. Connect Blocked to handle failures."));
            Field("Notes",n.Notes,true);
            inspector.Children.Add(Button("Apply",()=>{try{
                var copy=JsonSerializer.Deserialize<SGNode>(JsonSerializer.Serialize(n,SGProject.JsonOptions),SGProject.JsonOptions)!;copy.Name=Get("Name");copy.Notes=Get("Notes");
                if(fields.ContainsKey("Key"))copy.Key=Get("Key");if(fields.ContainsKey("Initial"))copy.Initial=D("Initial");if(fields.ContainsKey("Minimum"))copy.Minimum=D("Minimum");if(fields.ContainsKey("Maximum"))copy.Maximum=D("Maximum");if(fields.ContainsKey("Minimum unit (0 = continuous)"))copy.Unit=D("Minimum unit (0 = continuous)");if(fields.ContainsKey("Length"))copy.Length=int.Parse(Get("Length"),Inv);if(fields.ContainsKey("Expression / index"))copy.Formula=Get("Expression / index");if(fields.ContainsKey("Atomic assignments (key = expression)"))copy.Assignments=Get("Atomic assignments (key = expression)");if(fields.ContainsKey("Value expression"))copy.Value=Get("Value expression");if(fields.ContainsKey("Destination key"))copy.Target=Get("Destination key");if(fields.ContainsKey("Numeric CSV (state keys in header)"))copy.Table=Get("Numeric CSV (state keys in header)");if(target!=null)copy.Target=target.SelectedValue as string??"";
                Snapshot();graph.Nodes[graph.Nodes.IndexOf(n)]=copy;selected=copy;overrides.Remove(n.Key);Changed();Refresh();
            }catch(Exception ex){Message(ex.Message);}}));
            inspector.Children.Add(Button("Delete node",Delete));
        }
        IEnumerable<Port> Ports(SGNode n)
        {
            if(SGPorts.ExecIn(n.Kind))yield return new(n,SGWireKind.Execution,false,"In",25);
            int i=0;foreach(var e in SGPorts.ExecOut(n.Kind))yield return new(n,SGWireKind.Execution,true,e,25+23*i++);
            if(SGPorts.DataIn(n.Kind))yield return new(n,SGWireKind.Data,false,"Data",73);
            if(SGPorts.DataOut(n.Kind))yield return new(n,SGWireKind.Data,true,"Value",73);
            if(SGPorts.ResourceIn(n.Kind))yield return new(n,SGWireKind.Resource,false,"Resource",96);
            if(SGPorts.ResourceOut(n.Kind))yield return new(n,SGWireKind.Resource,true,"Resource",96);
        }
        Point Screen(double x,double y)=>new(x*zoom+ox,y*zoom+oy);
        Point WorldAt(Port p)=>new(p.Node.X+(p.Output?NW:0),p.Node.Y+p.Y);
        Point At(Port p)=>Screen(p.Node.X+(p.Output?NW:0),p.Node.Y+p.Y);
        void ZoomAt(double ratio,Point center)
        {
            if(drag||panning||pending!=null)return;
            double z=Math.Clamp(zoom*ratio,.12,3);
            ox=center.X-(center.X-ox)*z/zoom;oy=center.Y-(center.Y-oy)*z/zoom;zoom=z;
            UpdateCamera();
        }
        void Fit()
        {
            if(canvas.ActualWidth<30||canvas.ActualHeight<30||graph.Nodes.Count==0)return;
            EndGesture();
            double minX=graph.Nodes.Min(n=>n.X),minY=graph.Nodes.Min(n=>n.Y),width=graph.Nodes.Max(n=>n.X+NW)-minX,height=graph.Nodes.Max(n=>n.Y+NH)-minY;
            zoom=Math.Clamp(Math.Min((canvas.ActualWidth-50)/width,(canvas.ActualHeight-50)/height),.12,1.3);
            ox=(canvas.ActualWidth-width*zoom)/2-minX*zoom;oy=(canvas.ActualHeight-height*zoom)/2-minY*zoom;
            UpdateCamera(true);
        }
        static void Place(Canvas layer,UIElement e,double x,double y){Canvas.SetLeft(e,x);Canvas.SetTop(e,y);layer.Children.Add(e);}
        internal void RefreshTheme()
        {
            gridMark.Brush=Theme("GridLineBrush");
            Draw();
            DrawChart();
        }
        void UpdateCamera(bool forceCull=false)
        {
            cameraTransform.Matrix=new Matrix(zoom,0,0,zoom,ox,oy);
            string label=(zoom*100).ToString("0",Inv)+"%";
            if(zoomLabel.Text!=label)zoomLabel.Text=label;
            double spacing=32*zoom;
            while(spacing<12)spacing*=2;
            while(spacing>48)spacing/=2;
            gridBrush.Viewbox=new Rect(0,0,spacing,spacing);
            gridBrush.Viewport=new Rect(ox%spacing,oy%spacing,spacing,spacing);
            if(gridMark.Brush==null)gridMark.Brush=Theme("GridLineBrush");
            bool detailChanged=detailZoom!=zoom;
            if(detailChanged)detailZoom=zoom;
            UpdateCulling(forceCull,detailChanged);
        }
        void UpdateCulling(bool force=false,bool detailChanged=false)
        {
            var visible=new Rect(-ox/zoom,-oy/zoom,Math.Max(1,canvas.ActualWidth)/zoom,Math.Max(1,canvas.ActualHeight)/zoom);
            // Overscan: most pan events only mutate the matrix and the grid brush.
            if(!force&&!detailChanged&&!cullWindow.IsEmpty&&cullWindow.Contains(visible))return;
            if(force||cullWindow.IsEmpty||!cullWindow.Contains(visible))
            {
                cullWindow=visible;
                cullWindow.Inflate(220/zoom,220/zoom);
            }
            foreach(var v in nodeViews.Values)CullNode(v,detailChanged);
            foreach(var v in wireViews.Values)CullWire(v,detailChanged);
        }
        void CullNode(NodeView v,bool detailChanged=false)
        {
            var bounds=new Rect(v.Node.X-16,v.Node.Y-16,NW+32,NH+32);
            bool shown=cullWindow.IntersectsWith(bounds);
            bool newlyShown=shown&&v.Root.Visibility!=Visibility.Visible;
            v.Root.Visibility=shown?Visibility.Visible:Visibility.Hidden;
            if(shown&&(detailChanged||newlyShown))UpdateNodeDetail(v);
        }
        void CullWire(WireView v,bool detailChanged=false)
        {
            bool shown=cullWindow.IntersectsWith(v.Bounds);
            bool newlyShown=shown&&v.Line.Visibility!=Visibility.Visible;
            v.Line.Visibility=v.Hit.Visibility=shown?Visibility.Visible:Visibility.Hidden;
            if(v.Label!=null)v.Label.Visibility=shown&&zoom>.48?Visibility.Visible:Visibility.Hidden;
            if(shown&&(detailChanged||newlyShown))UpdateWireDetail(v);
        }
        void UpdateNodeDetail(NodeView v)
        {
            double r=Math.Clamp(5.5*zoom,4,7)/zoom;
            foreach(var (port,dot,label) in v.Ports)
            {
                double x=port.Output?NW:0;
                dot.Width=dot.Height=2*r;dot.StrokeThickness=1.5/zoom;
                Canvas.SetLeft(dot,x-r);Canvas.SetTop(dot,port.Y-r);
                label.Visibility=zoom>.75?Visibility.Visible:Visibility.Hidden;
            }
        }
        void UpdateWireDetail(WireView v)
        {
            v.Hit.StrokeThickness=13/zoom;
            v.Line.StrokeThickness=(v.Wire==selectedWire?4:2)/zoom;
        }
        static StreamGeometry Curve(Point a,Point b)
        {
            double d=Math.Max(30,Math.Abs(b.X-a.X)*.45);
            var geometry=new StreamGeometry();
            using(var ctx=geometry.Open()){ctx.BeginFigure(a,false,false);ctx.BezierTo(new Point(a.X+d,a.Y),new Point(b.X-d,b.Y),b,true,false);}
            geometry.Freeze();return geometry;
        }
        void UpdateWireGeometry(WireView v)
        {
            Point a=WorldAt(v.From),b=WorldAt(v.To);
            double d=Math.Max(30,Math.Abs(b.X-a.X)*.45);
            // Path coordinates are local to the curve's control hull, including negative world positions.
            double minX=Math.Min(a.X,Math.Min(b.X,b.X-d))-60,minY=Math.Min(a.Y,b.Y)-60;
            double maxX=Math.Max(b.X,Math.Max(a.X,a.X+d))+60,maxY=Math.Max(a.Y,b.Y)+60;
            v.Bounds=new Rect(new Point(minX,minY),new Point(maxX,maxY));
            var geometry=Curve(new Point(a.X-minX,a.Y-minY),new Point(b.X-minX,b.Y-minY));
            v.Line.Data=v.Hit.Data=geometry;
            Canvas.SetLeft(v.Line,minX);Canvas.SetTop(v.Line,minY);
            Canvas.SetLeft(v.Hit,minX);Canvas.SetTop(v.Hit,minY);
            if(v.Label!=null){Canvas.SetLeft(v.Label,(a.X+b.X)/2-18);Canvas.SetTop(v.Label,(a.Y+b.Y)/2-12);}
        }
        void AddWire(SGWire w,Port a,Port b)
        {
            Brush brush=WireBrush(w.Kind);
            var line=new System.Windows.Shapes.Path{Stroke=brush,IsHitTestVisible=false};
            if(w.Kind==SGWireKind.Data)line.StrokeDashArray=new DoubleCollection{4,3};
            var hit=new System.Windows.Shapes.Path{Stroke=Brushes.Transparent,Cursor=Cursors.Hand};
            hit.MouseLeftButtonDown+=(_,e)=>{selected=null;selectedWire=w;Inspect();UpdateSelection();canvas.Focus();e.Handled=true;};
            var v=new WireView{Wire=w,From=a,To=b,Line=line,Hit=hit};
            wireLayer.Children.Add(line);wireLayer.Children.Add(hit);
            if(w.Kind!=SGWireKind.Execution||w.Port=="Pick")
            {
                v.Label=new Border{CornerRadius=new CornerRadius(3),Padding=new Thickness(3,1,3,1),Child=new TextBlock{Text=w.Rule,FontSize=10,Foreground=brush,MaxWidth=135,TextTrimming=TextTrimming.CharacterEllipsis},IsHitTestVisible=false};
                v.Label.SetResourceReference(Border.BackgroundProperty,"PanelBackgroundBrush");
                wireLayer.Children.Add(v.Label);
            }
            wireViews.Add(w,v);
            incidentWires[a.Node.Id].Add(v);incidentWires[b.Node.Id].Add(v);
            UpdateWireGeometry(v);UpdateWireDetail(v);
        }
        string Subtitle(SGNode n)=>SGPorts.State(n.Kind)||n.Kind==SGKind.PoolRef||n.Kind==SGKind.StateRef
            ?(session!=null&&session.State.TryGetValue(n.Key,out double v)?Number(v):n.Key+" · "+Number(n.Initial))
            :n.Kind==SGKind.Call?project.Graphs.FirstOrDefault(g=>g.Id==n.Target)?.Name??"Choose graph"
            :n.Kind==SGKind.Operation?n.Assignments.Replace(';',' '):n.Kind==SGKind.Branch||n.Kind==SGKind.Expression||n.Kind==SGKind.Chart?n.Formula:n.Notes;
        void AddNodeVisual(SGNode n)
        {
            Brush accent=SGPorts.State(n.Kind)||n.Kind==SGKind.PoolRef?Resource:SGPorts.Executable(n.Kind)?Exec:Data;
            var move=new TranslateTransform();
            var root=new Canvas{Width=NW,Height=NH,ClipToBounds=false,RenderTransform=move};
            var body=new Border{Width=NW,Height=NH,CornerRadius=new CornerRadius(6),Padding=new Thickness(12,7,12,4),Cursor=Cursors.SizeAll,ClipToBounds=true};
            body.SetResourceReference(Border.BackgroundProperty,"PanelBackgroundBrush");
            var sp=new StackPanel();body.Child=sp;
            sp.Children.Add(new TextBlock{Text=(n.Kind switch {SGKind.Event=>"▶ ",SGKind.Branch=>"◇ ",SGKind.Random=>"✳ ",SGKind.Pool or SGKind.PoolRef=>"◉ ",SGKind.Source=>"△ ",SGKind.Sink=>"▽ ",SGKind.Converter=>"⬢ ",SGKind.Call=>"▣ ",SGKind.Chart=>"▥ ",SGKind.Memory=>"▤ ",_=>"▪ "})+n.Kind.ToString().ToUpperInvariant(),FontSize=10,Foreground=accent,FontWeight=FontWeights.SemiBold});
            var name=new TextBlock{Text=n.Name,FontSize=15,FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis};
            name.SetResourceReference(TextBlock.ForegroundProperty,"TextBrush");sp.Children.Add(name);
            var subtitle=new TextBlock{Text=Subtitle(n),FontSize=10,TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(0,4,0,0)};
            subtitle.SetResourceReference(TextBlock.ForegroundProperty,"MutedTextBrush");sp.Children.Add(subtitle);
            var v=new NodeView{Node=n,Root=root,Body=body,Subtitle=subtitle,Move=move,Origin=new Point(n.X,n.Y)};
            body.ToolTip=n.Name+" · "+n.Kind;
            body.MouseLeftButtonDown+=(_,e)=>
            {
                if(e.ClickCount==2&&n.Kind==SGKind.Call&&project.Graphs.Any(g=>g.Id==n.Target)){EndGesture();Navigate(n.Target);e.Handled=true;return;}
                selected=n;selectedWire=null;anchor=e.GetPosition(canvas);sx=n.X;sy=n.Y;drag=true;dragChanged=false;
                canvas.Focus();canvas.CaptureMouse();Inspect();UpdateSelection();e.Handled=true;
            };
            Place(root,body,0,0);
            foreach(var port in Ports(n))
            {
                var dot=new Ellipse{Stroke=WireBrush(port.Kind),Cursor=Cursors.Cross,ToolTip=port.Kind+" · "+port.Name};
                if(port.Output)dot.Fill=WireBrush(port.Kind);else dot.SetResourceReference(Shape.FillProperty,"PanelBackgroundBrush");
                dot.MouseLeftButtonDown+=(_,e)=>{if(port.Output){pending=port;mouse=e.GetPosition(canvas);canvas.Focus();canvas.CaptureMouse();UpdatePreview();}e.Handled=true;};
                Place(root,dot,0,0);Panel.SetZIndex(dot,2);
                var lab=new TextBlock{Text=port.Name,FontSize=9,Foreground=WireBrush(port.Kind),IsHitTestVisible=false};
                Place(root,lab,port.Output?NW-50:7,port.Y+1);
                v.Ports.Add((port,dot,lab));
            }
            nodeViews.Add(n.Id,v);Place(nodeLayer,root,n.X,n.Y);UpdateNodeDetail(v);
        }
        void UpdateSelection()
        {
            foreach(var v in nodeViews.Values)
            {
                bool chosen=v.Node==selected,activeNode=session?.CurrentNode==v.Node.Id;
                v.Body.BorderThickness=new Thickness(chosen?2:1);
                if(chosen)v.Body.BorderBrush=Data;else if(activeNode)v.Body.BorderBrush=Resource;else v.Body.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");
                Panel.SetZIndex(v.Root,chosen?1:0);
            }
            foreach(var v in wireViews.Values)UpdateWireDetail(v);
        }
        void RefreshNodeStates()
        {
            foreach(var v in nodeViews.Values)v.Subtitle.Text=Subtitle(v.Node);
            UpdateSelection();
        }
        void MoveNodeVisual(SGNode n)
        {
            if(!nodeViews.TryGetValue(n.Id,out var v))return;
            v.Move.X=n.X-v.Origin.X;v.Move.Y=n.Y-v.Origin.Y;
            CullNode(v);
            foreach(var wire in incidentWires[n.Id]){UpdateWireGeometry(wire);CullWire(wire);}
            if(pending!=null)UpdatePreview();
        }
        void UpdatePreview()
        {
            if(pending==null){wirePreview.Visibility=Visibility.Collapsed;wirePreview.Data=null;return;}
            wirePreview.Data=Curve(At(pending),mouse);wirePreview.Stroke=WireBrush(pending.Kind);wirePreview.Visibility=Visibility.Visible;
        }
        // Structural changes only. Camera / pointer motion never enters this method.
        void Draw()
        {
            wireLayer.Children.Clear();nodeLayer.Children.Clear();nodeViews.Clear();wireViews.Clear();incidentWires.Clear();
            var nodes=graph.Nodes.ToDictionary(n=>n.Id);
            foreach(var n in graph.Nodes)incidentWires[n.Id]=new();
            foreach(var w in graph.Wires)
            {
                if(!nodes.TryGetValue(w.From,out var a)||!nodes.TryGetValue(w.To,out var b))continue;
                var pa=Ports(a).FirstOrDefault(p=>p.Output&&p.Kind==w.Kind&&(w.Kind!=SGWireKind.Execution||p.Name==w.Port));
                var pb=Ports(b).FirstOrDefault(p=>!p.Output&&p.Kind==w.Kind);
                if(pa!=null&&pb!=null)AddWire(w,pa,pb);
            }
            foreach(var n in graph.Nodes)AddNodeVisual(n);
            UpdateSelection();UpdateCamera(true);UpdatePreview();
        }
        void EndGesture()
        {
            if(dragChanged){dirty=true;title.Text=project.Name+" *";dragChanged=false;}
            pending=null;drag=panning=false;UpdatePreview();
            if(canvas.IsMouseCaptured)canvas.ReleaseMouseCapture();
        }
        void CanvasDown(object sender,MouseButtonEventArgs e)
        {
            if(e.ChangedButton==MouseButton.Middle){panning=true;anchor=e.GetPosition(canvas);sx=ox;sy=oy;canvas.CaptureMouse();e.Handled=true;}
            else if(e.ChangedButton==MouseButton.Left){selected=null;selectedWire=null;Inspect();UpdateSelection();canvas.Focus();}
            else if(e.ChangedButton==MouseButton.Right){var p=e.GetPosition(canvas);var menu=new ContextMenu{PlacementTarget=canvas,Placement=PlacementMode.MousePoint,Background=Theme("PanelBackgroundBrush"),Foreground=Theme("TextBrush")};foreach(var kind in Enum.GetValues<SGKind>()){var item=new MenuItem{Header="Add "+kind,Background=Theme("PanelBackgroundBrush"),Foreground=Theme("TextBrush")};item.Click+=(_,_)=>Add(kind,new Point((p.X-ox)/zoom,(p.Y-oy)/zoom));menu.Items.Add(item);}menu.IsOpen=true;e.Handled=true;}
        }
        void CanvasMove(object sender,MouseEventArgs e)
        {
            mouse=e.GetPosition(canvas);
            if(panning){ox=sx+mouse.X-anchor.X;oy=sy+mouse.Y-anchor.Y;UpdateCamera();}
            else if(drag&&selected!=null)
            {
                if(!dragChanged&&(mouse-anchor).Length>3){Snapshot();dragChanged=true;}
                if(dragChanged){selected.X=sx+(mouse.X-anchor.X)/zoom;selected.Y=sy+(mouse.Y-anchor.Y)/zoom;MoveNodeVisual(selected);}
            }
            else if(pending!=null)UpdatePreview();
        }
        void CanvasUp(object sender,MouseButtonEventArgs e)
        {
            if(pending!=null){var a=pending;Point p=e.GetPosition(canvas);var b=graph.Nodes.Where(n=>n!=a.Node).SelectMany(Ports).Where(b=>!b.Output&&b.Kind==a.Kind&&SGPorts.CanConnect(a.Node.Kind,b.Node.Kind,a.Kind,a.Name)).OrderBy(b=>(At(b)-p).Length).FirstOrDefault();if(b!=null&&(At(b)-p).Length<Math.Max(15,9*zoom)){
                if(!graph.Wires.Any(w=>w.From==a.Node.Id&&w.To==b.Node.Id&&w.Kind==a.Kind&&w.Port==a.Name)){Snapshot();if(a.Kind==SGWireKind.Execution&&a.Node.Kind!=SGKind.Random)graph.Wires.RemoveAll(w=>w.From==a.Node.Id&&w.Kind==a.Kind&&w.Port==a.Name);string rule="1";if(a.Kind==SGWireKind.Data){int i=1;while(graph.Wires.Any(w=>w.To==b.Node.Id&&w.Rule=="input"+i)||project.Graphs.SelectMany(g=>g.Nodes).Any(n=>n.Key=="input"+i))i++;rule="input"+i;}selectedWire=new(){From=a.Node.Id,To=b.Node.Id,Kind=a.Kind,Port=a.Name,Rule=rule};graph.Wires.Add(selectedWire);selected=null;Changed();Inspect();Draw();}
            }else Message("Drop onto a compatible input port.");}
            EndGesture();
        }
        SGCompiled Compile(){if(!int.TryParse(seed.Text,NumberStyles.Integer,Inv,out int s))throw new ArgumentException("Seed must be an integer.");project.Seed=s;return new SGCompiled(project);}
        void Validate(){try{var m=Compile();Message($"Valid · {m.Graphs.Count} graphs · {m.States.Count} shared states · {m.Charts.Count} metrics.");}catch(Exception ex){Message(ex.Message);}}
        public void Cancel(){debounce.Stop();active?.Cancel();active=null;}
        void Reset(){Cancel();session=null;result=null;batch=null;RenderTrace();RefreshNodeStates();DrawChart();Message("Simulation reset.");}
        void Step(){try{Cancel();batch=null;session??=new SGSession(Compile(),project.Seed,true,overrides);session.Step();result=session.Result();RenderTrace();RefreshNodeStates();DrawChart();Message(result.Status);}catch(Exception ex){Message(ex.Message);}}
        async void Run(){Cancel();session=null;batch=null;try{var m=Compile();var values=new Dictionary<string,double>(overrides);var c=new CancellationTokenSource();active=c;int rev=revision;Message("Running one agent…");var r=await Task.Run(()=>SGSimulation.Run(m,m.Project.Seed,true,c.Token,values),c.Token);if(active!=c||revision!=rev)return;result=r;RenderTrace();RefreshNodeStates();DrawChart();Message(r.Status);}catch(OperationCanceledException){}catch(Exception ex){Message(ex.Message);}}
        async void StartBatch(bool quick){Cancel();try{var m=Compile();int count=quick?100:int.Parse(runs.Text,Inv);if(count<1||count>10000)throw new ArgumentException("Agents: 1–10,000.");var values=new Dictionary<string,double>(overrides);var c=new CancellationTokenSource();active=c;int rev=revision;Message($"Simulating {count:N0} agents…");var b=await Task.Run(()=>SGSimulation.Batch(m,count,c.Token,values),c.Token);if(active!=c||revision!=rev)return;batch=b;DrawChart();Message($"Batch complete · {b.Finished}/{b.Runs} finished · {b.Success}/{b.Runs} successful.");}catch(OperationCanceledException){}catch(Exception ex){Message(ex.Message);}}
        void BuildParameters(){parameters.Children.Clear();parameters.Margin=new Thickness(6);parameters.Children.Add(Heading("Live parameters"));foreach(var n in project.Graphs.SelectMany(g=>g.Nodes).Where(n=>n.Kind==SGKind.Parameter&&double.IsFinite(n.Minimum)&&double.IsFinite(n.Maximum)&&n.Maximum>=n.Minimum)){double v=overrides.GetValueOrDefault(n.Key,n.Initial);var label=Small(n.Name+" · "+Number(v));parameters.Children.Add(label);var slider=new Slider{Minimum=n.Minimum,Maximum=n.Maximum,Value=Math.Clamp(v,n.Minimum,n.Maximum),IsEnabled=n.Maximum>n.Minimum,Margin=new Thickness(0,0,0,5),SmallChange=(n.Maximum-n.Minimum)/100};slider.ValueChanged+=(_,_)=>{overrides[n.Key]=slider.Value;label.Text=n.Name+" · "+Number(slider.Value);session=null;result=null;batch=null;DrawChart();debounce.Stop();debounce.Start();};parameters.Children.Add(slider);}
            string old=metric.SelectedItem as string??"";var all=project.Graphs.SelectMany(g=>g.Nodes).Where(n=>n.Kind==SGKind.Chart).Select(n=>n.Name).ToArray();metric.ItemsSource=all;metric.SelectedIndex=Array.IndexOf(all,old)>=0?Array.IndexOf(all,old):all.Length>0?0:-1;}
        void RenderTrace(){log.ItemsSource=result?.Trace.Select(t=>$"{t.Step:0000}  {t.Graph}  ·  {t.Node}  |  {t.Detail}").ToArray();if(log.Items.Count>0)log.ScrollIntoView(log.Items[log.Items.Count-1]);stateText.Text=result==null?"Run or step the graph to inspect shared state.":string.Join("\n",result.State.OrderBy(k=>k.Key).Select(k=>k.Key+"   "+Number(k.Value)));}
        void ToggleDashboard(){dashboardRow.Height=dashboardRow.Height.Value>60?new GridLength(45):new GridLength(230);}
        void DrawChart()
        {
            chart.Children.Clear();string? name=metric.SelectedItem as string;summary.Text="";if(name==null)return;double w=chart.ActualWidth,h=chart.ActualHeight;if(w<80||h<50)return;
            void Label(string t,double x,double y,Brush fg){var b=new TextBlock{Text=t,FontSize=10,Foreground=fg};Canvas.SetLeft(b,x);Canvas.SetTop(b,y);chart.Children.Add(b);}
            void Line(double x1,double y1,double x2,double y2,Brush b){chart.Children.Add(new Line{X1=x1,Y1=y1,X2=x2,Y2=y2,Stroke=b,StrokeThickness=1});}
            double left=52,right=w-15,top=16,bottom=h-22;var muted=Theme("MutedTextBrush");
            if(batch!=null&&batch.Distributions.TryGetValue(name,out var values)&&values.Length>0)
            {
                var s=batch.Metrics[name];summary.Text=$"{100.0*batch.Success/batch.Runs:0.0}% success · mean {Number(s.Mean)} · P10 {Number(s.P10)} · P50 {Number(s.Median)} · P90 {Number(s.P90)}";
                double[]? prior=baseline!=null&&baseline.Distributions.TryGetValue(name,out var old)?old:null;
                double min=prior==null?values[0]:Math.Min(values[0],prior[0]),max=prior==null?values[^1]:Math.Max(values[^1],prior[^1]);if(max<=min)max=min+1;
                for(int i=0;i<=4;i++){double y=bottom-(bottom-top)*i/4;Line(left,y,right,y,Theme("GridLineBrush"));Label((i*25)+"%",8,y-7,muted);}
                void Cdf(double[] a,Brush brush){var p=new Polyline{Stroke=brush,StrokeThickness=2};p.Points.Add(new(left,bottom));for(int i=0;i<a.Length;i++){if(i%Math.Max(1,a.Length/500)!=0&&i!=a.Length-1)continue;p.Points.Add(new(left+(a[i]-min)/(max-min)*(right-left),bottom-(i+1d)/a.Length*(bottom-top)));}p.Points.Add(new(right,top));chart.Children.Add(p);}
                if(prior!=null)Cdf(prior,Exec);Cdf(values,Resource);Label(Number(min),left,bottom+4,muted);Label(Number(max),Math.Max(left,right-44),bottom+4,muted);if(prior!=null)Label("Baseline (amber)",left,0,Exec);return;
            }
            if(result!=null&&result.Series.TryGetValue(name,out var series)&&series.Any(double.IsFinite))
            {
                summary.Text=$"{result.Status} · {result.Steps} steps · final {Number(result.Metrics.GetValueOrDefault(name))}";var finite=series.Where(double.IsFinite).ToArray();double min=finite.Min(),max=finite.Max();if(max<=min)max=min+1;for(int i=0;i<=4;i++){double y=bottom-(bottom-top)*i/4;Line(left,y,right,y,Theme("GridLineBrush"));Label(Number(min+(max-min)*i/4),2,y-7,muted);}
                var p=new Polyline{Stroke=Resource,StrokeThickness=2};for(int i=0;i<series.Count;i++)if(double.IsFinite(series[i]))p.Points.Add(new(left+(right-left)*i/Math.Max(1,series.Count-1),bottom-(bottom-top)*(series[i]-min)/(max-min)));chart.Children.Add(p);Label("0",left,bottom+4,muted);Label(result.Steps+" steps",Math.Max(left,right-65),bottom+4,muted);return;
            }
            Label("Run a graph or change a parameter to sample a distribution.",12,16,muted);
        }
    }
}
