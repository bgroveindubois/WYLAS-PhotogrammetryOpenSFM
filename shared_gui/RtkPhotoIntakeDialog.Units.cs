using System.Globalization;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class RtkPhotoIntakeDialog
{
    private LinearUnit horizontalDisplayUnit = LinearUnit.Meter;
    private LinearUnit verticalDisplayUnit = LinearUnit.Meter;
    private bool projectUnitsReady;
    private string? projectUnitIssue;
    private Task? projectUnitSetup;
    private CancellationTokenSource? projectUnitLookup;

    private void InitializeProjectDisplayUnits(ProjectCrs? resolvedProjectGrid)
    {
        var output = configuredProject?.OutputReference;
        verticalDisplayUnit = output?.HeightUnit ?? LinearUnit.Meter;
        if (output?.HorizontalEpsg is not int epsg)
        {
            projectUnitsReady = true;
            return;
        }
        if (resolvedProjectGrid?.Epsg == epsg)
        {
            horizontalDisplayUnit = resolvedProjectGrid.NativeUnit;
            projectUnitsReady = true;
        }
    }

    private Task EnsureProjectDisplayUnitsAsync() => projectUnitsReady ? Task.CompletedTask :
        projectUnitSetup ??= ResolveProjectDisplayUnitsAsync();

    private async Task ResolveProjectDisplayUnitsAsync()
    {
        if (configuredProject?.OutputReference?.HorizontalEpsg is not int epsg)
            return;

        using var lookup = new CancellationTokenSource();
        projectUnitLookup = lookup;
        try
        {
            var (grid, _) = await ProjectCoordinateTools.DefinePhotogrammetryProjectGridAsync(epsg, lookup.Token);
            if (lookup.IsCancellationRequested || IsDisposed)
                return;
            horizontalDisplayUnit = grid.NativeUnit;
            projectUnitsReady = true;
            SetReportedLimits(DefaultHorizontalSigmaMetres, DefaultVerticalSigmaMetres);
            UpdateMeasurementLabels();
            ResetReview();
        }
        catch (OperationCanceledException) when (lookup.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsIntakeError(error) || error is System.Text.Json.JsonException or KeyNotFoundException)
        {
            if (!IsDisposed)
            {
                projectUnitIssue = $"Project coordinate units could not be resolved. {error.Message}";
                ResetReview();
            }
        }
        finally
        {
            projectUnitLookup = null;
        }
    }

    private void UpdateMeasurementLabels()
    {
        string xy = UnitLabel(horizontalDisplayUnit);
        string z = UnitLabel(verticalDisplayUnit);
        horizontalUnitLabel.Text = projectUnitsReady ? $"Horizontal σ ({xy})" : "Horizontal σ";
        verticalUnitLabel.Text = projectUnitsReady ? $"Vertical σ ({z})" : "Vertical σ";
        horizontal.AccessibleName = $"Maximum reported horizontal sigma ({xy})";
        vertical.AccessibleName = $"Maximum reported vertical sigma ({z})";
        horizontal.Enabled = vertical.Enabled = projectUnitsReady;
        roster.Columns[10].HeaderText = $"Source height ({UnitLabel(imageReference.HeightUnit)})";
        roster.Columns[11].HeaderText = $"East σ ({xy})";
        roster.Columns[12].HeaderText = $"North σ ({xy})";
        roster.Columns[13].HeaderText = $"Horizontal σ ({xy})";
        roster.Columns[14].HeaderText = $"Up σ ({z})";
        roster.Columns[16].HeaderText = $"Normalized ellipsoid h ({z})";
    }

    private void SetReportedLimits(double horizontalMetres, double verticalMetres)
    {
        if (!projectUnitsReady)
            return;
        SetLimit(horizontal, horizontalMetres, horizontalDisplayUnit);
        SetLimit(vertical, verticalMetres, verticalDisplayUnit);
    }

    private static void SetLimit(TextBox field, double metres, LinearUnit unit)
    {
        string display = DisplayLength(metres, unit)!;
        // Keep the exact SI limit for an unchanged displayed value so rounding cannot change admission.
        field.Tag = new SeededLimit(display, metres);
        field.Text = display;
    }

    private static bool TryReadLimit(TextBox field, LinearUnit unit, out double metres)
    {
        metres = 0;
        if (field.Tag is SeededLimit seed && field.Text == seed.DisplayText)
            metres = seed.Metres;
        else if (double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value))
            metres = value * MetresPerDisplayUnit(unit);
        return double.IsFinite(metres) && metres > 0;
    }

    private static string? DisplayLength(double? metres, LinearUnit unit) => metres is { } value && double.IsFinite(value)
        ? (value / MetresPerDisplayUnit(unit)).ToString("0.000######", CultureInfo.CurrentCulture) : null;

    private static double MetresPerDisplayUnit(LinearUnit unit) => (double)CoordinateUnits.Convert(1m, unit, LinearUnit.Meter);

    private static string UnitLabel(LinearUnit unit) => CoordinateUnits.Symbol(unit);

    internal bool VerifyIntakeDisplayUnitsForSmoke(LinearUnit expectedHorizontal, LinearUnit expectedVertical)
    {
        string xy = UnitLabel(expectedHorizontal);
        string z = UnitLabel(expectedVertical);
        if (!projectUnitsReady || horizontalUnitLabel.Text != $"Horizontal σ ({xy})" || verticalUnitLabel.Text != $"Vertical σ ({z})" ||
            roster.Columns[10].HeaderText != "Source height (m)" || roster.Columns[13].HeaderText != $"Horizontal σ ({xy})" ||
            roster.Columns[14].HeaderText != $"Up σ ({z})" || roster.Columns[16].HeaderText != $"Normalized ellipsoid h ({z})" ||
            !double.TryParse(horizontal.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double horizontalDefault) ||
            !double.TryParse(vertical.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double verticalDefault) ||
            Math.Abs(horizontalDefault * ExpectedScale(expectedHorizontal) - DefaultHorizontalSigmaMetres) > 1e-9 ||
            Math.Abs(verticalDefault * ExpectedScale(expectedVertical) - DefaultVerticalSigmaMetres) > 1e-9 ||
            !TryReadCriteria(out var defaults) || defaults is not { MaximumHorizontalSigmaMetres: DefaultHorizontalSigmaMetres,
                MaximumVerticalSigmaMetres: DefaultVerticalSigmaMetres, SourceHeightUnit: LinearUnit.Meter })
            return false;

        horizontal.Text = "1";
        vertical.Text = "2";
        bool edited = TryReadCriteria(out var criteria) && criteria is not null &&
            Math.Abs(criteria.MaximumHorizontalSigmaMetres - ExpectedScale(expectedHorizontal)) < 1e-12 &&
            Math.Abs(criteria.MaximumVerticalSigmaMetres - 2 * ExpectedScale(expectedVertical)) < 1e-12 &&
            criteria.SourceHeightUnit == LinearUnit.Meter;
        SetReportedLimits(DefaultHorizontalSigmaMetres, DefaultVerticalSigmaMetres);
        return edited;

        static double ExpectedScale(LinearUnit unit) => unit switch
        {
            LinearUnit.InternationalFoot => 0.3048,
            LinearUnit.UsSurveyFoot => 1200d / 3937,
            _ => 1
        };
    }

    private sealed record SeededLimit(string DisplayText, double Metres);
}
