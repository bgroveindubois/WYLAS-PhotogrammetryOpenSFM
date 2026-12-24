using System.Globalization;
using Wylas.Gnss.Core.Photogrammetry;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Desktop;

internal sealed partial class RtkPhotoIntakeDialog
{
    private const int Nad83Epsg = 6319;
    private const int Wgs84Epsg = 4979;
    private const double DefaultHorizontalSigmaMetres = 0.130;
    private const double DefaultVerticalSigmaMetres = 0.170;
    private const decimal DefaultNad83Epoch = 2010.0m;
    private const string Nad83Name = "NAD83(2011)";
    private const string Wgs84Name = "WGS 84";
    private string defaultReferenceEvidence = string.Empty;
    private PhotogrammetryReferenceSelection imageReference = new(Nad83Epsg, Nad83Name, true, null,
        LinearUnit.Meter, ProjectGeoid.NoneEllipsoidal);

    private RtkPhotoCoordinateReference DeclaredCoordinateReference => imageReference.Epsg == Nad83Epsg
        ? RtkPhotoCoordinateReference.Nad83_2011 : RtkPhotoCoordinateReference.Wgs84;

    private void SetInitialReference(bool useWgs84)
    {
        if (useWgs84)
            imageReference = new(Wgs84Epsg, Wgs84Name, true, null, LinearUnit.Meter, ProjectGeoid.NoneEllipsoidal);
        SetReportedLimits(DefaultHorizontalSigmaMetres, DefaultVerticalSigmaMetres);
        epoch.Text = useWgs84 ? string.Empty : DefaultNad83Epoch.ToString("0.0", CultureInfo.CurrentCulture);
        SelectPositionSource(DefaultPositionSourceFor(DeclaredCoordinateReference));
        ShowImageReference();
    }

    private PhotogrammetryReferenceOptions ImageReferenceOptions() => new("Image import reference",
            "Confirm the reference of the positions stored in the JPEGs. Longitude and latitude use decimal degrees. Preserve ellipsoid height when that is what the JPEGs contain.",
            [new(Nad83Epsg, Nad83Name, IsGeographic: true), new(Wgs84Epsg, Wgs84Name, IsGeographic: true)],
            [ProjectGeoid.NoneEllipsoidal, ProjectGeoid.Geoid18Navd88], imageReference.Epsg, imageReference.Geoid, imageReference.HeightUnit,
            ApplyText: "Use image reference",
            SelectionIssue: selection => selection.Epsg == Wgs84Epsg && selection.Geoid == ProjectGeoid.Geoid18Navd88
                ? "Select NAD83(2011) to use NAVD88 / GEOID18 CONUS." : null);

    private void ChooseImageReference()
    {
        using var selector = new PhotogrammetryReferenceSelector(ImageReferenceOptions());
        if (selector.ShowDialog(this) != DialogResult.OK || selector.Selection is not { } selected)
            return;
        bool changedDatum = imageReference.Epsg != selected.Epsg;
        bool changedHeight = imageReference.HeightUnit != selected.HeightUnit || imageReference.Geoid != selected.Geoid;
        imageReference = selected;
        if (changedDatum || changedHeight)
            evidence.Clear();
        if (changedDatum)
            epoch.Text = selected.Epsg == Nad83Epsg ? DefaultNad83Epoch.ToString("0.0", CultureInfo.CurrentCulture) : string.Empty;
        if (selected.Geoid == ProjectGeoid.Geoid18Navd88 || selected.HeightUnit != LinearUnit.Meter)
            SelectPositionSource(RtkPhotoPositionSource.ExifGps);
        else if (changedDatum)
            SelectPositionSource(DefaultPositionSourceFor(DeclaredCoordinateReference));
        ShowImageReference();
        confirmCoordinates.Checked = false;
        ResetReview();
    }

    private void SetReferenceFromCriteria(RtkIntakeCriteria criteria)
    {
        bool nad83 = criteria.CoordinateReference == RtkPhotoCoordinateReference.Nad83_2011;
        imageReference = new(nad83 ? Nad83Epsg : Wgs84Epsg, nad83 ? Nad83Name : Wgs84Name, true, null,
            criteria.SourceHeightUnit, criteria.SourceGeoid);
        ShowImageReference();
    }

    private void ShowImageReference()
    {
        bool useGeoid = imageReference.Geoid == ProjectGeoid.Geoid18Navd88;
        string height = useGeoid ? "NAVD88 / GEOID18 CONUS" : "ellipsoid height";
        int? epsg = useGeoid ? 6349 : imageReference.Epsg;
        referenceSummary.Text = $"EPSG:{epsg} · {imageReference.CrsName} · degrees · {height} ({PhotoUnits.UnitLabel(imageReference.HeightUnit)})";
        UpdateMeasurementLabels();
        UpdateDefaultReferenceEvidence();
    }

    private void UpdateDefaultReferenceEvidence()
    {
        if (referenceSummary.TextLength == 0 || positionSource.SelectedItem is not PositionChoice source)
            return;
        bool useDefault = string.IsNullOrWhiteSpace(evidence.Text) || evidence.Text == defaultReferenceEvidence;
        string declaredEpoch = string.IsNullOrWhiteSpace(epoch.Text) ? "epoch undeclared" : $"epoch {epoch.Text.Trim()}";
        string position = source.Source == RtkPhotoPositionSource.ExifGps ? "JPEG EXIF GPS" : "DJI XMP GPS";
        defaultReferenceEvidence = $"Image reference selected by operator: {referenceSummary.Text} · {declaredEpoch} · {position}.";
        if (useDefault)
            evidence.Text = defaultReferenceEvidence;
    }

    internal bool RunImportReferenceSmoke(IWin32Window owner, string favoritesPath)
    {
        if (!TryReadCriteria(out var defaults) || defaults is null || confirmCoordinates.Checked ||
            !defaults.CoordinateEvidence.Contains(referenceSummary.Text, StringComparison.Ordinal) ||
            defaults is not { MaximumHorizontalSigmaMetres: DefaultHorizontalSigmaMetres,
                MaximumVerticalSigmaMetres: DefaultVerticalSigmaMetres, CoordinateEpoch: DefaultNad83Epoch,
                CoordinateReference: RtkPhotoCoordinateReference.Nad83_2011, PositionSource: RtkPhotoPositionSource.ExifGps,
                SourceHeightUnit: LinearUnit.Meter, SourceGeoid: ProjectGeoid.NoneEllipsoidal })
            return false;
        using var selector = new PhotogrammetryReferenceSelector(ImageReferenceOptions(), favoritesPath);
        return selector.RunSelectionSmoke(owner, Nad83Epsg, LinearUnit.InternationalFoot, ProjectGeoid.Geoid18Navd88) &&
            selector.Selection is { IsGeographic: true, HorizontalUnit: null, HeightUnit: LinearUnit.InternationalFoot,
                Geoid: ProjectGeoid.Geoid18Navd88 };
    }
}
