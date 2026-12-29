using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace GraphCalculator
{
    public partial class MainWindow
    {
        private readonly DispatcherTimer _economyTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
        private readonly DispatcherTimer _economyVisualTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
        private readonly Stopwatch _economyClock = Stopwatch.StartNew();
        private double _economyLastClock;
        private double _economyTime;
        private double _economyHistoryAccumulator;
        private bool _economyPlaying;
        private EconomyNode? _selectedEconomyNode;
        private EconomyLink? _selectedEconomyLink;
        private readonly List<EconomyHistoryPoint> _economyHistory = [];
        private readonly Dictionary<Guid, double> _economyLastFlowRates = [];
        private readonly List<EconomyFlowVisualPulse> _economyVisualPulses = [];
        private readonly Dictionary<Guid, double> _economyVisualPendingAmount = [];
        private readonly Dictionary<Guid, double> _economyVisualLastSpawn = [];
        private readonly HashSet<Guid> _economyHistoryVisibleSeries = [];
        private bool _economyHistorySelectionTouched;
        private bool _updatingEconomyHistorySelector;
        private bool _updatingEconomyInspector;
        private bool _updatingEconomySimulation;
        private readonly Dictionary<Guid, EconomyDeterministicRandom> _economyLinkRandoms = [];
        private readonly Dictionary<Guid, double> _economyNextActivation = [];
        private readonly List<EconomyPendingTransfer> _economyPendingTransfers = [];
        private Dictionary<string, double>? _lastOptimizationValues;

        private static readonly HashSet<string> EconomyReservedVariables = new(StringComparer.OrdinalIgnoreCase)
        {
            "t", "time", "dt", "source", "target", "sourcecap", "targetcap", "rand", "gauss", "run", "cohort"
        };

        // Visual packets are deliberately separate from the simulation state. A packet is born only
        // after a real transfer was accepted, then it gets enough screen-time to actually be readable.
        private sealed class EconomyFlowVisualPulse
        {
            public required Guid LinkId { get; init; }
            public required double StartedAt { get; init; }
            public required double Duration { get; init; }
            public required bool UsesSimulationTime { get; init; }
            public required double Amount { get; init; }
            public required int PacketCount { get; init; }
        }

        private void InitializeEconomyDesigner()
        {
            EconomyNodes.CollectionChanged += EconomyNodes_CollectionChanged;
            EconomyLinks.CollectionChanged += EconomyLinks_CollectionChanged;
            EconomyParameters.CollectionChanged += EconomyParameters_CollectionChanged;
            _economyTimer.Tick += EconomyTimer_Tick;
            _economyVisualTimer.Tick += EconomyVisualTimer_Tick;
            _economyVisualTimer.Start();
            EconomyScenarioComboBox.ItemsSource = EconomyScenarios;
            EconomyCohortComboBox.ItemsSource = EconomyCohorts;
            EconomyTargetNodeComboBox.ItemsSource = EconomyNodes;
            EconomyTargetsListBox.ItemsSource = EconomyTargets;
            SyncEconomyHistorySeriesSelector();
            UpdateEconomyInspector();
        }

        private void EconomyNodes_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null) foreach (EconomyNode n in e.OldItems) n.PropertyChanged -= EconomyNode_PropertyChanged;
            if (e.NewItems != null) foreach (EconomyNode n in e.NewItems) n.PropertyChanged += EconomyNode_PropertyChanged;
            SyncEconomyHistorySeriesSelector();
            if (!_updatingEconomySimulation) MarkWorkspaceEdit();
            RenderEconomyDiagram();
            RenderEconomyChart();
        }

        private void EconomyLinks_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null) foreach (EconomyLink link in e.OldItems) link.PropertyChanged -= EconomyLink_PropertyChanged;
            if (e.NewItems != null)
            {
                foreach (EconomyLink link in e.NewItems)
                {
                    link.PropertyChanged += EconomyLink_PropertyChanged;
                    CompileEconomyLink(link);
                }
            }
            SyncEconomyParameters();
            if (!_updatingEconomySimulation) MarkWorkspaceEdit();
            RenderEconomyDiagram();
        }

        private void EconomyParameters_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null) foreach (EconomyParameter p in e.OldItems) p.PropertyChanged -= EconomyParameter_PropertyChanged;
            if (e.NewItems != null) foreach (EconomyParameter p in e.NewItems) p.PropertyChanged += EconomyParameter_PropertyChanged;
        }

        private void EconomyNode_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_updatingEconomySimulation) return;
            if (sender is EconomyNode moving && _economyDragOrigins.ContainsKey(moving) && (e.PropertyName is nameof(EconomyNode.X) or nameof(EconomyNode.Y))) return;

            if (sender is EconomyNode renamed && e.PropertyName == nameof(EconomyNode.Name))
            {
                foreach (EconomyTarget target in EconomyTargets.Where(t => t.NodeId == renamed.Id))
                    target.NodeName = renamed.Name;
                EconomyTargetsListBox?.Items.Refresh();
            }

            MarkWorkspaceEdit();
            if (_workspaceMode == WorkspaceMode.EconomyDesigner) RenderEconomyDiagram();
        }

        private void EconomyLink_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_updatingEconomySimulation) return;
            if (sender is EconomyLink link && e.PropertyName is nameof(EconomyLink.RateExpression) or nameof(EconomyLink.ConditionExpression))
            {
                CompileEconomyLink(link);
                SyncEconomyParameters();
            }
            if (sender is EconomyLink scheduled && e.PropertyName is nameof(EconomyLink.Interval) or nameof(EconomyLink.StartTime))
                _economyNextActivation[scheduled.Id] = Math.Max(_economyTime, scheduled.StartTime);
            if (_workspaceMode == WorkspaceMode.EconomyDesigner) RenderEconomyDiagram();
        }

        private void EconomyParameter_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_workspaceMode == WorkspaceMode.EconomyDesigner) UpdateEconomyDiagnostics();
        }

        private void EconomyAddSourceButton_Click(object sender, RoutedEventArgs e) => AddEconomyNode(EconomyNodeKind.Source);
        private void EconomyAddEventButton_Click(object sender, RoutedEventArgs e) => AddEconomyNode(EconomyNodeKind.Event);
        private void EconomyAddPoolButton_Click(object sender, RoutedEventArgs e) => AddEconomyNode(EconomyNodeKind.Pool);
        private void EconomyAddGateButton_Click(object sender, RoutedEventArgs e) => AddEconomyNode(EconomyNodeKind.Gate);
        private void EconomyAddQueueButton_Click(object sender, RoutedEventArgs e) => AddEconomyNode(EconomyNodeKind.Queue);
        private void EconomyAddRegisterButton_Click(object sender, RoutedEventArgs e) => AddEconomyNode(EconomyNodeKind.Register);
        private void EconomyAddConverterButton_Click(object sender, RoutedEventArgs e) => AddEconomyNode(EconomyNodeKind.Converter);
        private void EconomyAddActionButton_Click_Compat(object sender, RoutedEventArgs e) => AddEconomyNode(EconomyNodeKind.Action);
        private void EconomyAddSinkButton_Click(object sender, RoutedEventArgs e) => AddEconomyNode(EconomyNodeKind.Sink);

        private void AddEconomyNode(EconomyNodeKind kind, Point? at = null)
        {
            int n = EconomyNodes.Count + 1;
            Point position = FindEconomyNodePlacement(at ?? _economyCamera.ToWorld(EconomyScreenCenter));
            var node = new EconomyNode
            {
                Kind = kind,
                Name = kind switch
                {
                    EconomyNodeKind.Source => $"Source {n}",
                    EconomyNodeKind.Event => $"Event {n}",
                    EconomyNodeKind.Pool => $"Pool {n}",
                    EconomyNodeKind.Gate => $"Gate {n}",
                    EconomyNodeKind.Queue => $"Queue {n}",
                    EconomyNodeKind.Register => $"Register {n}",
                    EconomyNodeKind.Converter => $"Converter {n}",
                    EconomyNodeKind.Action => $"Action {n}",
                    EconomyNodeKind.Sink => $"Sink {n}",
                    _ => $"Node {n}"
                },
                Resource = kind == EconomyNodeKind.Register ? "Value" : (kind == EconomyNodeKind.Action ? "Action" : "Resource"),
                X = position.X,
                Y = position.Y,
                InitialAmount = kind is EconomyNodeKind.Pool or EconomyNodeKind.Register ? 100 : 0,
                Amount = kind is EconomyNodeKind.Pool or EconomyNodeKind.Register ? 100 : 0,
                Capacity = EconomyNode.StoresAmount(kind)
                    ? (kind == EconomyNodeKind.Gate ? 1e12 : 1000)
                    : double.PositiveInfinity
            };
            EconomyNodes.Add(node);
            SelectEconomyNode(node);
            MarkProjectDirty();
        }

        private void EconomyDeleteNodeButton_Click(object sender, RoutedEventArgs e)
        {
            var ids = _economySelectedNodeIds.Count > 0
                ? _economySelectedNodeIds.ToHashSet()
                : (_selectedEconomyNode != null ? new HashSet<Guid> { _selectedEconomyNode.Id } : new HashSet<Guid>());
            if (ids.Count == 0) return;

            foreach (EconomyLink link in EconomyLinks.Where(l => ids.Contains(l.SourceId) || ids.Contains(l.TargetId)).ToList())
                EconomyLinks.Remove(link);
            foreach (EconomyNode node in EconomyNodes.Where(n => ids.Contains(n.Id)).ToList())
                EconomyNodes.Remove(node);

            foreach (EconomyRecipe recipe in EconomyRecipes.Where(r => ids.Contains(r.ConverterNodeId)).ToList())
                EconomyRecipes.Remove(recipe);

            _economySelectedNodeIds.Clear();
            _selectedEconomyNode = null;
            _selectedEconomyLink = null;
            EconomyLinksListBox.SelectedItem = null;
            UpdateEconomyInspector();
            RenderEconomyDiagram();
            MarkWorkspaceEdit();
        }

        private void EconomyDeleteFlowButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEconomyLink == null) return;
            EconomyLinks.Remove(_selectedEconomyLink);
            _selectedEconomyLink = null;
            EconomyLinksListBox.SelectedItem = null;
            UpdateEconomyInspector();
        }

        private const double EconomyNodeWidth = 136;
        private const double EconomyNodeHeight = 80;
        private const string EconomyCanvasInstructions = "Drag a port to connect · drag nodes to move · wheel to zoom · middle-drag or drag empty space to pan · right-click to add";
        private readonly EconomyGraphCamera _economyCamera = new();
        private readonly Dictionary<EconomyNode, Point> _economyDragOrigins = [];
        private EconomyPort? _economyWireStart;
        private Point _economyWirePointer;
        private EconomyNode? _economyWireHover;
        private bool _economyWireHoverWrongPort;
        private Point _economyGestureStart;
        private Point _economyPanStart;
        private bool _economyPanning;
        private bool _economyNodeMoved;
        private bool _economyFitPending = true;
        private bool _economyFitQueued;
        private readonly MatrixTransform _economyViewTransform = new();
        private readonly GeometryDrawing _economyGridMark = new() { Geometry = new EllipseGeometry(new Point(1,1), .85, .85) };
        private DrawingBrush? _economyGridBrush;
        private readonly Dictionary<Guid,List<UIElement>> _economyLinkVisuals = new();
        private readonly Dictionary<Guid,List<(UIElement Visual,TranslateTransform Move)>> _economyNodeVisuals = new();
        private System.Windows.Shapes.Path? _economyPreviewPath;
        private bool _economyGestureRenderQueued;
        private bool EconomyGraphVisible => _workspaceMode == WorkspaceMode.EconomyDesigner && (_systemsDesigner == null || !_showSystemsGraph);
        private sealed record EconomyPort(EconomyNode Node, bool Output);

        private Point EconomyScreenCenter => new(EconomyViewport.ActualWidth / 2, EconomyViewport.ActualHeight / 2);
        private Point EconomyNodePortPoint(EconomyNode node, bool output) =>
            new(node.X + (output ? EconomyNodeWidth : 0), node.Y + EconomyNodeHeight / 2);

        private void UpdateEconomyCamera()
        {
            if (EconomyCanvas == null || EconomyGridLayer == null || EconomyZoomText == null) return;
            double z = _economyCamera.Zoom;
            Point offset = _economyCamera.Offset;
            if (!ReferenceEquals(EconomyCanvas.RenderTransform, _economyViewTransform)) EconomyCanvas.RenderTransform = _economyViewTransform;
            _economyViewTransform.Matrix = new Matrix(z, 0, 0, z, offset.X, offset.Y);
            EconomyZoomText.Text = $"{z:P0}";
            // Adapt the world grid instead of painting thousands of lines or scaling the UI overlays.
            double spacing = 24 * z;
            while (spacing < 15) spacing *= 2;
            while (spacing > 48) spacing /= 2;
            _economyGridMark.Brush = ThemeBrush("GridLineBrush", Brushes.LightGray);
            if (_economyGridBrush == null)
            {
                _economyGridBrush = new DrawingBrush(_economyGridMark)
                {
                    TileMode = TileMode.Tile, Stretch = Stretch.None,
                    ViewboxUnits = BrushMappingMode.Absolute, ViewportUnits = BrushMappingMode.Absolute
                };
                EconomyGridLayer.Background = _economyGridBrush;
            }
            _economyGridBrush.Viewbox = new Rect(0, 0, spacing, spacing);
            _economyGridBrush.Viewport = new Rect(offset.X % spacing, offset.Y % spacing, spacing, spacing);
        }

        private void QueueEconomyFit()
        {
            _economyFitPending = true;
            if (_economyFitQueued) return;
            _economyFitQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                _economyFitQueued = false;
                if (_economyFitPending && EconomyViewport.IsVisible) FitEconomyGraph();
            }));
        }

        private void FitEconomyGraph()
        {
            if (EconomyViewport.ActualWidth < 10 || EconomyViewport.ActualHeight < 10) return;
            Rect bounds = Rect.Empty;
            foreach (EconomyNode node in EconomyNodes.Where(n => !IsEconomyNodeHidden(n)))
                if (double.IsFinite(node.X) && double.IsFinite(node.Y))
                    bounds.Union(new Rect(node.X, node.Y, EconomyNodeWidth, EconomyNodeHeight));
            foreach (EconomySubsystem group in EconomySubsystems.Where(g => g.IsCollapsed))
            {
                var members = EconomyNodes.Where(n => n.SubsystemId == group.Id && double.IsFinite(n.X) && double.IsFinite(n.Y)).ToList();
                if (members.Count > 0) bounds.Union(new Rect(members.Min(n => n.X), members.Min(n => n.Y), 160, 64));
            }
            // Include the control polygon of reverse/parallel wires as well as the nodes.
            foreach (EconomyLink link in EconomyLinks)
            {
                EconomyNode? source = EconomyNodes.FirstOrDefault(n => n.Id == link.SourceId);
                EconomyNode? target = EconomyNodes.FirstOrDefault(n => n.Id == link.TargetId);
                if (source == null || target == null || EconomyLinkIsInternalToCollapsedSubsystem(source, target)) continue;
                EconomyWireCurve wire = EconomyWireFor(link, source, target);
                foreach (Point p in new[] { wire.Start, wire.ControlA, wire.ControlB, wire.End })
                    if (double.IsFinite(p.X) && double.IsFinite(p.Y)) bounds.Union(p);
            }
            _economyCamera.Fit(bounds, new Size(EconomyViewport.ActualWidth, EconomyViewport.ActualHeight));
            _economyFitPending = false;
            UpdateEconomyCamera();
            RenderEconomyDiagram();
        }

        private void EconomyViewport_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!IsLoaded || _workspaceMode != WorkspaceMode.EconomyDesigner) return;
            if (_economyFitPending) QueueEconomyFit();
            else { UpdateEconomyCamera(); RenderEconomyDiagram(); }
        }

        private void ZoomEconomy(double factor, Point anchor)
        {
            if (EconomyGestureActive) return;
            _economyFitPending = false;
            double previous = _economyCamera.Zoom;
            _economyCamera.ZoomAt(factor, anchor);
            UpdateEconomyCamera();
            if ((previous < .55) != (_economyCamera.Zoom < .55)) RenderEconomyDiagram();
            else UpdateEconomyZoomDetails();
        }
        private void EconomyZoomIn_Click(object sender, RoutedEventArgs e) => ZoomEconomy(1.2, EconomyScreenCenter);
        private void EconomyZoomOut_Click(object sender, RoutedEventArgs e) => ZoomEconomy(1 / 1.2, EconomyScreenCenter);
        private void EconomyFit_Click(object sender, RoutedEventArgs e) { FinishEconomyGesture(false); FitEconomyGraph(); }
        private void EconomyZoomReset_Click(object sender, RoutedEventArgs e) => ZoomEconomy(1 / _economyCamera.Zoom, EconomyScreenCenter);
        private void EconomyViewport_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            ZoomEconomy(Math.Pow(1.15, e.Delta / 120.0), e.GetPosition(EconomyViewport));
            e.Handled = true;
        }

        private bool EconomyGestureActive => _economyPanning || _economyDragOrigins.Count != 0 || _economyWireStart != null;

        private EconomyPort? FindEconomyPort(Point world, bool? output = null)
        {
            // Keep ports easy to grab even when far zoomed out. Choose the closest visible port.
            double radius = Math.Max(9, 10 / _economyCamera.Zoom);
            double closest = radius * radius;
            EconomyPort? found = null;
            foreach (EconomyNode node in EconomyNodes.Reverse().Where(n => !IsEconomyNodeHidden(n)))
            {
                foreach (bool isOutput in new[] { false, true })
                {
                    if (output.HasValue && output.Value != isOutput) continue;
                    if (isOutput ? !EconomyGraphCamera.CanOutput(node) : !EconomyGraphCamera.CanInput(node)) continue;
                    double distance = (world - EconomyNodePortPoint(node, isOutput)).LengthSquared;
                    if (distance < closest) { closest = distance; found = new EconomyPort(node, isOutput); }
                }
            }
            return found;
        }

        private EconomyNode? EconomyNodeAt(Point world) => EconomyNodes.Reverse().FirstOrDefault(n =>
            !IsEconomyNodeHidden(n) && new Rect(n.X, n.Y, EconomyNodeWidth, EconomyNodeHeight).Contains(world));

        private static object? EconomyVisualTag(object source)
        {
            for (DependencyObject? current = source as DependencyObject; current != null;
                 current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
                if (current is FrameworkElement element && element.Tag is EconomyNode or EconomyLink or EconomySubsystem)
                    return element.Tag;
            return null;
        }

        private void EconomyViewport_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left && e.ChangedButton != MouseButton.Middle) return;
            if (EconomyGestureActive) { e.Handled = true; return; }
            e.Handled = true;
            Point screen = e.GetPosition(EconomyViewport);
            Point world = _economyCamera.ToWorld(screen);
            object? tag = EconomyVisualTag(e.OriginalSource);
            bool pan = e.ChangedButton == MouseButton.Middle || Keyboard.IsKeyDown(Key.Space);
            EconomyPort? port = pan ? null : FindEconomyPort(world);
            EconomyViewport.Focus();
            _economyFitPending = false;
            _economyGestureStart = screen;
            if (pan)
            {
                BeginEconomyPan();
            }
            else if (port != null)
            {
                _economyWireStart = port;
                _economyWirePointer = world;
                _economyWireHover = null;
                _economyWireHoverWrongPort = false;
                EconomyConnectHintText.Text = $"{port.Node.Name} · drag to a compatible {(port.Output ? "input" : "output")}. Esc cancels.";
                EconomyViewport.Cursor = Cursors.Cross;
            }
            else if (tag is EconomySubsystem group)
            {
                EconomySubsystemsListBox.SelectedItem = group;
                if (e.ClickCount == 2)
                {
                    group.IsCollapsed = false;
                    MarkWorkspaceEdit(); MarkProjectDirty();
                }
                EconomyConnectHintText.Text = $"{group.Name} · double-click to expand.";
            }
            else if (tag is EconomyNode node)
            {
                bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
                if (ctrl)
                {
                    if (!_economySelectedNodeIds.Add(node.Id)) _economySelectedNodeIds.Remove(node.Id);
                }
                else if (!_economySelectedNodeIds.Contains(node.Id))
                {
                    _economySelectedNodeIds.Clear();
                    _economySelectedNodeIds.Add(node.Id);
                }
                _selectedEconomyNode = _economySelectedNodeIds.Contains(node.Id) ? node : EconomyNodes.FirstOrDefault(n => _economySelectedNodeIds.Contains(n.Id));
                _selectedEconomyLink = null;
                EconomyLinksListBox.SelectedItem = null;
                UpdateEconomyInspector();
                if (!ctrl)
                {
                    foreach (EconomyNode selected in EconomyNodes.Where(n => _economySelectedNodeIds.Contains(n.Id) && !IsEconomyNodeHidden(n)))
                        _economyDragOrigins[selected] = new Point(selected.X, selected.Y);
                    _economyNodeMoved = false;
                    EconomyViewport.Cursor = Cursors.SizeAll;
                }
            }
            else if (tag is EconomyLink link)
            {
                _economySelectedNodeIds.Clear();
                _selectedEconomyNode = null;
                _selectedEconomyLink = link;
                EconomyLinksListBox.SelectedItem = link;
                UpdateEconomyInspector();
            }
            else
            {
                _economySelectedNodeIds.Clear();
                _selectedEconomyNode = null;
                _selectedEconomyLink = null;
                EconomyLinksListBox.SelectedItem = null;
                UpdateEconomyInspector();
                BeginEconomyPan();
            }
            if (EconomyGestureActive && !EconomyViewport.CaptureMouse()) FinishEconomyGesture(false);
            RenderEconomyDiagram();
        }

        private void BeginEconomyPan()
        {
            _economyPanning = true;
            _economyPanStart = _economyCamera.Offset;
            EconomyViewport.Cursor = Cursors.ScrollAll;
        }

        private bool EconomyWireIsValid(EconomyNode? other) => _economyWireStart is EconomyPort start && other != null &&
            !_economyWireHoverWrongPort && EconomyNodes.Contains(start.Node) && EconomyNodes.Contains(other) && !IsEconomyNodeHidden(start.Node) && !IsEconomyNodeHidden(other) &&
            (start.Output ? EconomyGraphCamera.CanConnect(start.Node, other) : EconomyGraphCamera.CanConnect(other, start.Node));

        private void UpdateEconomyWireTarget(Point world)
        {
            _economyWirePointer = world;
            if (_economyWireStart == null) return;
            EconomyPort? port = FindEconomyPort(world);
            _economyWireHoverWrongPort = port != null && port.Output == _economyWireStart.Output;
            _economyWireHover = port?.Node ?? EconomyNodeAt(world);
            EconomyViewport.Cursor = _economyWireHover == null ? Cursors.Cross : EconomyWireIsValid(_economyWireHover) ? Cursors.Hand : Cursors.No;
        }

        private void EconomyViewport_MouseMove(object sender, MouseEventArgs e)
        {
            Point screen = e.GetPosition(EconomyViewport);
            Point world = _economyCamera.ToWorld(screen);
            if (_economyPanning)
            {
                if (e.LeftButton != MouseButtonState.Pressed && e.MiddleButton != MouseButtonState.Pressed) { FinishEconomyGesture(false); return; }
                _economyCamera.PanTo(_economyPanStart + (screen - _economyGestureStart));
                UpdateEconomyCamera();
            }
            else if (_economyWireStart != null)
            {
                if (e.LeftButton != MouseButtonState.Pressed) { FinishEconomyGesture(false); return; }
                UpdateEconomyWireTarget(world);
                RequestEconomyGestureRender();
            }
            else if (_economyDragOrigins.Count > 0)
            {
                if (e.LeftButton != MouseButtonState.Pressed) { FinishEconomyGesture(false); return; }
                Vector delta = (screen - _economyGestureStart) / _economyCamera.Zoom;
                if (!_economyNodeMoved && (screen - _economyGestureStart).LengthSquared < 9) return;
                _economyNodeMoved = true;
                foreach (var pair in _economyDragOrigins)
                {
                    pair.Key.X = pair.Value.X + delta.X;
                    pair.Key.Y = pair.Value.Y + delta.Y;
                }
                RequestEconomyGestureRender();
            }
            else
            {
                EconomyViewport.Cursor = FindEconomyPort(world) != null ? Cursors.Cross : Cursors.Arrow;
            }
        }

        private void EconomyViewport_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Right && !EconomyGestureActive)
            {
                OpenEconomyCanvasMenu(_economyCamera.ToWorld(e.GetPosition(EconomyViewport)));
                e.Handled = true;
                return;
            }
            if (!EconomyGestureActive || (e.ChangedButton != MouseButton.Left && e.ChangedButton != MouseButton.Middle)) return;
            if (_economyWireStart != null) UpdateEconomyWireTarget(_economyCamera.ToWorld(e.GetPosition(EconomyViewport)));
            FinishEconomyGesture(e.ChangedButton == MouseButton.Left);
            e.Handled = true;
        }

        private void FinishEconomyGesture(bool connect, bool restoreNodes = false)
        {
            EconomyPort? start = _economyWireStart;
            EconomyNode? other = _economyWireHover;
            bool valid = connect && EconomyWireIsValid(other);
            bool moved = _economyNodeMoved;
            if (restoreNodes)
                foreach (var pair in _economyDragOrigins) { pair.Key.X = pair.Value.X; pair.Key.Y = pair.Value.Y; }
            _economyWireStart = null;
            _economyWireHover = null;
            _economyWireHoverWrongPort = false;
            _economyPanning = false;
            _economyDragOrigins.Clear();
            _economyNodeMoved = false;
            if (EconomyViewport == null) return;
            if (EconomyViewport.IsMouseCaptured) EconomyViewport.ReleaseMouseCapture();
            EconomyViewport.Cursor = Cursors.Arrow;
            if (moved && !restoreNodes) { MarkWorkspaceEdit(); MarkProjectDirty(); }
            if (valid && start != null && other != null)
            {
                EconomyNode origin = start.Output ? start.Node : other;
                EconomyNode destination = start.Output ? other : start.Node;
                _economySelectedNodeIds.Clear();
                _selectedEconomyNode = null;
                AddEconomyLink(origin, destination, "1", 1);
                MarkProjectDirty();
                EconomyConnectHintText.Text = $"{origin.Name} → {destination.Name} · edit the selected flow's rate and rules.";
            }
            else if (start != null)
                EconomyConnectHintText.Text = connect && other != null
                    ? "Not connected: choose a different, compatible input/output."
                    : EconomyCanvasInstructions;
            RenderEconomyDiagram();
        }

        private void EconomyViewport_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (EconomyGestureActive && !EconomyViewport.IsMouseCaptured) FinishEconomyGesture(false);
        }

        private void EconomyViewport_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && EconomyGestureActive) { FinishEconomyGesture(false, restoreNodes: true); e.Handled = true; }
            else if (e.Key == Key.F && !EconomyGestureActive && Keyboard.Modifiers == ModifierKeys.None) { FitEconomyGraph(); e.Handled = true; }
            else if (e.Key == Key.Delete && !EconomyGestureActive)
            {
                if (_selectedEconomyLink != null) EconomyDeleteFlowButton_Click(this, new RoutedEventArgs());
                else EconomyDeleteNodeButton_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }

        private void OpenEconomyCanvasMenu(Point world)
        {
            var menu = new ContextMenu
            {
                PlacementTarget = EconomyViewport,
                Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
                Style = (Style)FindResource(typeof(ContextMenu))
            };
            foreach (string key in new[] { "PanelBackgroundBrush", "TextBrush", "MutedTextBrush", "BorderBrush",
                "HoverBackgroundBrush", "SelectedBackgroundBrush", "DisabledTextBrush" })
                menu.Resources[key] = Resources[key];
            menu.Resources[typeof(MenuItem)] = FindResource(typeof(MenuItem));
            menu.Resources[typeof(Separator)] = FindResource("EconomyMenuSeparatorStyle");
            foreach (EconomyNodeKind kind in Enum.GetValues<EconomyNodeKind>())
            {
                var item = new MenuItem { Header = $"Add {kind}" };
                item.Click += (_, _) => AddEconomyNode(kind, world);
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            var fit = new MenuItem { Header = "Fit all (F)" };
            fit.Click += (_, _) => FitEconomyGraph();
            menu.Items.Add(fit);
            menu.IsOpen = true;
        }

        private Point FindEconomyNodePlacement(Point near)
        {
            Point first = new(near.X - EconomyNodeWidth / 2, near.Y - EconomyNodeHeight / 2);
            for (int ring = 0; ring < 15; ring++)
                for (int y = -ring; y <= ring; y++)
                    for (int x = -ring; x <= ring; x++)
                    {
                        if (Math.Max(Math.Abs(x), Math.Abs(y)) != ring) continue;
                        Point p = first + new Vector(x * 164, y * 108);
                        var candidate = new Rect(p.X - 8, p.Y - 8, EconomyNodeWidth + 16, EconomyNodeHeight + 16);
                        if (!EconomyNodes.Any(n => new Rect(n.X, n.Y, EconomyNodeWidth, EconomyNodeHeight).IntersectsWith(candidate))) return p;
                    }
            return first;
        }

        private void EconomyChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderEconomyChart();

        private void SelectEconomyNode(EconomyNode node)
        {
            _economySelectedNodeIds.Clear();
            _economySelectedNodeIds.Add(node.Id);
            _selectedEconomyNode = node;
            _selectedEconomyLink = null;
            EconomyLinksListBox.SelectedItem = null;
            UpdateEconomyInspector();
            RenderEconomyDiagram();
        }

        private void EconomyLinksListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _selectedEconomyLink = EconomyLinksListBox.SelectedItem as EconomyLink;
            if (_selectedEconomyLink != null) { _selectedEconomyNode = null; _economySelectedNodeIds.Clear(); }
            UpdateEconomyInspector();
            RenderEconomyDiagram();
        }

        private void EconomyNodeInspector_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_updatingEconomyInspector || _selectedEconomyNode == null) return;
            _selectedEconomyNode.Name = string.IsNullOrWhiteSpace(EconomyNodeNameTextBox.Text) ? _selectedEconomyNode.Name : EconomyNodeNameTextBox.Text.Trim();
            _selectedEconomyNode.Resource = EconomyNodeResourceTextBox.Text;
            _selectedEconomyNode.Notes = EconomyNodeNotesTextBox.Text;
            if (_selectedEconomyNode.IsStorage)
            {
                if (TryEconomyDouble(EconomyNodeInitialTextBox.Text, out double initial)) _selectedEconomyNode.InitialAmount = Math.Max(0, initial);
                if (TryEconomyDouble(EconomyNodeCapacityTextBox.Text, out double cap)) _selectedEconomyNode.Capacity = Math.Max(0.0001, cap);
            }
            RenderEconomyDiagram();
        }
        private void EconomyRateTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_updatingEconomyInspector || _selectedEconomyLink == null) return;
            _selectedEconomyLink.RateExpression = EconomyRateTextBox.Text;
            CompileEconomyLink(_selectedEconomyLink);
            SyncEconomyParameters();
            EconomyFlowStatusText.Text = _selectedEconomyLink.Status;
        }

        private void EconomyFlowInspector_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_updatingEconomyInspector || _selectedEconomyLink == null) return;
            _selectedEconomyLink.Label = EconomyFlowLabelTextBox.Text?.Trim() ?? string.Empty;
            _selectedEconomyLink.ConditionExpression = string.IsNullOrWhiteSpace(EconomyConditionTextBox.Text) ? "1" : EconomyConditionTextBox.Text;
            if (TryEconomyDouble(EconomyEfficiencyTextBox.Text, out double efficiency)) _selectedEconomyLink.Efficiency = Math.Clamp(efficiency, 0, 100);
            if (TryEconomyDouble(EconomyChanceTextBox.Text, out double chance)) _selectedEconomyLink.Chance = Math.Clamp(chance, 0, 1);
            if (TryEconomyDouble(EconomyIntervalTextBox.Text, out double interval)) _selectedEconomyLink.Interval = Math.Max(0, interval);
            if (TryEconomyDouble(EconomyDelayTextBox.Text, out double delay)) _selectedEconomyLink.Delay = Math.Max(0, delay);
            if (TryEconomyDouble(EconomyStartTextBox.Text, out double start)) _selectedEconomyLink.StartTime = Math.Max(0, start);
            if (string.IsNullOrWhiteSpace(EconomyEndTextBox.Text) || EconomyEndTextBox.Text.Trim() == "0") _selectedEconomyLink.EndTime = double.PositiveInfinity;
            else if (TryEconomyDouble(EconomyEndTextBox.Text, out double end)) _selectedEconomyLink.EndTime = Math.Max(_selectedEconomyLink.StartTime, end);
            CompileEconomyLink(_selectedEconomyLink);
            SyncEconomyParameters();
            RenderEconomyDiagram();
        }
        private void EconomyFlowEnabledCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_updatingEconomyInspector || _selectedEconomyLink == null) return;
            _selectedEconomyLink.IsEnabled = EconomyFlowEnabledCheckBox.IsChecked == true;
        }

        private void UpdateEconomyInspector()
        {
            if (EconomyNodeNameTextBox == null) return;
            _updatingEconomyInspector = true;
            try
            {
                if (_selectedEconomyNode != null)
                {
                    EconomyNodeNameTextBox.Text = _selectedEconomyNode.Name;
                    EconomyNodeResourceTextBox.Text = _selectedEconomyNode.Resource;
                    EconomyNodeNotesTextBox.Text = _selectedEconomyNode.Notes;
                    EconomyNodeInitialTextBox.Text = NumberFormatting.Format(_selectedEconomyNode.InitialAmount);
                    EconomyNodeCapacityTextBox.Text = double.IsFinite(_selectedEconomyNode.Capacity) ? NumberFormatting.Format(_selectedEconomyNode.Capacity) : "∞";
                    EconomyNodeInitialTextBox.IsEnabled = _selectedEconomyNode.IsStorage;
                    EconomyNodeCapacityTextBox.IsEnabled = _selectedEconomyNode.IsStorage;
                    EconomyNodeKindHelpText.Text = EconomyNodeKindHelp(_selectedEconomyNode.Kind);
                }
                else
                {
                    EconomyNodeNameTextBox.Text = string.Empty;
                    EconomyNodeResourceTextBox.Text = string.Empty;
                    EconomyNodeNotesTextBox.Text = string.Empty;
                    EconomyNodeInitialTextBox.Text = string.Empty;
                    EconomyNodeCapacityTextBox.Text = string.Empty;
                    EconomyNodeInitialTextBox.IsEnabled = EconomyNodeCapacityTextBox.IsEnabled = false;
                    EconomyNodeKindHelpText.Text = "Select a node to see what role it plays in the simulation.";
                }

                if (_selectedEconomyLink != null)
                {
                    EconomyFlowLabelTextBox.Text = _selectedEconomyLink.Label;
                    EconomyRateTextBox.Text = _selectedEconomyLink.RateExpression;
                    EconomyConditionTextBox.Text = _selectedEconomyLink.ConditionExpression;
                    EconomyEfficiencyTextBox.Text = NumberFormatting.Format(_selectedEconomyLink.Efficiency);
                    EconomyChanceTextBox.Text = NumberFormatting.Format(_selectedEconomyLink.Chance);
                    EconomyIntervalTextBox.Text = NumberFormatting.Format(_selectedEconomyLink.Interval);
                    EconomyDelayTextBox.Text = NumberFormatting.Format(_selectedEconomyLink.Delay);
                    EconomyStartTextBox.Text = NumberFormatting.Format(_selectedEconomyLink.StartTime);
                    EconomyEndTextBox.Text = double.IsFinite(_selectedEconomyLink.EndTime) ? NumberFormatting.Format(_selectedEconomyLink.EndTime) : string.Empty;
                    EconomyFlowEnabledCheckBox.IsChecked = _selectedEconomyLink.IsEnabled;
                    EconomyFlowStatusText.Text = _selectedEconomyLink.Status;
                }
                else
                {
                    EconomyFlowLabelTextBox.Text = string.Empty;
                    EconomyRateTextBox.Text = string.Empty;
                    EconomyConditionTextBox.Text = string.Empty;
                    EconomyEfficiencyTextBox.Text = string.Empty;
                    EconomyChanceTextBox.Text = string.Empty;
                    EconomyIntervalTextBox.Text = string.Empty;
                    EconomyDelayTextBox.Text = string.Empty;
                    EconomyStartTextBox.Text = string.Empty;
                    EconomyEndTextBox.Text = string.Empty;
                    EconomyFlowEnabledCheckBox.IsChecked = false;
                    EconomyFlowStatusText.Text = string.Empty;
                }
            }
            finally { _updatingEconomyInspector = false; }
        }
        private static string EconomyNodeKindHelp(EconomyNodeKind kind) => kind switch
        {
            EconomyNodeKind.Source => "Source: creates the named resource. Its outgoing flow expressions decide how much is generated.",
            EconomyNodeKind.Event => "Event: source-like, but intended for scheduled, chance-based or limited-time output. Configure timing on its outgoing flows.",
            EconomyNodeKind.Pool => "Pool: stores a resource between 0 and its capacity. Most wallets, inventories and stockpiles are Pools.",
            EconomyNodeKind.Gate => "Gate: routing buffer. Use conditions/chances on its outgoing flows to branch the same resource into different paths.",
            EconomyNodeKind.Queue => "Queue: aggregate holding buffer for paced release. Put interval/delay rules on its outgoing flows; it is not a per-item FIFO queue.",
            EconomyNodeKind.Register => "Register: numeric state stored like a Pool. Useful for reputation, pressure, counters or other abstract values that influence formulas.",
            EconomyNodeKind.Converter => "Converter: processing/storage stage for changing one resource into another. It can also own an atomic multi-resource recipe.",
            EconomyNodeKind.Action => "Action: a player or designer-triggered operation. Trigger it manually or drive it from replay/debug workflows; its outgoing flows execute only when queued.",
            EconomyNodeKind.Sink => "Sink: consumes the named resource and records how much has been spent or destroyed.",
            _ => string.Empty
        };

        private EconomyLink AddEconomyLink(EconomyNode source, EconomyNode target, string rate, double efficiency)
        {
            var link = new EconomyLink { SourceId = source.Id, TargetId = target.Id, RateExpression = rate, Efficiency = efficiency };
            EconomyLinks.Add(link);
            _selectedEconomyLink = link;
            EconomyLinksListBox.SelectedItem = link;
            UpdateEconomyInspector();
            return link;
        }

        private void CompileEconomyLink(EconomyLink link)
        {
            try
            {
                link.CompiledRate = CalculatorEngine.Compile(ExpandSharedAssets(string.IsNullOrWhiteSpace(link.RateExpression) ? "0" : link.RateExpression));
                link.CompiledCondition = CalculatorEngine.Compile(ExpandSharedAssets(string.IsNullOrWhiteSpace(link.ConditionExpression) ? "1" : link.ConditionExpression));
                link.Status = "Ready";
            }
            catch (Exception ex)
            {
                link.CompiledRate = null;
                link.CompiledCondition = null;
                link.Status = "Error: " + ex.Message;
            }
        }
        private void SyncEconomyParameters()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (EconomyLink link in EconomyLinks)
            {
                foreach (CalculatorEngine.CompiledExpression? compiled in new[] { link.CompiledRate, link.CompiledCondition })
                {
                    if (compiled == null) continue;
                    foreach (string name in compiled.Variables)
                        if (!EconomyReservedVariables.Contains(name)) names.Add(name);
                }
            }

            for (int i = EconomyParameters.Count - 1; i >= 0; i--)
                if (!names.Contains(EconomyParameters[i].Name)) EconomyParameters.RemoveAt(i);

            foreach (string name in names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (EconomyParameters.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                var parameter = new EconomyParameter(name);
                (double min, double max, double value) = name.ToLowerInvariant() switch
                {
                    "price" or "cost" or "upgradecost" => (0, 5000, 100),
                    "income" or "baseincome" or "reward" => (0, 500, 10),
                    "spend" or "basespend" or "craftcost" => (0, 500, 8),
                    "orerate" or "smeltrate" or "transfercap" => (0, 100, 12),
                    "saverate" or "spendrate" => (0, 100, 15),
                    "savetarget" or "surplusthreshold" => (0, 1000, 100),
                    "growth" or "inflation" or "dropchance" => (0, 1, 0.05),
                    "players" or "playercount" => (1, 100000, 1000),
                    _ => (0, 10, 1)
                };
                parameter.Minimum = min; parameter.Maximum = max; parameter.Value = value;
                EconomyParameters.Add(parameter);
            }
        }
        private EconomyDeterministicRandom GetEconomyLinkRandom(Guid linkId)
        {
            if (_economyLinkRandoms.TryGetValue(linkId, out EconomyDeterministicRandom? random)) return random;
            random = new EconomyDeterministicRandom(EconomyDeterministicRandom.DeriveSeed(ReadEconomySeed(), linkId));
            _economyLinkRandoms[linkId] = random;
            return random;
        }

        private void ResetEconomyRandomStreams()
        {
            _economyLinkRandoms.Clear();
        }

        private Dictionary<string, double> BuildEconomyVariables(EconomyNode source, EconomyNode target, double dt, double time, EconomyDeterministicRandom random)
        {
            var vars = EconomyParameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
            vars["t"] = vars["time"] = time;
            vars["dt"] = dt;
            vars["source"] = EconomyAvailable(source);
            vars["target"] = EconomyAvailable(target);
            vars["sourcecap"] = double.IsFinite(source.Capacity) ? EconomyGranularity.Whole(source.Capacity, EconomyMinimumUnit(source.Resource)) : 1e12;
            vars["targetcap"] = double.IsFinite(target.Capacity) ? EconomyGranularity.Whole(target.Capacity, EconomyMinimumUnit(target.Resource)) : 1e12;
            vars["rand"] = random.NextDouble();
            vars["gauss"] = random.NextNormal();
            vars["run"] = 0;
            vars["cohort"] = EconomyCohortComboBox.SelectedIndex < 0 ? 0 : EconomyCohortComboBox.SelectedIndex;
            return vars;
        }
        private void EconomyPlayButton_Click(object sender, RoutedEventArgs e)
        {
            _economyPlaying = true;
            _economyLastClock = _economyClock.Elapsed.TotalSeconds;
            _economyTimer.Start();
        }

        private void EconomyPauseButton_Click(object sender, RoutedEventArgs e)
        {
            _economyPlaying = false;
            _economyTimer.Stop();
        }

        private void EconomyStepButton_Click(object sender, RoutedEventArgs e)
        {
            EconomyPauseButton_Click(sender, e);
            EconomySimulationStep(ReadEconomyDt());
        }

        private void EconomyResetButton_Click(object sender, RoutedEventArgs e) => ResetEconomySimulation();

        private void EconomyVisualTimer_Tick(object? sender, EventArgs e)
        {
            if (_economyPlaying || !EconomyGraphVisible || !IsLoaded || EconomyGestureActive) return;
            double now = _economyClock.Elapsed.TotalSeconds;
            bool animateImmediate = _economyVisualPulses.Any(p => !p.UsesSimulationTime);
            _economyVisualPulses.RemoveAll(p => EconomyPulseProgress(p, now) > 1.25);
            if (animateImmediate) RenderEconomyDiagram();
        }

        private double EconomyPulseProgress(EconomyFlowVisualPulse pulse, double realNow)
        {
            double elapsed = pulse.UsesSimulationTime ? _economyTime - pulse.StartedAt : realNow - pulse.StartedAt;
            return elapsed / Math.Max(0.05, pulse.Duration);
        }

        private void EconomyTimer_Tick(object? sender, EventArgs e)
        {
            if (!_economyPlaying) return;
            double now = _economyClock.Elapsed.TotalSeconds;
            double realDt = Math.Clamp(now - _economyLastClock, 0, 0.12);
            _economyLastClock = now;
            double speed = TryEconomyDouble(EconomySpeedTextBox.Text, out double s) ? Math.Clamp(s, 0.05, 20) : 1;
            double remaining = realDt * speed;
            double fixedStep = ReadEconomyDt();
            int guard = 0;
            while (remaining > 1e-8 && guard++ < 50)
            {
                double step = Math.Min(fixedStep, remaining);
                EconomySimulationStep(step, render: false);
                remaining -= step;
            }
            RenderEconomyDiagram();
            RenderEconomyChart();
            UpdateEconomyDiagnostics();
        }

        private double ReadEconomyDt() => TryEconomyDouble(EconomyDtTextBox.Text, out double dt) ? Math.Clamp(dt, 0.001, 5) : 0.1;

        private long ReadEconomySeed() => long.TryParse(EconomySeedTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seed) ? seed : 1337;
        private void ResetEconomySimulation()
        {
            _economyPlaying = false;
            _economyTimer.Stop();
            _economyTime = 0;
            _economyHistoryAccumulator = 0;
            _economyHistory.Clear();
            _economyLastFlowRates.Clear();
            _economyVisualPulses.Clear();
            _economyVisualPendingAmount.Clear();
            _economyVisualLastSpawn.Clear();
            _economyPendingTransfers.Clear();
            _economyNextActivation.Clear();
            ResetEconomyRandomStreams();
            foreach (EconomyLink link in EconomyLinks) { _economyNextActivation[link.Id] = Math.Max(0, link.StartTime); link.FractionalDemand = 0; }
            foreach (EconomyRecipe recipe in EconomyRecipes) recipe.FractionalDemand = 0;
            foreach (EconomyNode node in EconomyNodes)
                node.Amount = node.IsStorage ? Math.Clamp(node.InitialAmount, 0, node.Capacity) : 0;
            RecordEconomyHistory();
            RenderEconomyDiagram();
            RenderEconomyChart();
            UpdateEconomyDiagnostics();
        }
        private void EconomySimulationStep(double dt, bool render = true)
        {
            if (dt <= 0 || EconomyNodes.Count == 0) return;
            _updatingEconomySimulation = true;
            try
            {
                var nodes = EconomyNodes.ToDictionary(n => n.Id);
                double stepEnd = _economyTime + dt;

                DeliverLivePendingThrough(_economyTime, dt, nodes);
                ProcessEconomyRecipes(dt);

                var snapshot = EconomyNodes.ToDictionary(n => n.Id, n => n.Amount);
                var proposals = new List<(EconomyLink link, EconomyNode source, EconomyNode target, double requested, double dueTime)>();
                var requestedByLink = new Dictionary<Guid, double>();

                foreach (EconomyLink link in EconomyLinks.Where(l => l.IsEnabled && l.CompiledRate != null && l.CompiledCondition != null))
                {
                    if (!nodes.TryGetValue(link.SourceId, out EconomyNode? source) || !nodes.TryGetValue(link.TargetId, out EconomyNode? target)) continue;
                    if (source.Kind == EconomyNodeKind.Action && !source.ActionQueued) continue;
                    if (stepEnd + 1e-9 < link.StartTime) continue;
                    if (double.IsFinite(link.EndTime) && _economyTime >= link.EndTime - 1e-9) continue;

                    EconomyDeterministicRandom random = GetEconomyLinkRandom(link.Id);

                    void EvaluateActivation(double eventTime, double span)
                    {
                        try
                        {
                            Dictionary<string, double> vars = BuildEconomyVariables(source, target, span, eventTime, random);
                            vars["source"] = EconomyGranularity.Whole(snapshot[source.Id], EconomyMinimumUnit(source.Resource));
                            vars["target"] = EconomyGranularity.Whole(snapshot[target.Id], EconomyMinimumUnit(target.Resource));

                            double condition = link.CompiledCondition!.Evaluate(vars);
                            if (!double.IsFinite(condition) || condition <= 0)
                            {
                                if (ReferenceEquals(link, _selectedEconomyLink) || _economyBreakpointLinkId == link.Id)
                                    RecordEconomyDebug(link, 0, 0, 0, "blocked by condition", condition, double.NaN, conditionPassed: false, chancePassed: true);
                                return;
                            }
                            double chanceRoll = link.Chance < 1 ? random.NextDouble() : double.NaN;
                            if (link.Chance < 1 && chanceRoll > link.Chance)
                            {
                                if (ReferenceEquals(link, _selectedEconomyLink) || _economyBreakpointLinkId == link.Id)
                                    RecordEconomyDebug(link, 0, 0, 0, "chance roll missed", condition, chanceRoll, conditionPassed: true, chancePassed: false);
                                return;
                            }

                            vars["rand"] = random.NextDouble();
                            vars["gauss"] = random.NextNormal();
                            double rate = link.CompiledRate!.Evaluate(vars);
                            if (!double.IsFinite(rate) || rate <= 0) return;

                            double requested = rate * span;
                            proposals.Add((link, source, target, requested, eventTime + link.Delay));
                            requestedByLink[link.Id] = requestedByLink.GetValueOrDefault(link.Id) + requested;
                        }
                        catch (Exception ex)
                        {
                            link.Status = "Runtime: " + ex.Message;
                        }
                    }

                    if (link.Interval > 1e-9)
                    {
                        if (!_economyNextActivation.TryGetValue(link.Id, out double next)) next = Math.Max(0, link.StartTime);
                        int activationGuard = 0;
                        while (next <= stepEnd + 1e-9 && activationGuard++ < 100000)
                        {
                            double activationTime = next;
                            next += link.Interval;
                            if (activationTime < _economyTime - 1e-9 || activationTime + 1e-9 < link.StartTime) continue;
                            if (double.IsFinite(link.EndTime) && activationTime >= link.EndTime - 1e-9) break;
                            EvaluateActivation(activationTime, link.Interval);
                        }
                        _economyNextActivation[link.Id] = next;
                    }
                    else
                    {
                        double activeStart = Math.Max(_economyTime, link.StartTime);
                        double activeEnd = double.IsFinite(link.EndTime) ? Math.Min(stepEnd, link.EndTime) : stepEnd;
                        double span = activeEnd - activeStart;
                        if (span > 1e-12) EvaluateActivation(activeStart, span);
                    }

                    if (requestedByLink.TryGetValue(link.Id, out double requestedThisStep))
                    {
                        double effectiveRate = requestedThisStep / Math.Max(dt, 1e-12);
                        _economyLastFlowRates[link.Id] = effectiveRate;
                        link.Status = link.Delay > 0
                            ? $"{NumberFormatting.FormatCompact(effectiveRate)} / s · +{NumberFormatting.Format(link.Delay)}s"
                            : $"{NumberFormatting.FormatCompact(effectiveRate)} / s";
                    }
                    else if (!link.Status.StartsWith("Runtime:", StringComparison.Ordinal))
                    {
                        _economyLastFlowRates[link.Id] = 0;
                        link.Status = "Idle";
                    }
                }

                // Scarce storage is shared proportionally. Canvas order must never become a hidden priority system.
                foreach (var group in proposals.Where(p => p.source.IsStorage).GroupBy(p => p.source.Id))
                {
                    double total = group.Sum(p => p.requested);
                    double available = EconomyGranularity.Whole(snapshot[group.Key], EconomyMinimumUnit(group.First().source.Resource));
                    if (total <= available || total <= 1e-12) continue;
                    double scale = available / total;
                    for (int i = 0; i < proposals.Count; i++)
                        if (proposals[i].source.Id == group.Key)
                        {
                            var p = proposals[i];
                            proposals[i] = (p.link, p.source, p.target, p.requested * scale, p.dueTime);
                        }
                }

                foreach (var group in proposals.Where(p => p.link.Delay <= 1e-9 && p.target.IsStorage).GroupBy(p => p.target.Id))
                {
                    double room = Math.Max(0, group.First().target.Capacity - snapshot[group.Key]);
                    double delivered = group.Sum(p => p.requested * p.link.Efficiency);
                    if (delivered <= room || delivered <= 1e-12) continue;
                    double scale = room / delivered;
                    for (int i = 0; i < proposals.Count; i++)
                        if (proposals[i].target.Id == group.Key && proposals[i].link.Delay <= 1e-9)
                        {
                            var p = proposals[i];
                            proposals[i] = (p.link, p.source, p.target, p.requested * scale, p.dueTime);
                        }
                }

                var intents = proposals.Select(p => new EconomyTransferIntent(p.link.Id, p.source.Id, p.target.Id,
                    p.requested, p.link.Efficiency, p.source.IsStorage, p.link.Delay <= 1e-9 && p.target.IsStorage,
                    EconomyMinimumUnit(p.source.Resource))).ToList();
                if (intents.Any(p => p.MinimumUnit > 0))
                {
                    var carries = EconomyLinks.ToDictionary(l => l.Id, l => l.FractionalDemand);
                    double[] accepted = EconomyGranularity.Settle(intents, snapshot, EconomyNodes.ToDictionary(n => n.Id, n => n.Capacity), carries, EconomyGranularity.Rotation(stepEnd));
                    for (int i = 0; i < proposals.Count; i++)
                    {
                        var p = proposals[i];
                        proposals[i] = (p.link, p.source, p.target, accepted[i], p.dueTime);
                    }
                    foreach (EconomyLink link in EconomyLinks) link.FractionalDemand = carries.GetValueOrDefault(link.Id);
                }

                foreach (EconomyLink link in EconomyLinks.Where(l => l.IsEnabled))
                {
                    if (!requestedByLink.TryGetValue(link.Id, out double rawRequested)) continue;
                    double actualRequested = proposals.Where(p => p.link.Id == link.Id).Sum(p => p.requested);
                    double rawRate = rawRequested / Math.Max(dt, 1e-12);
                    double actualRate = actualRequested / Math.Max(dt, 1e-12);
                    _economyLastFlowRates[link.Id] = actualRate;
                    string limited = actualRate + 1e-9 < rawRate ? $" · limited from {NumberFormatting.FormatCompact(rawRate)}/s" : string.Empty;
                    string delay = link.Delay > 0 ? $" · +{NumberFormatting.Format(link.Delay)}s" : string.Empty;
                    link.Status = $"{NumberFormatting.FormatCompact(actualRate)} / s{limited}{delay}";
                }

                foreach (var group in proposals.GroupBy(p => p.link.Id))
                {
                    EconomyLink flow = group.First().link;
                    double moved = group.Sum(p => p.requested);
                    if (moved > 1e-10)
                    {
                        RegisterEconomyVisualTransfer(flow, moved);
                        double raw = requestedByLink.GetValueOrDefault(flow.Id);
                        RecordEconomyDebug(flow, raw, moved, moved * flow.Efficiency, moved + 1e-9 < raw ? "limited by availability/capacity" : "accepted");
                    }
                }

                var delta = EconomyNodes.ToDictionary(n => n.Id, _ => 0.0);
                foreach (var p in proposals)
                {
                    double taken = p.requested;
                    if (taken <= 0) continue;
                    double delivered = taken * p.link.Efficiency;
                    if (p.source.IsStorage) delta[p.source.Id] -= taken;
                    else if (p.source.IsGenerator) delta[p.source.Id] += taken;

                    if (p.link.Delay > 1e-9)
                    {
                        _economyPendingTransfers.Add(new EconomyPendingTransfer(p.link.Id, p.target.Id, p.dueTime, delivered));
                    }
                    else if (p.target.IsStorage) delta[p.target.Id] += delivered;
                    else if (p.target.Kind == EconomyNodeKind.Sink) delta[p.target.Id] += delivered;
                }

                foreach (EconomyNode node in EconomyNodes)
                {
                    if (node.IsStorage)
                        node.Amount = Math.Clamp(snapshot[node.Id] + delta[node.Id], 0, node.Capacity);
                    else
                        node.Amount = Math.Max(0, snapshot[node.Id] + delta[node.Id]);
                }

                foreach (EconomyNode action in EconomyNodes.Where(n => n.Kind == EconomyNodeKind.Action)) action.ActionQueued = false;
                DeliverLivePendingThrough(stepEnd, dt, nodes);
                _economyTime = stepEnd;
                _economyHistoryAccumulator += dt;
                if (_economyHistoryAccumulator >= 0.08)
                {
                    _economyHistoryAccumulator = 0;
                    RecordEconomyHistory();
                }
            }
            finally
            {
                _updatingEconomySimulation = false;
            }

            if (render)
            {
                RenderEconomyDiagram();
                RenderEconomyChart();
                UpdateEconomyDiagnostics();
            }
        }

        private void DeliverLivePendingThrough(double throughTime, double retryStep, IReadOnlyDictionary<Guid, EconomyNode> nodes)
        {
            for (int i = _economyPendingTransfers.Count - 1; i >= 0; i--)
            {
                EconomyPendingTransfer transfer = _economyPendingTransfers[i];
                if (transfer.DueTime > throughTime + 1e-9) continue;
                if (!nodes.TryGetValue(transfer.TargetId, out EconomyNode? target)) { _economyPendingTransfers.RemoveAt(i); continue; }

                double left = transfer.Amount;
                if (target.IsStorage)
                {
                    double room = Math.Max(0, target.Capacity - target.Amount);
                    double delivered = Math.Min(room, left);
                    target.Amount += delivered;
                    left -= delivered;
                    if (left > 1e-10)
                    {
                        _economyPendingTransfers[i] = transfer with
                        {
                            DueTime = throughTime + Math.Max(0.001, retryStep),
                            Amount = left
                        };
                        continue;
                    }
                }
                else if (target.Kind == EconomyNodeKind.Sink)
                {
                    target.Amount += left;
                }
                _economyPendingTransfers.RemoveAt(i);
            }
        }
        private void RecordEconomyHistory()
        {
            _economyHistory.Add(new EconomyHistoryPoint(_economyTime, EconomyNodes.ToDictionary(n => n.Id, n => n.Amount)));
            if (_economyHistory.Count > 1600) _economyHistory.RemoveRange(0, _economyHistory.Count - 1600);
        }

        private Point EconomyLinkEndpoint(EconomyNode node, EconomyNode other, bool output)
        {
            if (!IsEconomyNodeHidden(node)) return EconomyNodePortPoint(node, output);
            List<EconomyNode> members = EconomyNodes.Where(n => n.SubsystemId == node.SubsystemId).ToList();
            HashSet<Guid> ids = members.Select(n => n.Id).ToHashSet();
            var resources = (output
                ? EconomyLinks.Where(l => ids.Contains(l.SourceId) && !ids.Contains(l.TargetId)).Select(l => EconomyNodes.FirstOrDefault(n => n.Id == l.TargetId)?.Resource)
                : EconomyLinks.Where(l => ids.Contains(l.TargetId) && !ids.Contains(l.SourceId)).Select(l => EconomyNodes.FirstOrDefault(n => n.Id == l.SourceId)?.Resource))
                .Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int index = Math.Max(0, resources.FindIndex(r => string.Equals(r, other.Resource, StringComparison.OrdinalIgnoreCase)));
            return new Point(members.Min(n => n.X) + (output ? 160 : 0), members.Min(n => n.Y) + 21.5 + index * 13);
        }

        private EconomyWireCurve EconomyWireFor(EconomyLink link, EconomyNode source, EconomyNode target)
        {
            var parallel = EconomyLinks.Where(l => l.SourceId == source.Id && l.TargetId == target.Id).ToList();
            double lane = (parallel.IndexOf(link) - (parallel.Count - 1) / 2.0) * 34;
            return EconomyWireCurve.Create(EconomyLinkEndpoint(source, target, true), EconomyLinkEndpoint(target, source, false), lane);
        }

        // Semantic symbols are separate from resource colours. At overview zoom the
        // symbol becomes the main visual, while the card retains its ports and hit area.
        private static readonly IReadOnlyDictionary<EconomyNodeKind, Geometry> EconomyNodeSymbols =
            new Dictionary<EconomyNodeKind, Geometry>
            {
                [EconomyNodeKind.Source] = EconomySymbol("M 12,1 A 11,11 0 1 1 12,23 A 11,11 0 1 1 12,1 Z M 12,6 L 12,18 M 6,12 L 18,12"),
                [EconomyNodeKind.Event] = EconomySymbol("M 13,1 L 3,14 L 10,14 L 8,23 L 21,9 L 14,9 Z"),
                [EconomyNodeKind.Pool] = EconomySymbol("M 2,6 A 10,4 0 0 1 22,6 L 22,18 A 10,4 0 0 1 2,18 Z M 2,6 A 10,4 0 0 0 22,6 M 2,14 A 10,4 0 0 0 22,14"),
                [EconomyNodeKind.Gate] = EconomySymbol("M 12,1 L 23,12 L 12,23 L 1,12 Z M 12,7 L 12,17 M 7,12 L 17,12"),
                [EconomyNodeKind.Queue] = EconomySymbol("M 2,3 H 22 V 7 H 2 Z M 2,10 H 22 V 14 H 2 Z M 2,17 H 22 V 21 H 2 Z"),
                [EconomyNodeKind.Register] = EconomySymbol("M 4,1 H 15 L 21,7 V 23 H 4 Z M 15,1 V 7 H 21 M 8,12 H 17 M 8,17 H 17"),
                [EconomyNodeKind.Converter] = EconomySymbol("M 2,7 H 21 M 16,2 L 21,7 L 16,12 M 22,17 H 3 M 8,12 L 3,17 L 8,22"),
                [EconomyNodeKind.Action] = EconomySymbol("M 6,2 H 18 L 23,12 L 18,22 H 6 L 1,12 Z M 9,7 L 17,12 L 9,17 Z"),
                [EconomyNodeKind.Sink] = EconomySymbol("M 3,3 H 21 L 15,12 V 18 L 9,21 V 12 Z")
            };

        private static Geometry EconomySymbol(string path)
        {
            Geometry geometry = Geometry.Parse(path);
            geometry.Freeze();
            return geometry;
        }

        private static System.Windows.Shapes.Path CreateEconomyNodeSymbol(EconomyNodeKind kind, Brush brush, double size) => new()
        {
            Data = EconomyNodeSymbols.TryGetValue(kind, out Geometry? geometry) ? geometry : EconomyNodeSymbols[EconomyNodeKind.Pool],
            Width = size, Height = size, Stretch = Stretch.Uniform,
            Stroke = brush, StrokeThickness = size >= 40 ? 2.4 : 1.65,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };

        private string FormatEconomyAmount(double value, string resource)
        {
            double unit = EconomyMinimumUnit(resource);
            double whole = EconomyGranularity.Whole(value, unit);
            int decimals = 3;
            if (unit > 0)
            {
                decimals = 0;
                while (decimals < 9 && Math.Abs(unit * Math.Pow(10, decimals) - Math.Round(unit * Math.Pow(10, decimals))) > 1e-7) decimals++;
            }
            return NumberFormatting.FormatCompact(whole, decimals);
        }

        private void RenderEconomyDiagram()
        {
            if (!IsLoaded || EconomyCanvas == null || !EconomyGraphVisible) return;
            if (_economyFitPending && EconomyViewport.IsVisible) QueueEconomyFit();
            EconomyCanvas.Children.Clear();
            _economyNodeVisuals.Clear(); _economyLinkVisuals.Clear(); _economyPreviewPath = null;
            RenderEconomyResourceLegend();
            DrawEconomySubsystemFrames();
            double zoom = _economyCamera.Zoom;
            var foreground = ThemeBrush("TextBrush", Brushes.Black);
            var muted = ThemeBrush("MutedTextBrush", Brushes.DimGray);
            EconomyEmptyCanvasText.Visibility = EconomyNodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var nodes = EconomyNodes.ToDictionary(n=>n.Id);
            foreach (EconomyLink link in EconomyLinks) RenderEconomyLink(link,nodes,foreground,zoom);

            foreach (EconomyNode node in EconomyNodes)
            {
                if (IsEconomyNodeHidden(node)) continue;
                Brush kindBrush = EconomyVisuals.KindBrush(node.Kind);
                Brush resourceBrush = EconomyResourceBrush(node.Resource);
                string caption = node.Kind switch
                {
                    EconomyNodeKind.Source => "Generated",
                    EconomyNodeKind.Event => "Event output",
                    EconomyNodeKind.Sink => "Consumed",
                    EconomyNodeKind.Gate => "Buffer",
                    EconomyNodeKind.Queue => "Queued",
                    EconomyNodeKind.Register => "Value",
                    EconomyNodeKind.Action => node.ActionQueued ? "Queued" : "Idle",
                    _ => "Stored"
                };
                string amount = node.Kind == EconomyNodeKind.Action ? caption : double.IsFinite(node.Capacity)
                    ? $"{FormatEconomyAmount(node.Amount, node.Resource)} / {FormatEconomyAmount(node.Capacity, node.Resource)}"
                    : FormatEconomyAmount(node.Amount, node.Resource);
                double unit = EconomyMinimumUnit(node.Resource);
                double credit = Math.Max(0, node.Amount - EconomyAvailable(node));
                string accrued = unit > 0 && credit > 1e-10 ? $"\nAccrued credit (not yet spendable): {NumberFormatting.FormatCompact(credit, 6)}" : string.Empty;
                bool selected = ReferenceEquals(node, _selectedEconomyNode) || _economySelectedNodeIds.Contains(node.Id);
                bool hover = ReferenceEquals(node, _economyWireHover);
                Brush outline = hover ? (EconomyWireIsValid(node) ? Brushes.MediumSeaGreen : Brushes.IndianRed)
                    : selected ? Brushes.DodgerBlue : ThemeBrush("BorderBrush", Brushes.SlateGray);
                var border = new Border
                {
                    Tag = node, Width = EconomyNodeWidth, Height = EconomyNodeHeight,
                    Background = ThemeBrush("PanelBackgroundBrush", Brushes.White), BorderBrush = outline,
                    BorderThickness = new Thickness(selected || hover ? 2 : 1), CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(8, 5, 8, 4), Cursor = Cursors.SizeAll,
                    ToolTip = $"{node.Name}\n{node.Kind} · {node.Resource}\n{caption}: {amount}{accrued}\n{node.Notes}".Trim()
                };
                var stack = new StackPanel();
                if (zoom < 0.55 && !selected && !hover)
                {
                    var symbol = CreateEconomyNodeSymbol(node.Kind, kindBrush, 42);
                    symbol.HorizontalAlignment = HorizontalAlignment.Center;
                    stack.Children.Add(symbol);
                    stack.Children.Add(new TextBlock { Text = node.Name, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = foreground, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0) });
                }
                else
                {
                    var kindLine = new DockPanel { LastChildFill = true };
                    var symbol = CreateEconomyNodeSymbol(node.Kind, kindBrush, 23);
                    symbol.Margin = new Thickness(0, 0, 6, 0);
                    DockPanel.SetDock(symbol, Dock.Left); kindLine.Children.Add(symbol);
                    kindLine.Children.Add(new TextBlock { Text = $"{node.Kind} · {node.Resource}", FontSize = 10, Foreground = muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                    stack.Children.Add(kindLine);
                    stack.Children.Add(new TextBlock { Text = node.Name, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = foreground, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 1) });
                    stack.Children.Add(new TextBlock { Text = amount, FontSize = 11, Foreground = foreground, TextTrimming = TextTrimming.CharacterEllipsis });
                    var meter = new Grid { Height = 3, Margin = new Thickness(0, 3, 0, 0), Background = ThemeBrush("GridLineBrush", Brushes.LightGray) };
                    double fraction = node.IsStorage && double.IsFinite(node.Capacity) && node.Capacity > 0 ? Math.Clamp(node.Amount / node.Capacity, 0, 1) : 1;
                    if (!double.IsFinite(fraction)) fraction = 0;
                    meter.Children.Add(new Border { Background = resourceBrush, Width = 116 * fraction, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(1.5) });
                    stack.Children.Add(meter);
                }
                border.Child = stack;
                Canvas.SetLeft(border, node.X);
                Canvas.SetTop(border, node.Y);
                Panel.SetZIndex(border, 20);
                int firstNodeVisual = EconomyCanvas.Children.Count;
                EconomyCanvas.Children.Add(border);
                DrawEconomyInteractivePorts(node, resourceBrush);
                var visuals = new List<(UIElement Visual,TranslateTransform Move)>();
                for(int index=firstNodeVisual;index<EconomyCanvas.Children.Count;index++)
                {
                    var visual=EconomyCanvas.Children[index];var move=new TranslateTransform();
                    visual.RenderTransform=move;visuals.Add((visual,move));
                }
                _economyNodeVisuals[node.Id]=visuals;
            }
            DrawEconomyWirePreview();
        }

        private void TrackEconomyLink(EconomyLink link,int first)
        {
            var visuals=new List<UIElement>();
            for(int i=first;i<EconomyCanvas.Children.Count;i++)visuals.Add(EconomyCanvas.Children[i]);
            _economyLinkVisuals[link.Id]=visuals;
        }

        private void RenderEconomyLink(EconomyLink link,IReadOnlyDictionary<Guid,EconomyNode> nodes,Brush foreground,double zoom)
        {
                if (!nodes.TryGetValue(link.SourceId, out var source) || !nodes.TryGetValue(link.TargetId, out var target) || EconomyLinkIsInternalToCollapsedSubsystem(source,target)) return;
                int firstVisual = EconomyCanvas.Children.Count;
                EconomyWireCurve wire = EconomyWireFor(link, source, target);
                Brush sourceBrush = EconomyResourceBrush(source.Resource);
                Brush targetBrush = EconomyResourceBrush(target.Resource);
                double actualRate = _economyLastFlowRates.TryGetValue(link.Id, out double measured) ? Math.Max(0, measured) : 0;
                bool recipeVisual = IsEconomyRecipeLink(link);
                double visualTraffic = Math.Max(actualRate, EconomyVisualTraffic(link.Id));
                double thickness = 1.8 + Math.Min(3.5, Math.Log10(1 + visualTraffic) * 0.9);
                double opacity = (link.IsEnabled || recipeVisual) ? 0.92 : 0.28;
                bool selected = ReferenceEquals(link, _selectedEconomyLink);
                bool conversionFlow = !source.Resource.Equals(target.Resource, StringComparison.OrdinalIgnoreCase);
                AddEconomyResourceArrow(wire, sourceBrush, targetBrush, thickness, opacity, selected, link.Delay > 1e-9, conversionFlow);
                AddEconomyFlowHitTarget(link, wire, thickness);
                if (link.IsEnabled || recipeVisual) AddEconomyFlowPackets(link, wire, sourceBrush, targetBrush);

                // Show readable compact labels when zoomed in; keep the complete route and rules in the tooltip.
                if (!selected && zoom < 0.55) { TrackEconomyLink(link,firstVisual); return; }
                string rate = _economyLastFlowRates.ContainsKey(link.Id) ? NumberFormatting.FormatCompact(actualRate) + "/s" : link.RateExpression;
                string resource = conversionFlow ? $"{source.Resource} → {target.Resource}" : source.Resource;
                string timing = link.Interval > 0 ? $" · every {NumberFormatting.Format(link.Interval)}s" : string.Empty;
                string chance = link.Chance < 0.999999 ? $" · {NumberFormatting.Format(link.Chance * 100)}%" : string.Empty;
                string delay = link.Delay > 0 ? $" · +{NumberFormatting.Format(link.Delay)}s" : string.Empty;
                string caption = string.IsNullOrWhiteSpace(link.Label) ? resource : link.Label;
                var label = new Border
                {
                    Tag = link, Cursor = Cursors.Hand, CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 2, 5, 2),
                    Background = ThemeBrush("PanelBackgroundBrush", Brushes.White), BorderBrush = selected ? Brushes.DodgerBlue : ThemeBrush("BorderBrush", Brushes.LightGray),
                    BorderThickness = new Thickness(1), Opacity = link.IsEnabled || recipeVisual ? 1 : .65,
                    ToolTip = $"{source.Name} → {target.Name}\n{resource} · {rate}{timing}{chance}{delay}\n{link.Status}",
                    Child = new TextBlock { Text = $"{caption} · {rate}{timing}{chance}{delay}", FontSize = 10, Foreground = foreground, MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis }
                };
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Point mid = wire.At(0.5);
                Canvas.SetLeft(label, mid.X - label.DesiredSize.Width / 2);
                Canvas.SetTop(label, mid.Y - label.DesiredSize.Height - 5);
                Panel.SetZIndex(label, 6);
                EconomyCanvas.Children.Add(label);
                TrackEconomyLink(link,firstVisual);
        }

        private void UpdateEconomyZoomDetails()
        {
            double z=_economyCamera.Zoom;
            foreach(var element in EconomyCanvas.Children)
            {
                if(element is Ellipse dot && dot.Tag is EconomyPort port)
                {
                    double size=Math.Clamp(13/Math.Sqrt(z),10,23);var p=EconomyNodePortPoint(port.Node,port.Output);
                    dot.Width=dot.Height=size;Canvas.SetLeft(dot,p.X-size/2);Canvas.SetTop(dot,p.Y-size/2);
                }
                else if(element is System.Windows.Shapes.Path hit && hit.Tag is EconomyLink link)
                {
                    double traffic=Math.Max(_economyLastFlowRates.GetValueOrDefault(link.Id),EconomyVisualTraffic(link.Id));
                    double thickness=1.8+Math.Min(3.5,Math.Log10(1+Math.Max(0,traffic))*.9);
                    hit.StrokeThickness=Math.Max(14/z,thickness+8);
                }
            }
        }

        private void RequestEconomyGestureRender()
        {
            if(_economyGestureRenderQueued)return;
            _economyGestureRenderQueued=true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render,new Action(()=>
            {
                _economyGestureRenderQueued=false;
                if(!EconomyGraphVisible||!EconomyGestureActive)return;
                // Group frames and collapsed endpoints can depend on several nodes; keep their existing full-render path.
                if(_economyDragOrigins.Count>0 && EconomySubsystems.Count==0)
                {
                    foreach(var pair in _economyDragOrigins)
                    {
                        if(!_economyNodeVisuals.TryGetValue(pair.Key.Id,out var visuals))continue;
                        // RenderEconomyDiagram may have refreshed while simulation is running. Use the actual layout origin.
                        foreach(var (visual,move) in visuals)
                        {
                            if(visual is Border) { move.X=pair.Key.X-Canvas.GetLeft(visual); move.Y=pair.Key.Y-Canvas.GetTop(visual); }
                            else if(visual is Ellipse dot && dot.Tag is EconomyPort port)
                            {
                                Point p=EconomyNodePortPoint(port.Node,port.Output);
                                move.X=p.X-dot.Width/2-Canvas.GetLeft(dot);
                                move.Y=p.Y-dot.Height/2-Canvas.GetTop(dot);
                            }
                        }
                    }
                    var moved=_economyDragOrigins.Keys.Select(n=>n.Id).ToHashSet();
                    var nodes=EconomyNodes.ToDictionary(n=>n.Id);
                    var fg=ThemeBrush("TextBrush",Brushes.Black);
                    foreach(var link in EconomyLinks.Where(l=>moved.Contains(l.SourceId)||moved.Contains(l.TargetId)))
                    {
                        if(_economyLinkVisuals.Remove(link.Id,out var old))foreach(var v in old)EconomyCanvas.Children.Remove(v);
                        RenderEconomyLink(link,nodes,fg,_economyCamera.Zoom);
                    }
                }
                else if(_economyWireStart!=null)
                {
                    // The preview and target outlines are live; the rest of the diagram is retained.
                    foreach(var node in EconomyNodes)
                    {
                        if(!_economyNodeVisuals.TryGetValue(node.Id,out var visuals))continue;
                        bool chosen=ReferenceEquals(node,_selectedEconomyNode)||_economySelectedNodeIds.Contains(node.Id);
                        bool hover=ReferenceEquals(node,_economyWireHover);
                        bool valid=hover&&EconomyWireIsValid(node);
                        foreach(var (visual,_) in visuals)
                        {
                            if(visual is Border card)
                            {
                                card.BorderBrush=hover?(valid?Brushes.MediumSeaGreen:Brushes.IndianRed):chosen?Brushes.DodgerBlue:ThemeBrush("BorderBrush",Brushes.SlateGray);
                                card.BorderThickness=new Thickness(chosen||hover?2:1);
                            }
                            else if(visual is Ellipse dot && dot.Tag is EconomyPort port)
                            {
                                bool active=_economyWireStart is EconomyPort start&&ReferenceEquals(start.Node,node)&&start.Output==port.Output;
                                bool target=hover&&_economyWireStart is EconomyPort origin&&port.Output!=origin.Output;
                                dot.Stroke=active?Brushes.DodgerBlue:target?(valid?Brushes.MediumSeaGreen:Brushes.IndianRed):EconomyResourceBrush(node.Resource);
                                dot.StrokeThickness=active||target?3:2;
                            }
                        }
                    }
                    DrawEconomyWirePreview();
                }
                else if(_economyDragOrigins.Count>0)RenderEconomyDiagram();
            }));
        }

        private void DrawEconomyInteractivePorts(EconomyNode node, Brush resourceBrush)
        {
            foreach (bool output in new[] { false, true })
            {
                if (output ? !EconomyGraphCamera.CanOutput(node) : !EconomyGraphCamera.CanInput(node)) continue;
                bool active = _economyWireStart is EconomyPort start && ReferenceEquals(start.Node, node) && start.Output == output;
                bool target = _economyWireStart != null && ReferenceEquals(_economyWireHover, node) && output != _economyWireStart.Output;
                double size = Math.Clamp(13 / Math.Sqrt(_economyCamera.Zoom), 10, 23);
                Brush stroke = target ? (EconomyWireIsValid(node) ? Brushes.MediumSeaGreen : Brushes.IndianRed) : resourceBrush;
                var ellipse = new Ellipse
                {
                    Tag = new EconomyPort(node,output), Width = size, Height = size, Fill = active || output ? resourceBrush : ThemeBrush("GraphBackgroundBrush", Brushes.White),
                    Stroke = active ? Brushes.DodgerBlue : stroke, StrokeThickness = active || target ? 3 : 2,
                    ToolTip = $"{(output ? "Output" : "Input")} · {node.Resource}\nDrag to another node to connect", Cursor = Cursors.Cross
                };
                Point p = EconomyNodePortPoint(node, output);
                Canvas.SetLeft(ellipse, p.X - size / 2); Canvas.SetTop(ellipse, p.Y - size / 2);
                Panel.SetZIndex(ellipse, 30);
                EconomyCanvas.Children.Add(ellipse);
            }
        }

        private void DrawEconomyWirePreview()
        {
            if (_economyWireStart is not EconomyPort start || !EconomyNodes.Contains(start.Node)) return;
            bool valid = EconomyWireIsValid(_economyWireHover);
            Point from = EconomyNodePortPoint(start.Node, start.Output);
            Point to = valid && _economyWireHover != null ? EconomyNodePortPoint(_economyWireHover, !start.Output) : _economyWirePointer;
            EconomyWireCurve curve = start.Output ? EconomyWireCurve.Create(from, to) : EconomyWireCurve.Create(to, from);
            if(_economyPreviewPath==null)
            {
                _economyPreviewPath=new System.Windows.Shapes.Path { StrokeDashArray=new DoubleCollection {5,3},IsHitTestVisible=false,Opacity=.95 };
                Panel.SetZIndex(_economyPreviewPath,40);EconomyCanvas.Children.Add(_economyPreviewPath);
            }
            _economyPreviewPath.Data=curve.Geometry();_economyPreviewPath.Stroke=valid?Brushes.MediumSeaGreen:_economyWireHover!=null?Brushes.IndianRed:EconomyResourceBrush(start.Node.Resource);
            _economyPreviewPath.StrokeThickness=Math.Max(2,2.5/_economyCamera.Zoom);
        }

        private string? _economyLegendSignature;
        private void RenderEconomyResourceLegend()
        {
            if (EconomyResourceLegendPanel == null || EconomyResourceLegendBorder == null) return;
            EnsureEconomyResourceStyles();
            List<string> resources = EconomyNodes
                .Select(n => n.Resource)
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                .ToList();
            string signature = string.Join("\n", resources.Select(r => {
                var style = EconomyResourceStyles.FirstOrDefault(s => s.Resource.Equals(r, StringComparison.OrdinalIgnoreCase));
                return $"{r}|{style?.Icon}|{style?.Unit}|{EconomyResourceBrush(r)}";
            }));
            if (_economyLegendSignature == signature) return;
            _economyLegendSignature = signature;
            EconomyResourceLegendPanel.Children.Clear();
            EconomyResourceLegendBorder.Visibility = resources.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            foreach (string resource in resources)
            {
                EconomyResourceStyle? style = EconomyResourceStyles.FirstOrDefault(s => s.Resource.Equals(resource, StringComparison.OrdinalIgnoreCase));
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 12, 1) };
                row.Children.Add(new Ellipse
                {
                    Width = 9,
                    Height = 9,
                    Fill = EconomyResourceBrush(resource),
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                if (!string.IsNullOrWhiteSpace(style?.Icon))
                    row.Children.Add(new TextBlock { Text = style.Icon + " ", FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center });
                string unit = string.IsNullOrWhiteSpace(style?.Unit) ? string.Empty : $" ({style.Unit})";
                row.Children.Add(new TextBlock { Text = resource + unit, FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center });
                EconomyResourceLegendPanel.Children.Add(row);
            }
        }


        private void RegisterEconomyVisualTransfer(EconomyLink link, double amount)
        {
            if (amount <= 1e-10) return;
            double now = _economyClock.Elapsed.TotalSeconds;
            _economyVisualPendingAmount[link.Id] = _economyVisualPendingAmount.GetValueOrDefault(link.Id) + amount;

            // Continuous flows can fire every fixed step; batch those into a readable packet train.
            double spacing = link.Interval > 1e-9 ? 0.035 : 0.11;
            if (_economyVisualLastSpawn.TryGetValue(link.Id, out double last) && now - last < spacing) return;

            double pending = _economyVisualPendingAmount.GetValueOrDefault(link.Id);
            _economyVisualPendingAmount[link.Id] = 0;
            _economyVisualLastSpawn[link.Id] = now;

            bool followsSimulationTime = link.Delay > 1e-9;
            double duration = followsSimulationTime ? Math.Max(0.05, link.Delay) : 0.9;
            int packets = Math.Clamp(1 + (int)Math.Floor(Math.Log10(1 + pending)), 1, 5);
            _economyVisualPulses.Add(new EconomyFlowVisualPulse
            {
                LinkId = link.Id,
                StartedAt = followsSimulationTime ? _economyTime : now,
                Duration = duration,
                UsesSimulationTime = followsSimulationTime,
                Amount = pending,
                PacketCount = packets
            });

            if (_economyVisualPulses.Count > 500)
                _economyVisualPulses.RemoveAll(p => EconomyPulseProgress(p, now) > 1.5);
        }

        private double EconomyVisualTraffic(Guid linkId)
        {
            double now = _economyClock.Elapsed.TotalSeconds;
            return _economyVisualPulses
                .Where(p => p.LinkId == linkId && EconomyPulseProgress(p, now) <= 1)
                .Sum(p => p.Amount / Math.Max(0.1, p.Duration));
        }

        private System.Windows.Shapes.Path EconomyPath(EconomyWireCurve curve, Brush color, double thickness, double opacity, DoubleCollection? dash = null, bool hit = false)
        {
            return new System.Windows.Shapes.Path
            {
                Data = curve.Geometry(), Stroke = color, StrokeThickness = thickness, Opacity = opacity,
                StrokeDashArray = dash, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = hit
            };
        }

        private void AddEconomyResourceArrow(EconomyWireCurve wire, Brush sourceBrush, Brush targetBrush,
            double thickness, double opacity, bool selected, bool delayed, bool conversion)
        {
            if (selected) EconomyCanvas.Children.Add(EconomyPath(wire, Brushes.DodgerBlue, thickness + 7, .27));
            DoubleCollection? dash = delayed ? new DoubleCollection { 4, 2 } : null;
            if (conversion)
            {
                var (first, second) = wire.Split();
                EconomyCanvas.Children.Add(EconomyPath(first, sourceBrush, thickness, opacity, dash));
                EconomyCanvas.Children.Add(EconomyPath(second, targetBrush, thickness, opacity, dash));
                Point mid = wire.At(.5);
                var conversionMark = new Rectangle { Width = 9, Height = 9, Fill = targetBrush, Stroke = sourceBrush, StrokeThickness = 2, RenderTransform = new RotateTransform(45, 4.5, 4.5), IsHitTestVisible = false };
                Canvas.SetLeft(conversionMark, mid.X - 4.5); Canvas.SetTop(conversionMark, mid.Y - 4.5);
                EconomyCanvas.Children.Add(conversionMark);
            }
            else EconomyCanvas.Children.Add(EconomyPath(wire, sourceBrush, thickness, opacity, dash));
            // Direction arrows are tangent to the same spline used for the moving packets.
            AddEconomyWireArrowhead(wire, .92, 10, conversion ? targetBrush : sourceBrush, opacity, true);
            AddEconomyWireArrowhead(wire, .69, 7, conversion ? targetBrush : sourceBrush, opacity, false);
        }

        private void AddEconomyWireArrowhead(EconomyWireCurve wire, double t, double size, Brush color, double opacity, bool filled)
        {
            Point tip = wire.At(t);
            Vector tangent = wire.Tangent(t);
            if (tangent.LengthSquared < 1e-8) return;
            tangent.Normalize();
            Vector normal = new(-tangent.Y, tangent.X);
            Point a = tip - tangent * size + normal * (size * .55);
            Point b = tip - tangent * size - normal * (size * .55);
            Shape arrow = filled
                ? new Polygon { Points = new PointCollection { a, tip, b }, Fill = color, Stroke = color, StrokeThickness = 1 }
                : new Polyline { Points = new PointCollection { a, tip, b }, Stroke = color, StrokeThickness = 1.7 };
            arrow.IsHitTestVisible = false;
            arrow.Opacity = opacity;
            EconomyCanvas.Children.Add(arrow);
        }

        private void AddEconomyFlowHitTarget(EconomyLink link, EconomyWireCurve wire, double thickness)
        {
            EconomyNode? source = EconomyNodes.FirstOrDefault(n => n.Id == link.SourceId);
            EconomyNode? target = EconomyNodes.FirstOrDefault(n => n.Id == link.TargetId);
            string route = source != null && target != null ? $"{source.Name} → {target.Name}" : "Flow";
            var hit = EconomyPath(wire, Brushes.Transparent, Math.Max(14 / _economyCamera.Zoom, thickness + 8), 1, hit: true);
            hit.Tag = link;
            hit.Cursor = Cursors.Hand;
            hit.ToolTip = $"{link.Label}\n{route}\n{link.Status}".Trim();
            Panel.SetZIndex(hit, 4);
            EconomyCanvas.Children.Add(hit);
        }

        private void AddEconomyFlowPackets(EconomyLink link, EconomyWireCurve wire, Brush sourceBrush, Brush targetBrush)
        {
            double now = _economyClock.Elapsed.TotalSeconds;
            _economyVisualPulses.RemoveAll(p => EconomyPulseProgress(p, now) > 1.25);
            foreach (EconomyFlowVisualPulse pulse in _economyVisualPulses.Where(p => p.LinkId == link.Id))
            {
                double baseProgress = EconomyPulseProgress(pulse, now);
                for (int i = 0; i < pulse.PacketCount; i++)
                {
                    double p = baseProgress - i * 0.09;
                    if (p < 0 || p > 1) continue;
                    Point position = wire.At(p);
                    Brush fill = p < 0.5 ? sourceBrush : targetBrush;
                    double efficiencyScale = p <= 0.5 ? 1 : Math.Sqrt(Math.Clamp(link.Efficiency, 0.08, 1.5));
                    double size = (6.5 + Math.Min(3.5, Math.Log10(1 + pulse.Amount))) * efficiencyScale;
                    var packet = new Ellipse { Width = size, Height = size, Fill = fill, Stroke = ThemeBrush("PanelBackgroundBrush", Brushes.White), StrokeThickness = 1.2, Opacity = 0.97, IsHitTestVisible = false };
                    Canvas.SetLeft(packet, position.X - size / 2); Canvas.SetTop(packet, position.Y - size / 2);
                    Panel.SetZIndex(packet, 5);
                    EconomyCanvas.Children.Add(packet);
                }
            }
        }

        private void SyncEconomyHistorySeriesSelector()
        {
            if (EconomyHistorySeriesPanel == null) return;
            _updatingEconomyHistorySelector = true;
            try
            {
                HashSet<Guid> valid = EconomyNodes.Select(n => n.Id).ToHashSet();
                _economyHistoryVisibleSeries.RemoveWhere(id => !valid.Contains(id));
                if (!_economyHistorySelectionTouched)
                {
                    _economyHistoryVisibleSeries.Clear();
                    foreach (EconomyNode node in EconomyNodes.Where(n => n.IsStorage))
                        _economyHistoryVisibleSeries.Add(node.Id);
                }

                EconomyHistorySeriesPanel.Children.Clear();
                foreach (EconomyNode node in EconomyNodes)
                {
                    var check = new CheckBox
                    {
                        Content = $"{node.Name} [{node.Resource}]",
                        Tag = node.Id,
                        IsChecked = _economyHistoryVisibleSeries.Contains(node.Id),
                        Foreground = EconomyResourceBrush(node.Resource),
                        FontSize = 10.5,
                        Margin = new Thickness(0, 0, 12, 2),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    check.Checked += EconomyHistorySeriesCheck_Changed;
                    check.Unchecked += EconomyHistorySeriesCheck_Changed;
                    EconomyHistorySeriesPanel.Children.Add(check);
                }
            }
            finally
            {
                _updatingEconomyHistorySelector = false;
            }
        }

        private void EconomyHistorySeriesCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_updatingEconomyHistorySelector || sender is not CheckBox { Tag: Guid id } check) return;
            _economyHistorySelectionTouched = true;
            if (check.IsChecked == true) _economyHistoryVisibleSeries.Add(id);
            else _economyHistoryVisibleSeries.Remove(id);
            RenderEconomyChart();
        }

        private void EconomyHistorySeriesAllButton_Click(object sender, RoutedEventArgs e)
        {
            _economyHistorySelectionTouched = true;
            _economyHistoryVisibleSeries.Clear();
            foreach (EconomyNode node in EconomyNodes) _economyHistoryVisibleSeries.Add(node.Id);
            SyncEconomyHistorySeriesSelector();
            RenderEconomyChart();
        }

        private void EconomyHistorySeriesNoneButton_Click(object sender, RoutedEventArgs e)
        {
            _economyHistorySelectionTouched = true;
            _economyHistoryVisibleSeries.Clear();
            SyncEconomyHistorySeriesSelector();
            RenderEconomyChart();
        }

        private void EconomyHistoryDisplayChanged(object sender, RoutedEventArgs e) => RenderEconomyChart();
        private void EconomyHistoryDisplayTextChanged(object sender, TextChangedEventArgs e) => RenderEconomyChart();

        private void RenderEconomyChart()
        {
            if (!IsLoaded || EconomyChartCanvas == null || _workspaceMode != WorkspaceMode.EconomyDesigner) return;
            EconomyChartCanvas.Children.Clear();
            double width = EconomyChartCanvas.ActualWidth, height = EconomyChartCanvas.ActualHeight;
            if (width < 120 || height < 80 || _economyHistory.Count == 0) return;

            List<EconomyNode> series = EconomyNodes.Where(n => _economyHistoryVisibleSeries.Contains(n.Id)).ToList();
            if (series.Count == 0)
            {
                var empty = new TextBlock { Text = "Select one or more history series above.", Foreground = ThemeBrush("MutedTextBrush", Brushes.Gray), FontSize = 11 };
                Canvas.SetLeft(empty, 18); Canvas.SetTop(empty, 16); EconomyChartCanvas.Children.Add(empty);
                return;
            }

            double latestT = _economyHistory[^1].Time;
            double window = TryEconomyDouble(EconomyHistoryWindowTextBox?.Text, out double requestedWindow) && requestedWindow > 0
                ? requestedWindow
                : double.PositiveInfinity;
            double requestedMinT = double.IsFinite(window) ? latestT - window : double.NegativeInfinity;
            List<EconomyHistoryPoint> frames = _economyHistory.Where(h => h.Time >= requestedMinT - 1e-9).ToList();
            if (frames.Count == 0) frames.Add(_economyHistory[^1]);

            double minT = frames[0].Time;
            double maxT = Math.Max(minT + 1e-6, frames[^1].Time);
            double maxY;
            if (TryEconomyDouble(EconomyHistoryYMaxTextBox?.Text, out double fixedMax) && fixedMax > 0)
                maxY = fixedMax;
            else
            {
                maxY = 1;
                foreach (EconomyNode node in series)
                {
                    double unit = EconomyMinimumUnit(node.Resource);
                    double observed = frames.Max(h => EconomyGranularity.Whole(h.Amounts.TryGetValue(node.Id, out double v) ? v : 0, unit));
                    maxY = Math.Max(maxY, observed);
                    if (EconomyHistoryCapacityCheckBox?.IsChecked == true && node.IsStorage && double.IsFinite(node.Capacity))
                        maxY = Math.Max(maxY, node.Capacity);
                }
                maxY *= 1.08;
            }

            const double left = 48, right = 10, top = 12, bottom = 24;
            double plotW = Math.Max(1, width - left - right);
            double plotH = Math.Max(1, height - top - bottom);

            for (int i = 0; i <= 4; i++)
            {
                double y = top + plotH * i / 4.0;
                EconomyChartCanvas.Children.Add(new Line { X1 = left, X2 = left + plotW, Y1 = y, Y2 = y, Stroke = ThemeBrush("GridLineBrush", Brushes.LightGray), StrokeThickness = 1 });
                double value = maxY * (1 - i / 4.0);
                var label = new TextBlock { Text = NumberFormatting.FormatCompact(value), FontSize = 9, Foreground = ThemeBrush("MutedTextBrush", Brushes.Gray) };
                Canvas.SetLeft(label, 3); Canvas.SetTop(label, y - 7); EconomyChartCanvas.Children.Add(label);
            }
            for (int i = 0; i <= 4; i++)
            {
                double x = left + plotW * i / 4.0;
                EconomyChartCanvas.Children.Add(new Line { X1 = x, X2 = x, Y1 = top, Y2 = top + plotH, Stroke = ThemeBrush("GridLineBrush", Brushes.LightGray), StrokeThickness = 1 });
                double time = minT + (maxT - minT) * i / 4.0;
                var label = new TextBlock { Text = $"{NumberFormatting.FormatCompact(time)}s", FontSize = 9, Foreground = ThemeBrush("MutedTextBrush", Brushes.Gray) };
                Canvas.SetLeft(label, Math.Clamp(x - 12, left, left + plotW - 25)); Canvas.SetTop(label, top + plotH + 4); EconomyChartCanvas.Children.Add(label);
            }

            for (int index = 0; index < series.Count; index++)
            {
                EconomyNode node = series[index];
                Brush color = EconomyResourceBrush(node.Resource);
                var line = new Polyline { Stroke = color, StrokeThickness = 2.2, Points = new PointCollection(), StrokeLineJoin = PenLineJoin.Round };
                if (series.Take(index).Any(n => n.Resource.Equals(node.Resource, StringComparison.OrdinalIgnoreCase)))
                    line.StrokeDashArray = new DoubleCollection { 5, 2 + (index % 3) * 2 };

                double unit = EconomyMinimumUnit(node.Resource);
                foreach (EconomyHistoryPoint frame in frames)
                {
                    if (!frame.Amounts.TryGetValue(node.Id, out double amount)) continue;
                    double x = left + (frame.Time - minT) / (maxT - minT) * plotW;
                    double y = top + plotH - Math.Clamp(EconomyGranularity.Whole(amount, unit) / maxY, 0, 1) * plotH;
                    if (unit > 0 && line.Points.Count > 0) line.Points.Add(new Point(x, line.Points[^1].Y));
                    line.Points.Add(new Point(x, y));
                }
                EconomyChartCanvas.Children.Add(line);

                if (EconomyHistoryCapacityCheckBox?.IsChecked == true && node.IsStorage && double.IsFinite(node.Capacity) && node.Capacity <= maxY)
                {
                    double cy = top + plotH - node.Capacity / maxY * plotH;
                    EconomyChartCanvas.Children.Add(new Line
                    {
                        X1 = left, X2 = left + plotW, Y1 = cy, Y2 = cy,
                        Stroke = color, StrokeThickness = 1, Opacity = 0.28,
                        StrokeDashArray = new DoubleCollection { 3, 4 }
                    });
                }
            }

            var rangeLabel = new TextBlock
            {
                Text = $"{series.Count} series · t {NumberFormatting.FormatCompact(minT)}–{NumberFormatting.FormatCompact(maxT)} s · Y 0–{NumberFormatting.FormatCompact(maxY)}",
                FontSize = 9.5,
                Foreground = ThemeBrush("MutedTextBrush", Brushes.DimGray),
                Background = ThemeBrush("PanelBackgroundBrush", Brushes.White),
                Padding = new Thickness(3, 1, 3, 1)
            };
            Canvas.SetLeft(rangeLabel, left + 4); Canvas.SetTop(rangeLabel, top + 3); EconomyChartCanvas.Children.Add(rangeLabel);
        }
        private void UpdateEconomyDiagnostics()
        {
            if (EconomyDiagnosticsText == null) return;
            EconomyTimeText.Text = $"t = {_economyTime:0.00}";
            if (EconomyNodes.Count == 0)
            {
                EconomyDiagnosticsText.Text = "Add nodes or load an example to begin.";
                return;
            }

            List<EconomyNode> storage = EconomyNodes.Where(n => n.IsStorage).ToList();
            double stored = storage.Sum(EconomyAvailable);
            double generated = EconomyNodes.Where(n => n.IsGenerator).Sum(EconomyAvailable);
            double consumed = EconomyNodes.Where(n => n.Kind == EconomyNodeKind.Sink).Sum(EconomyAvailable);
            var warnings = new List<string>();
            foreach (EconomyNode pool in storage)
            {
                double fill = pool.Capacity > 0 && double.IsFinite(pool.Capacity) ? pool.Amount / pool.Capacity : 0;
                if (_economyTime > 0.5 && EconomyAvailable(pool) <= 1e-6) warnings.Add($"{pool.Name} is starved");
                else if (fill > 0.97) warnings.Add($"{pool.Name} is capacity-bound");
            }

            if (_economyHistory.Count > 8)
            {
                EconomyHistoryPoint a = _economyHistory[Math.Max(0, _economyHistory.Count - 8)];
                EconomyHistoryPoint b = _economyHistory[^1];
                double oldStored = storage.Sum(n => a.Amounts.TryGetValue(n.Id, out double v) ? v : 0);
                double span = Math.Max(1e-6, b.Time - a.Time);
                double trend = (stored - oldStored) / span;
                if (Math.Abs(trend) > Math.Max(5, stored * 0.25)) warnings.Add(trend > 0 ? "stored value is growing quickly" : "stored value is draining quickly");
            }

            foreach (IGrouping<string, EconomyNode> group in storage.GroupBy(n => n.Resource, StringComparer.OrdinalIgnoreCase))
            {
                double value = group.Sum(n => n.Amount);
                double capacity = group.Where(n => double.IsFinite(n.Capacity)).Sum(n => n.Capacity);
                if (capacity > 0 && value > capacity * 0.95) warnings.Add($"{group.Key} is near aggregate capacity");
            }

            string resources = string.Join("   ", storage.GroupBy(n => n.Resource, StringComparer.OrdinalIgnoreCase)
                .Select(g => $"{g.Key} {NumberFormatting.FormatCompact(g.Sum(EconomyAvailable))}"));
            List<string> audit = BuildEconomyModelAudit();
            string health = warnings.Count == 0 ? "No obvious runtime bottleneck in the current window." : string.Join(" · ", warnings.Distinct());
            string modelHealth = audit.Count == 0
                ? "Model audit: clean."
                : "Model audit: " + string.Join(" · ", audit.Take(4)) + (audit.Count > 4 ? $" · +{audit.Count - 4} more" : string.Empty);
            string pending = _economyPendingTransfers.Count > 0
                ? $"   In transit {_economyPendingTransfers.Count} ({NumberFormatting.Format(_economyPendingTransfers.Sum(t => t.Amount))})"
                : string.Empty;
            EconomyDiagnosticsText.Text = $"Stored {NumberFormatting.FormatCompact(stored)}   Generated {NumberFormatting.FormatCompact(generated)}   Sunk {NumberFormatting.FormatCompact(consumed)}{pending}\n{resources}\n{health}\n{modelHealth}";
        }
        private void LoadEconomyExampleButton_Click(object sender, RoutedEventArgs e)
        {
            if (!ConfirmReplaceEconomy("Load this example and replace the current Economy Designer model?")) return;
            int index = EconomyExampleComboBox.SelectedIndex;
            ClearEconomyModel();
            if (index == 1) BuildInflationEconomyExample();
            else if (index == 2) BuildTwoCurrencyEconomyExample();
            else if (index == 3) BuildRandomLootEconomyExample();
            else if (index == 4) BuildSeasonalEconomyExample();
            else if (index == 5) BuildCraftingEconomyExample();
            else if (index == 6) BuildBranchingRouterEconomyExample();
            else BuildFaucetSinkEconomyExample();
            SyncEconomyParameters();
            ResetEconomySimulation();
        }
        private void BuildFaucetSinkEconomyExample()
        {
            EconomyProjectNameTextBox.Text = "Faucet / sink balance";
            EconomyNode source = NewEconomyNode(EconomyNodeKind.Source, "Quest rewards", "Gold", 45, 90, 0, 0);
            EconomyNode pool = NewEconomyNode(EconomyNodeKind.Pool, "Wallet", "Gold", 280, 90, 120, 600);
            EconomyNode sink = NewEconomyNode(EconomyNodeKind.Sink, "Upgrades", "Gold", 515, 90, 0, 0);
            AddEconomyLink(source, pool, "income", 1).Label = "Quest income";
            AddEconomyLink(pool, sink, "spend", 1).Label = "Upgrade spend";
        }
        private void BuildInflationEconomyExample()
        {
            EconomyProjectNameTextBox.Text = "Inflation pressure";
            EconomyNode source = NewEconomyNode(EconomyNodeKind.Source, "Faucets", "Gold", 35, 90, 0, 0);
            EconomyNode pool = NewEconomyNode(EconomyNodeKind.Pool, "Currency", "Gold", 270, 90, 200, 2000);
            EconomyNode sink = NewEconomyNode(EconomyNodeKind.Sink, "Sinks", "Gold", 510, 90, 0, 0);
            AddEconomyLink(source, pool, "baseincome*(1+growth*t)", 1).Label = "Growing faucet";
            AddEconomyLink(pool, sink, "basespend+0.02*source", 1).Label = "Dynamic sink";
        }
        private void BuildTwoCurrencyEconomyExample()
        {
            EconomyProjectNameTextBox.Text = "Two-currency live service";
            EconomyNode play = NewEconomyNode(EconomyNodeKind.Source, "Play", "Gold", 25, 65, 0, 0);
            EconomyNode gold = NewEconomyNode(EconomyNodeKind.Pool, "Gold wallet", "Gold", 230, 55, 150, 1200);
            EconomyNode premiumSource = NewEconomyNode(EconomyNodeKind.Source, "Premium faucet", "Gems", 25, 185, 0, 0);
            EconomyNode gems = NewEconomyNode(EconomyNodeKind.Pool, "Gem wallet", "Gems", 230, 180, 20, 200);
            EconomyNode upgrades = NewEconomyNode(EconomyNodeKind.Sink, "Upgrades", "Gold", 485, 55, 0, 0);
            EconomyNode cosmetics = NewEconomyNode(EconomyNodeKind.Sink, "Cosmetics", "Gems", 485, 180, 0, 0);
            AddEconomyLink(play, gold, "baseincome", 1).Label = "Gold income";
            AddEconomyLink(gold, upgrades, "basespend+0.01*source", 1).Label = "Upgrade spend";
            AddEconomyLink(premiumSource, gems, "premiumrate", 1).Label = "Gem income";
            AddEconomyLink(gems, cosmetics, "premiumspend", 1).Label = "Cosmetic spend";
        }

        private void BuildRandomLootEconomyExample()
        {
            EconomyProjectNameTextBox.Text = "Random loot loop";
            EconomyNode fights = NewEconomyNode(EconomyNodeKind.Source, "Enemy encounters", "Gold", 25, 80, 0, 0);
            EconomyNode wallet = NewEconomyNode(EconomyNodeKind.Pool, "Wallet", "Gold", 250, 80, 50, 1000);
            EconomyNode craft = NewEconomyNode(EconomyNodeKind.Sink, "Crafting", "Gold", 500, 80, 0, 0);
            EconomyLink drop = AddEconomyLink(fights, wallet, "reward*(1+0.5*rand)", 1);
            drop.Interval = 1;
            drop.Chance = 0.65;
            AddEconomyLink(wallet, craft, "craftspend", 1).Interval = 2;
        }

        private void BuildSeasonalEconomyExample()
        {
            EconomyProjectNameTextBox.Text = "Seasonal event economy";
            EconomyNode baseSource = NewEconomyNode(EconomyNodeKind.Source, "Daily play", "Tokens", 25, 55, 0, 0);
            EconomyNode eventSource = NewEconomyNode(EconomyNodeKind.Event, "Event bonus", "Tokens", 25, 175, 0, 0);
            EconomyNode tokens = NewEconomyNode(EconomyNodeKind.Pool, "Token wallet", "Tokens", 265, 105, 0, 1500);
            EconomyNode shop = NewEconomyNode(EconomyNodeKind.Sink, "Event shop", "Tokens", 520, 105, 0, 0);
            AddEconomyLink(baseSource, tokens, "dailyreward", 1).Interval = 1;
            EconomyLink eventFlow = AddEconomyLink(eventSource, tokens, "eventreward", 1);
            eventFlow.Interval = 1; eventFlow.StartTime = 7; eventFlow.EndTime = 14;
            AddEconomyLink(tokens, shop, "shopspend", 1).Interval = 1;
        }

        private void BuildCraftingEconomyExample()
        {
            EconomyProjectNameTextBox.Text = "Crafting conversion chain";
            EconomyProjectDescriptionTextBox.Text = "Ore is gathered, stored, converted to Iron, then spent on crafting. The flow changes colour where the resource changes.";
            EconomyNode mine = NewEconomyNode(EconomyNodeKind.Source, "Mine rewards", "Ore", 25, 70, 0, 0);
            EconomyNode ore = NewEconomyNode(EconomyNodeKind.Pool, "Ore stock", "Ore", 205, 70, 40, 400);
            EconomyNode smelter = NewEconomyNode(EconomyNodeKind.Converter, "Smelter", "Iron", 390, 70, 0, 250);
            EconomyNode iron = NewEconomyNode(EconomyNodeKind.Pool, "Iron stock", "Iron", 575, 70, 0, 350);
            EconomyNode forge = NewEconomyNode(EconomyNodeKind.Sink, "Forge", "Iron", 575, 205, 0, 0);
            AddEconomyLink(mine, ore, "orerate", 1).Label = "Gather ore";
            EconomyLink smelt = AddEconomyLink(ore, smelter, "smeltrate", 0.65);
            smelt.Label = "Smelt ore";
            smelt.Interval = 1;
            AddEconomyLink(smelter, iron, "min(source,transfercap)", 1).Label = "Move iron";
            EconomyLink craft = AddEconomyLink(iron, forge, "craftcost", 1);
            craft.Label = "Craft item";
            craft.Interval = 2;
        }

        private void BuildBranchingRouterEconomyExample()
        {
            EconomyProjectNameTextBox.Text = "Branching reward router";
            EconomyProjectDescriptionTextBox.Text = "A Gate works as a small routing buffer. Here it sends low balances to savings and redirects surplus into an automatic upgrade sink.";
            EconomyNode eventNode = NewEconomyNode(EconomyNodeKind.Event, "Mission complete", "Gold", 25, 95, 0, 0);
            EconomyNode gate = NewEconomyNode(EconomyNodeKind.Gate, "Reward router", "Gold", 225, 95, 0, 1000000);
            EconomyNode savings = NewEconomyNode(EconomyNodeKind.Pool, "Savings", "Gold", 455, 45, 80, 500);
            EconomyNode upgrade = NewEconomyNode(EconomyNodeKind.Sink, "Auto upgrade", "Gold", 455, 165, 0, 0);
            EconomyLink reward = AddEconomyLink(eventNode, gate, "reward", 1);
            reward.Label = "Mission reward";
            reward.Interval = 1;
            EconomyLink save = AddEconomyLink(gate, savings, "min(source,saveRate)", 1);
            save.Label = "Route to savings";
            save.ConditionExpression = "target<saveTarget";
            CompileEconomyLink(save);
            EconomyLink spend = AddEconomyLink(gate, upgrade, "min(source,spendRate)", 1);
            spend.Label = "Spend surplus";
            spend.ConditionExpression = "and(target>=0,source>surplusThreshold)";
            CompileEconomyLink(spend);
        }

        private EconomyNode NewEconomyNode(EconomyNodeKind kind, string name, string resource, double x, double y, double initial, double capacity)
        {
            var node = new EconomyNode
            {
                Kind = kind,
                Name = name,
                Resource = resource,
                X = x,
                Y = y,
                InitialAmount = initial,
                Amount = initial,
                Capacity = EconomyNode.StoresAmount(kind) ? Math.Max(0.0001, capacity) : double.PositiveInfinity
            };
            EconomyNodes.Add(node);
            return node;
        }
        private void ClearEconomyModel()
        {
            if (EconomyGestureActive) FinishEconomyGesture(false, restoreNodes: true);
            QueueEconomyFit();
            _economyPredictionCts?.Cancel();
            _economyOptimizationCts?.Cancel();
            EconomyPauseButton_Click(this, new RoutedEventArgs());
            EconomyLinks.Clear();
            EconomyNodes.Clear();
            EconomyParameters.Clear();
            EconomyScenarios.Clear();
            EconomyCohorts.Clear();
            EconomyTargets.Clear();
            EconomySubsystems.Clear();
            EconomyRecipes.Clear();
            EconomyResourceStyles.Clear();
            EconomyDebugEvents.Clear();
            _economySelectedNodeIds.Clear();
            _economyBreakpointLinkId = null;
            _economyReplayMode = false;
            if (EconomyReplayToggleButton != null) EconomyReplayToggleButton.Content = "Replay";
            if (EconomyReplaySlider != null) EconomyReplaySlider.IsEnabled = false;
            _economyHistory.Clear();
            _economyLastFlowRates.Clear();
            _economyVisualPulses.Clear();
            _economyVisualPendingAmount.Clear();
            _economyVisualLastSpawn.Clear();
            _economyHistoryVisibleSeries.Clear();
            _economyHistorySelectionTouched = false;
            _economyPendingTransfers.Clear();
            _economyNextActivation.Clear();
            _economyLinkRandoms.Clear();
            _lastOptimizationValues = null;
            if (EconomyApplyOptimizationButton != null) EconomyApplyOptimizationButton.IsEnabled = false;
            _selectedEconomyNode = null;
            _selectedEconomyLink = null;
            UpdateEconomyInspector();
        }
        private void EconomyExportCsvButton_Click(object sender, RoutedEventArgs e)
        {
            if (_economyHistory.Count == 0)
            {
                UpdateEconomyDiagnostics();
                return;
            }

            var dialog = new SaveFileDialog
            {
                Title = "Export economy history",
                Filter = "CSV file (*.csv)|*.csv",
                DefaultExt = ".csv",
                AddExtension = true,
                FileName = "economy-history.csv"
            };
            if (dialog.ShowDialog(this) != true) return;

            List<EconomyNode> pools = EconomyNodes.Where(n => n.IsStorage).ToList();
            var csv = new StringBuilder();
            csv.Append("time");
            foreach (EconomyNode pool in pools) csv.Append(',').Append(EscapeEconomyCsv(pool.Name));
            csv.AppendLine();
            foreach (EconomyHistoryPoint frame in _economyHistory)
            {
                csv.Append(frame.Time.ToString("G17", CultureInfo.InvariantCulture));
                foreach (EconomyNode pool in pools)
                {
                    double amount = EconomyGranularity.Whole(frame.Amounts.TryGetValue(pool.Id, out double value) ? value : 0, EconomyMinimumUnit(pool.Resource));
                    csv.Append(',').Append(amount.ToString("G17", CultureInfo.InvariantCulture));
                }
                csv.AppendLine();
            }
            File.WriteAllText(dialog.FileName, csv.ToString(), new UTF8Encoding(false));
            EconomyConnectHintText.Text = "Economy history exported.";
        }

        private static string EscapeEconomyCsv(string text) =>
            text.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;

        private static bool TryEconomyDouble(string? text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
            || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
    /// <summary>Camera state is independent of the graph model and simulation clock.</summary>
    public sealed class EconomyGraphCamera
    {
        public const double MinZoom = 0.15;
        public const double MaxZoom = 4;
        public double Zoom { get; private set; } = 1;
        public Point Offset { get; private set; } = new(16, 16);
        public Point ToScreen(Point world) => new(world.X * Zoom + Offset.X, world.Y * Zoom + Offset.Y);
        public Point ToWorld(Point screen) => new((screen.X - Offset.X) / Zoom, (screen.Y - Offset.Y) / Zoom);
        public void PanTo(Point offset)
        {
            if (double.IsFinite(offset.X) && double.IsFinite(offset.Y)) Offset = offset;
        }
        public void ZoomAt(double factor, Point anchor)
        {
            if (!double.IsFinite(factor) || factor <= 0) return;
            Point world = ToWorld(anchor);
            Zoom = Math.Clamp(Zoom * factor, MinZoom, MaxZoom);
            Offset = new Point(anchor.X - world.X * Zoom, anchor.Y - world.Y * Zoom);
        }
        public void Fit(Rect bounds, Size viewport)
        {
            if (bounds.IsEmpty) { Zoom = 1; Offset = new Point(16, 16); return; }
            if (viewport.Width <= 0 || viewport.Height <= 0 || !double.IsFinite(viewport.Width) || !double.IsFinite(viewport.Height)) return;
            double pad = Math.Min(54, Math.Min(viewport.Width, viewport.Height) * 0.15);
            Zoom = Math.Clamp(Math.Min((viewport.Width - 2 * pad) / Math.Max(1, bounds.Width),
                (viewport.Height - 2 * pad) / Math.Max(1, bounds.Height)), MinZoom, 1.2);
            Offset = new Point(viewport.Width / 2 - (bounds.Left + bounds.Width / 2) * Zoom,
                viewport.Height / 2 - (bounds.Top + bounds.Height / 2) * Zoom);
        }
        public static bool CanOutput(EconomyNode node) => node.Kind != EconomyNodeKind.Sink;
        public static bool CanInput(EconomyNode node) => node.IsStorage || node.Kind == EconomyNodeKind.Sink;
        public static bool CanConnect(EconomyNode source, EconomyNode target) => source.Id != target.Id && CanOutput(source) && CanInput(target);
    }

    /// <summary>Cubic wire shared by rendering, labels, hit targets and simulation packets.</summary>
    public readonly record struct EconomyWireCurve(Point Start, Point ControlA, Point ControlB, Point End)
    {
        public static EconomyWireCurve Create(Point start, Point end, double lane = 0)
        {
            double dx = end.X - start.X, dy = end.Y - start.Y;
            double reach = Math.Clamp(Math.Abs(dx) * 0.5 + Math.Abs(dy) * 0.25, 36, 200);
            double bend = dx < 0 ? Math.Clamp(Math.Abs(dx) * 0.5, 65, 220) : 0;
            return new(start, new Point(start.X + reach, start.Y + bend + lane),
                new Point(end.X - reach, end.Y + bend + lane), end);
        }
        private static Point Lerp(Point a, Point b, double t) => a + (b - a) * t;
        public Point At(double t)
        {
            double u = 1 - t;
            return new Point(u*u*u*Start.X + 3*u*u*t*ControlA.X + 3*u*t*t*ControlB.X + t*t*t*End.X,
                u*u*u*Start.Y + 3*u*u*t*ControlA.Y + 3*u*t*t*ControlB.Y + t*t*t*End.Y);
        }
        public Vector Tangent(double t)
        {
            double u = 1 - t;
            return 3*u*u*(ControlA - Start) + 6*u*t*(ControlB - ControlA) + 3*t*t*(End - ControlB);
        }
        public (EconomyWireCurve First, EconomyWireCurve Second) Split()
        {
            Point a = Lerp(Start, ControlA, .5), b = Lerp(ControlA, ControlB, .5), c = Lerp(ControlB, End, .5);
            Point d = Lerp(a, b, .5), e = Lerp(b, c, .5), m = Lerp(d, e, .5);
            return (new(Start, a, d, m), new(m, e, c, End));
        }
        public PathGeometry Geometry() => new(new[] { new PathFigure(Start, new[] { new BezierSegment(ControlA, ControlB, End, true) }, false) });
    }
}
