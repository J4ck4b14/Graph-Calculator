using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace GraphCalculator;

public enum SampleTrend { Any, NonDecreasing, NonIncreasing }

public sealed record DesignCheckSettings(
    double XMin, double XMax, int Samples, double? YMin, double? YMax,
    SampleTrend Trend, double TrendTolerance, double ComparisonTolerance,
    string? SweepParameter = null, double SweepMin = 0, double SweepMax = 0, int SweepSteps = 1);

public sealed record DesignSample(double X, double? Value, double? Reference, double? AbsoluteError, string Issue)
{
    public bool Passed => Issue.Length == 0;
}

public sealed record DesignScenario(double? SweepValue, IReadOnlyList<DesignSample> Samples)
{
    public int Failed => Samples.Count(s => !s.Passed);
    public double? Minimum => Samples.Select(s => s.Value).Where(v => v.HasValue).Min();
    public double? Maximum => Samples.Select(s => s.Value).Where(v => v.HasValue).Max();
    public double? MaxError => Samples.Select(s => s.AbsoluteError).Where(v => v.HasValue).Max();
}

public sealed record DesignCheckResult(DesignCheckSettings Settings, IReadOnlyList<DesignScenario> Scenarios)
{
    public int Total => Scenarios.Sum(s => s.Samples.Count);
    public int Failed => Scenarios.Sum(s => s.Failed);
    public bool Passed => Failed == 0;
}

public static class DesignValidation
{
    public const int MaxTotalSamples = 40_000;

    public static void ValidateSettings(DesignCheckSettings s, IDictionary<string, double> parameters)
    {
        if (!double.IsFinite(s.XMin) || !double.IsFinite(s.XMax) || s.XMin >= s.XMax ||
            !double.IsFinite(s.XMax - s.XMin))
            throw new ArgumentException("X maximum must exceed X minimum; the interval must be finite.");
        if (s.Samples < 2 || s.Samples > 2001)
            throw new ArgumentException("Use 2–2001 X samples (including both endpoints).");
        if ((s.YMin.HasValue && !double.IsFinite(s.YMin.Value)) ||
            (s.YMax.HasValue && !double.IsFinite(s.YMax.Value)) ||
            (s.YMin.HasValue && s.YMax.HasValue && s.YMin.Value > s.YMax.Value))
            throw new ArgumentException("Output limits must be finite and ordered.");
        if (!Enum.IsDefined(s.Trend) || !double.IsFinite(s.TrendTolerance) || s.TrendTolerance < 0 ||
            !double.IsFinite(s.ComparisonTolerance) || s.ComparisonTolerance < 0)
            throw new ArgumentException("Tolerances must be finite and non-negative.");
        if (parameters.Any(p => !double.IsFinite(p.Value)))
            throw new ArgumentException("All captured parameters must be finite.");
        if (s.SweepParameter != null)
        {
            if (!parameters.ContainsKey(s.SweepParameter) ||
                s.SweepParameter.Equals("x", StringComparison.OrdinalIgnoreCase) ||
                s.SweepParameter.Equals("y", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a captured non-coordinate parameter.");
            if (!double.IsFinite(s.SweepMin) || !double.IsFinite(s.SweepMax) ||
                !double.IsFinite(s.SweepMax - s.SweepMin) || s.SweepMin >= s.SweepMax ||
                s.SweepSteps < 2 || s.SweepSteps > 51)
                throw new ArgumentException("Use an increasing finite sweep interval and 2–51 settings.");
        }
        if ((long)s.Samples * (s.SweepParameter == null ? 1 : s.SweepSteps) > MaxTotalSamples)
            throw new ArgumentException($"Limit each run to {MaxTotalSamples:N0} samples.");
    }

    public static DesignCheckResult Run(DesignCheckSettings settings,
        Func<double, IDictionary<string, double>, double> evaluate,
        IDictionary<string, double> parameters,
        Func<double, IDictionary<string, double>, double>? reference = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(evaluate);
        ValidateSettings(settings, parameters);
        var scenarios = new List<DesignScenario>();
        int scenarioCount = settings.SweepParameter == null ? 1 : settings.SweepSteps;
        for (int k = 0; k < scenarioCount; k++)
        {
            cancellation.ThrowIfCancellationRequested();
            var variables = new Dictionary<string, double>(parameters, StringComparer.OrdinalIgnoreCase);
            double? sweepValue = null;
            if (settings.SweepParameter is string parameter)
            {
                sweepValue = At(settings.SweepMin, settings.SweepMax, k, scenarioCount);
                if (k > 0 && sweepValue.Value <= scenarios[^1].SweepValue!.Value)
                    throw new ArgumentException("Sweep settings collapse at double precision.");
                variables[parameter] = sweepValue.Value;
                if (parameter.Equals("time", StringComparison.OrdinalIgnoreCase)) variables["t"] = sweepValue.Value;
                if (parameter.Equals("t", StringComparison.OrdinalIgnoreCase)) variables["time"] = sweepValue.Value;
            }

            var samples = new List<DesignSample>(settings.Samples);
            double? previous = null;
            for (int i = 0; i < settings.Samples; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                double x = At(settings.XMin, settings.XMax, i, settings.Samples);
                if (i > 0 && x <= samples[^1].X)
                    throw new ArgumentException("X samples collapse at double precision.");
                var issues = new List<string>(4);
                double? actual = Evaluate(evaluate, x, variables, "Value", issues);
                double? expected = reference == null ? null : Evaluate(reference, x, variables, "Reference", issues);
                double? error = null;
                if (actual is double y)
                {
                    if (settings.YMin is double lo && y < lo) issues.Add("Below minimum");
                    if (settings.YMax is double hi && y > hi) issues.Add("Above maximum");
                    if (previous is double prev)
                    {
                        if (settings.Trend == SampleTrend.NonDecreasing && y < prev && prev - y > settings.TrendTolerance)
                            issues.Add("Decreases");
                        if (settings.Trend == SampleTrend.NonIncreasing && y > prev && y - prev > settings.TrendTolerance)
                            issues.Add("Increases");
                    }
                    if (expected is double r)
                    {
                        double difference = Math.Abs(y - r);
                        if (!double.IsFinite(difference)) issues.Add("Comparison error overflow");
                        else
                        {
                            error = difference;
                            if (difference > settings.ComparisonTolerance) issues.Add("Reference mismatch");
                        }
                    }
                }
                samples.Add(new DesignSample(x, actual, expected, error, string.Join("; ", issues)));
                previous = actual; // Do not infer the trend across an undefined interval.
            }
            scenarios.Add(new DesignScenario(sweepValue, samples.AsReadOnly()));
        }
        return new DesignCheckResult(settings, scenarios.AsReadOnly());
    }

    private static double At(double min, double max, int i, int count) =>
        i == 0 ? min : i == count - 1 ? max : min + (max - min) * (i / (count - 1.0));

    private static double? Evaluate(Func<double, IDictionary<string, double>, double> evaluator,
        double x, IDictionary<string, double> vars, string role, List<string> issues)
    {
        try
        {
            double value = evaluator(x, vars);
            if (double.IsFinite(value)) return value;
            issues.Add(role + " is not finite");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { issues.Add(role + ": " + ex.Message); }
        return null;
    }

    public static string ToCsv(DesignCheckResult result)
    {
        var sb = new StringBuilder("scenario,sweep_value,x,value,reference,absolute_error,passed,issue\r\n");
        for (int i = 0; i < result.Scenarios.Count; i++)
        {
            DesignScenario scenario = result.Scenarios[i];
            foreach (DesignSample row in scenario.Samples)
                sb.Append(i + 1).Append(',').Append(Number(scenario.SweepValue)).Append(',')
                  .Append(Number(row.X)).Append(',').Append(Number(row.Value)).Append(',')
                  .Append(Number(row.Reference)).Append(',').Append(Number(row.AbsoluteError)).Append(',')
                  .Append(row.Passed ? "true" : "false").Append(',').Append(Quote(row.Issue)).Append("\r\n");
        }
        return sb.ToString();
    }

    internal static string Number(double? value) => value.HasValue ? value.Value.ToString("R", CultureInfo.InvariantCulture) : "";
    private static string Quote(string value)
    {
        // Keep diagnostic strings inert when opened in a spreadsheet.
        if (value.Length > 0 && "=+-@\t\r\n".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}

/// <summary>Portable, piecewise-linear exports. Reject gaps and float precision collapse instead of hiding them.</summary>
public static class SampledCurveExport
{
    public static void Validate(IReadOnlyList<(double X, double Y)> points, bool singlePrecision)
    {
        if (points.Count < 2) throw new ArgumentException("At least two samples are required.");
        double previous = double.NegativeInfinity;
        foreach (var (x, y) in points)
        {
            double time = singlePrecision ? (float)x : x;
            double value = singlePrecision ? (float)y : y;
            if (!double.IsFinite(time) || !double.IsFinite(value) || time <= previous)
                throw new ArgumentException("Samples must be finite and strictly ordered at the target precision. Reduce the X range or sample count.");
            previous = time;
        }
    }

    public static string Unity(IReadOnlyList<(double X, double Y)> points)
    {
        Validate(points, true);
        float[] x = points.Select(p => (float)p.X).ToArray();
        float[] y = points.Select(p => (float)p.Y).ToArray();
        float Slope(int i)
        {
            float slope = (float)(((double)y[i + 1] - y[i]) / ((double)x[i + 1] - x[i]));
            if (!float.IsFinite(slope)) throw new ArgumentException("The segment slope exceeds float precision.");
            return slope;
        }
        string F(float value) => value.ToString("R", CultureInfo.InvariantCulture) + "f";
        var sb = new StringBuilder("using UnityEngine;\n\n// Linear interpolation between sampled keys. Outside the sampled range: clamp.\npublic static class GraphCurveExport\n{\n    public static AnimationCurve Create()\n    {\n        var curve = new AnimationCurve(\n");
        for (int i = 0; i < points.Count; i++)
        {
            float incoming = Slope(Math.Max(0, i - 1));
            float outgoing = Slope(Math.Min(i, points.Count - 2));
            sb.Append($"            new Keyframe({F(x[i])}, {F(y[i])}, {F(incoming)}, {F(outgoing)})")
              .AppendLine(i == points.Count - 1 ? "" : ",");
        }
        sb.Append("        );\n        curve.preWrapMode = WrapMode.ClampForever;\n        curve.postWrapMode = WrapMode.ClampForever;\n        return curve;\n    }\n}\n");
        return sb.ToString();
    }

    public static string Unreal(IReadOnlyList<(double X, double Y)> points)
    {
        Validate(points, true);
        string F(double value) => ((float)value).ToString("R", CultureInfo.InvariantCulture);
        return "Name," + string.Join(",", points.Select(p => F(p.X))) +
            "\r\nCurve," + string.Join(",", points.Select(p => F(p.Y))) + "\r\n";
    }
}
