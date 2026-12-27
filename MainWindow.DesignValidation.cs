using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;

namespace GraphCalculator;

internal sealed record ValidationSource(string Name, string Definition, double XMin, double XMax,
    Func<double, IDictionary<string, double>, double> Evaluate)
{
    public override string ToString() => Name;
}

internal sealed record ValidationParameter(string Name, double Minimum, double Maximum)
{
    public override string ToString() => Name;
}

public partial class MainWindow
{
    private void ShowPresetLibrary_Click(object sender, RoutedEventArgs e)
    {
        PresetLibraryExpander.IsExpanded = !PresetLibraryExpander.IsExpanded;
        if (PresetLibraryExpander.IsExpanded) PresetComboBox.Focus();
    }

    private void OpenDesignValidation_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var parameters = GetParameterValues();
            var sources = new List<ValidationSource>();
            int preferred = 0;
            var active = _activeExpressionBox?.DataContext as GraphExpression;
            int number = 0;
            foreach (GraphExpression item in Expressions)
            {
                number++;
                var compiled = item.Compiled;
                if (item.Kind != GraphExpressionKind.Scalar || compiled == null || compiled.DependsOnY) continue;
                try
                {
                    var minimum = CompileCheckBound(item.DomainMinX);
                    var maximum = CompileCheckBound(item.DomainMaxX);
                    double lo = _viewport.MinX, hi = _viewport.MaxX;
                    // A bound that is invalid today can become valid at another sweep setting.
                    try
                    {
                        lo = minimum?.Invoke(parameters) ?? lo;
                        hi = maximum?.Invoke(parameters) ?? hi;
                        if (!(lo < hi)) { lo = _viewport.MinX; hi = _viewport.MaxX; }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { lo = _viewport.MinX; hi = _viewport.MaxX; }
                    string label = item.Expression.Replace('\n', ' ').Replace('\r', ' ');
                    if (label.Length > 85) label = label[..82] + "...";
                    var source = new ValidationSource($"{number}. {label}",
                        compiled.Source + $"\nDomain X: {item.DomainMinX} .. {item.DomainMaxX}",
                        lo, hi, (x, vars) =>
                        {
                            double? lower = minimum?.Invoke(vars), upper = maximum?.Invoke(vars);
                            if (lower.HasValue && upper.HasValue && lower.Value >= upper.Value)
                                throw new InvalidOperationException("Invalid expression domain");
                            if ((lower.HasValue && x < lower.Value) || (upper.HasValue && x > upper.Value))
                                throw new InvalidOperationException("Outside expression domain");
                            return compiled.Evaluate(x, vars);
                        });
                    if (ReferenceEquals(item, active)) preferred = sources.Count;
                    sources.Add(source);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Preserve invalid bounds as an inspectable source rather than silently ignoring them.
                    string error = ex.Message;
                    sources.Add(new ValidationSource($"{number}. {item.Expression} (invalid domain)",
                        item.Expression, _viewport.MinX, _viewport.MaxX,
                        (_, _) => throw new InvalidOperationException(error)));
                }
            }

            // The curve evaluator captures keys and resolved tangents; later authoring cannot change a run.
            if (CurveKeys.Count >= 2 && CurveDesignerMath.HasDistinctX(CurveDesignerMath.Ordered(CurveKeys)))
            {
                var keys = CurveDesignerMath.Ordered(CurveKeys);
                var evaluate = CurveDesignerMath.CreateSnapshotEvaluator(keys, _curveBeforeMode, _curveAfterMode);
                if (_workspaceMode == WorkspaceMode.CurveDesigner) preferred = sources.Count;
                sources.Add(new ValidationSource($"Curve: {_activeCurveChannel?.Name ?? "Value"}",
                    CurveDesignerMath.BuildPiecewiseFormula(keys, _curveBeforeMode, _curveAfterMode),
                    keys[0].X, keys[^1].X, (x, _) => evaluate(x)));
            }

            if (sources.Count == 0)
            {
                MessageBox.Show(this, "Add a valid one-variable expression in Function Lab or at least two distinct keys in Curve Designer.",
                    "Design validation", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var sweepParameters = Parameters.Select(p => new ValidationParameter(p.Name, p.Minimum, p.Maximum)).ToList();
            double end = parameters["time"] + 1;
            if (end > parameters["time"])
                sweepParameters.Add(new ValidationParameter("time", parameters["time"], end));

            var dialog = new DesignValidationWindow(this, sources, parameters, sweepParameters, preferred);
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open design validation", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private Func<IDictionary<string, double>, double>? CompileCheckBound(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            if (!double.IsFinite(value)) throw new FormatException("Domain bound is not finite.");
            return _ => value;
        }

        var compiled = CalculatorEngine.Compile(ExpandSharedAssets(text));
        if (compiled.DependsOnX || compiled.DependsOnY) throw new FormatException("Domain bounds cannot depend on x or y.");
        return vars =>
        {
            double result = compiled.Evaluate(vars);
            if (!double.IsFinite(result)) throw new FormatException("Domain bound is not finite.");
            return result;
        };
    }
}
