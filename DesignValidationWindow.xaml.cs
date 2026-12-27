using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace GraphCalculator;

public partial class DesignValidationWindow : Window
{
    private readonly Dictionary<string, double> _parameters;
    private readonly Brush _valueBrush, _refBrush, _failBrush;
    private DesignCheckResult? _result;
    private ValidationSource? _ranSource, _ranReference;
    private CancellationTokenSource? _cancellation;
    private DateTimeOffset _runTime;
    private bool _ready, _closed;

    internal DesignValidationWindow(MainWindow owner, IReadOnlyList<ValidationSource> sources,
        Dictionary<string, double> parameters, IReadOnlyList<ValidationParameter> sweepParameters, int preferred)
    {
        InitializeComponent();
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);
        _parameters = new(parameters, StringComparer.OrdinalIgnoreCase);
        bool dark = ((SolidColorBrush)owner.Resources["AppBackgroundBrush"]).Color.R < 100;
        _valueBrush = ColorBrush(dark ? "#4DC5B9" : "#087F74");
        _refBrush = ColorBrush(dark ? "#E1A65C" : "#A75812");
        _failBrush = ColorBrush(dark ? "#E97575" : "#C33C42");

        SourceBox.ItemsSource = sources;
        ReferenceBox.ItemsSource = new object[] { "None" }.Concat(sources.Cast<object>()).ToArray();
        SweepBox.ItemsSource = new object[] { "None — current parameter values" }.Concat(sweepParameters.Cast<object>()).ToArray();
        ReferenceBox.SelectedIndex = 0;
        SweepBox.SelectedIndex = 0;
        SourceBox.SelectedIndex = Math.Clamp(preferred, 0, sources.Count - 1);
        _ready = true;
        SetSourceRange();
        foreach (TextBox box in new[] { XMinBox, XMaxBox, SamplesBox, YMinBox, YMaxBox,
            TrendToleranceBox, CompareToleranceBox, SweepMinBox, SweepMaxBox, SweepStepsBox })
            box.TextChanged += SettingsChanged;
        Closed += (_, _) => { _closed = true; _cancellation?.Cancel(); };
    }

    private static Brush ColorBrush(string value) =>
        new SolidColorBrush((Color)ColorConverter.ConvertFromString(value)!);

    private static string Format(double? value) => value.HasValue ? value.Value.ToString("G8", CultureInfo.InvariantCulture) : "—";

    private void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        SetSourceRange();
        InvalidateResult();
    }

    private void SetSourceRange()
    {
        if (SourceBox.SelectedItem is not ValidationSource source) return;
        XMinBox.Text = DesignValidation.Number(source.XMin);
        XMaxBox.Text = DesignValidation.Number(source.XMax);
    }

    private void SweepChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        var parameter = SweepBox.SelectedItem as ValidationParameter;
        SweepSettings.IsEnabled = parameter != null;
        if (parameter != null)
        {
            SweepMinBox.Text = DesignValidation.Number(parameter.Minimum);
            SweepMaxBox.Text = DesignValidation.Number(parameter.Maximum);
        }
        InvalidateResult();
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_ready) InvalidateResult();
    }

    private void InvalidateResult()
    {
        if (_result == null) return;
        _result = null;
        ScenarioBox.ItemsSource = null;
        EvidenceGrid.ItemsSource = null;
        Chart.Children.Clear();
        CountText.Text = FailuresText.Text = ScenariosText.Text = MaxErrorText.Text = "—";
        ScenarioSummary.Text = "";
        ExportButton.IsEnabled = EngineButton.IsEnabled = false;
        ResultHeadline.Text = "Not run";
        ResultHeadline.ClearValue(TextBlock.ForegroundProperty);
        StatusText.Text = "Settings changed. Run again to obtain current evidence.";
    }

    private static double ReadNumber(TextBox box, string label)
    {
        if ((double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) ||
             double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out result)) &&
             double.IsFinite(result)) return result;
        throw new ArgumentException(label + " must be a finite number.");
    }

    private static double? ReadOptional(TextBox box, string label) =>
        string.IsNullOrWhiteSpace(box.Text) ? null : ReadNumber(box, label);

    private static int ReadInt(TextBox box, string label) =>
        int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)
            ? result : throw new ArgumentException(label + " must be a whole number.");

    private async void RunClick(object sender, RoutedEventArgs e)
    {
        if (_cancellation != null || SourceBox.SelectedItem is not ValidationSource source) return;
        InvalidateResult();
        var reference = ReferenceBox.SelectedItem as ValidationSource;
        var sweep = SweepBox.SelectedItem as ValidationParameter;
        DesignCheckSettings settings;
        try
        {
            if (ReferenceEquals(source, reference)) throw new ArgumentException("Choose a different reference, or None.");
            settings = new DesignCheckSettings(
                ReadNumber(XMinBox, "X minimum"), ReadNumber(XMaxBox, "X maximum"), ReadInt(SamplesBox, "Samples"),
                ReadOptional(YMinBox, "Y minimum"), ReadOptional(YMaxBox, "Y maximum"),
                (SampleTrend)Math.Max(0, TrendBox.SelectedIndex),
                ReadNumber(TrendToleranceBox, "Trend tolerance"), reference == null ? 0 : ReadNumber(CompareToleranceBox, "Reference tolerance"),
                sweep?.Name, sweep == null ? 0 : ReadNumber(SweepMinBox, "Sweep minimum"),
                sweep == null ? 0 : ReadNumber(SweepMaxBox, "Sweep maximum"), sweep == null ? 1 : ReadInt(SweepStepsBox, "Sweep settings"));
            DesignValidation.ValidateSettings(settings, _parameters);
        }
        catch (ArgumentException ex) { StatusText.Text = ex.Message; return; }

        using var cts = new CancellationTokenSource();
        _cancellation = cts;
        SettingsPane.IsEnabled = RunButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        ResultHeadline.Text = "Running…";
        ResultHeadline.ClearValue(TextBlock.ForegroundProperty);
        StatusText.Text = "Evaluating the captured parameter state. You can cancel this run.";
        try
        {
            _runTime = DateTimeOffset.UtcNow;
            var result = await Task.Run(() => DesignValidation.Run(settings, source.Evaluate, _parameters,
                reference?.Evaluate, cts.Token), cts.Token);
            if (_closed) return;
            _result = result;
            _ranSource = source;
            _ranReference = reference;
            CountText.Text = result.Total.ToString("N0");
            FailuresText.Text = result.Failed.ToString("N0");
            ScenariosText.Text = $"{result.Scenarios.Count(s => s.Failed == 0)}/{result.Scenarios.Count}";
            MaxErrorText.Text = Format(result.Scenarios.Select(s => s.MaxError).Max());
            ResultHeadline.Text = result.Passed ? "PASS · sampled" : "FAIL · sampled";
            ResultHeadline.Foreground = result.Passed ? _valueBrush : _failBrush;
            ScenarioBox.ItemsSource = result.Scenarios.Select((s, i) =>
                $"{(s.SweepValue.HasValue ? settings.SweepParameter + " = " + Format(s.SweepValue) : "Captured state")}  ·  {(s.Failed == 0 ? "pass" : s.Failed + " failed")}").ToArray();
            ScenarioBox.SelectedIndex = 0;
            ExportButton.IsEnabled = true;
            StatusText.Text = "Sampled evidence only. Parameter values are frozen at opening; re-open to capture new settings.";
        }
        catch (OperationCanceledException)
        {
            if (!_closed) { ResultHeadline.Text = "Cancelled"; StatusText.Text = "Run cancelled. No partial evidence exported."; }
        }
        catch (Exception ex)
        {
            if (!_closed) { ResultHeadline.Text = "Not run"; StatusText.Text = ex.Message; }
        }
        finally
        {
            _cancellation = null;
            if (!_closed)
            {
                SettingsPane.IsEnabled = RunButton.IsEnabled = true;
                CancelButton.IsEnabled = false;
            }
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => _cancellation?.Cancel();

    private DesignScenario? CurrentScenario => _result is { } result &&
        ScenarioBox.SelectedIndex >= 0 && ScenarioBox.SelectedIndex < result.Scenarios.Count
        ? result.Scenarios[ScenarioBox.SelectedIndex] : null;

    private void ScenarioChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready || CurrentScenario is not DesignScenario scenario) return;
        EvidenceGrid.ItemsSource = FailuresOnlyBox.IsChecked == true
            ? scenario.Samples.Where(s => !s.Passed).ToArray() : scenario.Samples;
        ScenarioSummary.Text = $"X samples: {scenario.Samples.Count:N0}   ·   observed Y: {Format(scenario.Minimum)} to {Format(scenario.Maximum)}   ·   failures: {scenario.Failed:N0}";
        EngineButton.IsEnabled = scenario.Failed == 0 && scenario.Samples.All(s => s.Value.HasValue);
        RedrawChart();
    }

    private void ChartSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_ready) RedrawChart();
    }

    private void RedrawChart()
    {
        Chart.Children.Clear();
        if (CurrentScenario is not DesignScenario scenario || _result == null) return;
        double width = Chart.ActualWidth, height = Chart.ActualHeight;
        if (width < 125 || height < 65) return;
        var settings = _result.Settings;
        double[] values = scenario.Samples.SelectMany(s => new[] { s.Value, s.Reference })
            .Concat(new[] { settings.YMin, settings.YMax }).Where(y => y.HasValue).Select(y => y!.Value).ToArray();
        double min = values.Length > 0 ? values.Min() : 0, max = values.Length > 0 ? values.Max() : 1;
        double scale = Math.Max(1, Math.Max(Math.Abs(min), Math.Abs(max)));
        double low = min / scale, high = max / scale;
        if (high - low < 1e-14)
        {
            low -= 0.05; high += 0.05;
        }
        else
        {
            double padding = (high - low) * 0.06;
            low -= padding; high += padding;
        }
        const double left = 72, right = 12, top = 7, bottom = 25;
        double plotWidth = width - left - right, plotHeight = height - top - bottom;
        double X(double x) => left + (x - settings.XMin) / (settings.XMax - settings.XMin) * plotWidth;
        double Y(double y) => top + (high - y / scale) / (high - low) * plotHeight;
        var grid = (Brush)FindResource("GridLineBrush");
        var text = (Brush)FindResource("MutedTextBrush");

        void Line(double x1, double y1, double x2, double y2, Brush brush, bool dashed = false)
        {
            var line = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = 1 };
            if (dashed) line.StrokeDashArray = new DoubleCollection { 5, 4 };
            Chart.Children.Add(line);
        }
        void Label(string label, double x, double y)
        {
            var block = new TextBlock { Text = label, FontSize = 10, Foreground = text };
            Canvas.SetLeft(block, x); Canvas.SetTop(block, y);
            Chart.Children.Add(block);
        }

        for (int i = 0; i <= 4; i++)
        {
            double u = i / 4.0, px = left + u * plotWidth, py = top + u * plotHeight;
            Line(left, py, width - right, py, grid);
            Line(px, top, px, height - bottom, grid);
            double y = (high - u * (high - low)) * scale;
            double x = settings.XMin + u * (settings.XMax - settings.XMin);
            Label(double.IsFinite(y) ? y.ToString("G4", CultureInfo.InvariantCulture) : "", 1, py - 5);
            Label(x.ToString("G4", CultureInfo.InvariantCulture), Math.Min(px, width - 58), height - 19);
        }
        foreach (double? limit in new[] { settings.YMin, settings.YMax })
            if (limit is double bound) Line(left, Y(bound), width - right, Y(bound), _failBrush, true);

        void Plot(Func<DesignSample, double?> select, Brush brush, bool dashed)
        {
            Polyline? path = null;
            foreach (DesignSample sample in scenario.Samples)
            {
                if (select(sample) is not double y) { path = null; continue; }
                if (path == null)
                {
                    path = new Polyline { Stroke = brush, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
                    if (dashed) path.StrokeDashArray = new DoubleCollection { 4, 3 };
                    Chart.Children.Add(path);
                }
                path.Points.Add(new Point(X(sample.X), Y(y)));
            }
        }
        Plot(s => s.Reference, _refBrush, true);
        Plot(s => s.Value, _valueBrush, false);
        foreach (DesignSample sample in scenario.Samples.Where(s => !s.Passed))
        {
            var dot = new Ellipse { Width = 5, Height = 5, Fill = _failBrush, ToolTip = $"x={Format(sample.X)} · {sample.Issue}" };
            Canvas.SetLeft(dot, X(sample.X) - 2.5);
            Canvas.SetTop(dot, (sample.Value is double y ? Y(y) : height - bottom) - 2.5);
            Chart.Children.Add(dot);
        }
    }

    private void ExportClick(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        var dialog = new SaveFileDialog { Title = "Export validation evidence", FileName = "design-validation",
            Filter = "Reproducible report (*.json)|*.json|All samples (*.csv)|*.csv", AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            string content = dialog.FilterIndex == 2 ? DesignValidation.ToCsv(_result)
                : JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, capturedAtUtc = _runTime, source = _ranSource?.Definition,
                    reference = _ranReference?.Definition, capturedParameters = _parameters,
                    method = "Uniform X sampling, inclusive endpoints; trend is per adjacent finite samples.",
                    result = _result
                }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(dialog.FileName, content, new UTF8Encoding(false));
            StatusText.Text = "Evidence exported.";
        }
        catch (Exception ex) { StatusText.Text = "Could not export: " + ex.Message; }
    }

    private void EngineClick(object sender, RoutedEventArgs e)
    {
        if (CurrentScenario is not DesignScenario scenario || scenario.Failed != 0) return;
        var points = scenario.Samples.Select(s => (s.X, s.Value!.Value)).ToArray();
        var dialog = new SaveFileDialog { Title = "Export selected passing setting (sampled curve)",
            FileName = "GraphCurveExport",
            Filter = "Unity C# (linear keys) (*.cs)|*.cs|Unreal CurveTable CSV (import as Linear) (*.csv)|*.csv", AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            string content = dialog.FilterIndex == 1 ? SampledCurveExport.Unity(points) : SampledCurveExport.Unreal(points);
            File.WriteAllText(dialog.FileName, content, new UTF8Encoding(false));
            StatusText.Text = "Selected setting exported. Interpolation is linear; only the sampled range is represented.";
        }
        catch (Exception ex) { StatusText.Text = "Could not export: " + ex.Message; }
    }
}
