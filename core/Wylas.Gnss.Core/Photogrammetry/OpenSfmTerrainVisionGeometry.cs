using System.Globalization;
using System.Text.Json;
using Wylas.Gnss.Core.Drone;
using Wylas.Gnss.Core.Projects;

namespace Wylas.Gnss.Core.Photogrammetry;

internal sealed record TerrainVisionCamera(string Name, Pix4dCalibration.Camera Camera);

internal sealed record TerrainVisionGeometryAudit(int ImageSamples, double MaximumPixelError, int PairSamples,
    double MaximumHorizontalErrorMetres, double MaximumVerticalErrorMetres, int NativeProjectionsOutsideImage)
{
    public double PixelTolerance => OpenSfmTerrainVisionGeometry.MaximumPixelError;
    public double HorizontalToleranceMetres => OpenSfmTerrainVisionGeometry.MaximumHorizontalErrorMetres;
    public double VerticalToleranceMetres => OpenSfmTerrainVisionGeometry.MaximumVerticalErrorMetres;
    public int RequiredGoodPairs => OpenSfmTerrainVisionGeometry.MinimumPairSamples;
    public double MinimumPairAngleDegrees => OpenSfmTerrainVisionGeometry.MinimumPairAngleDegrees;
}

internal sealed record TerrainVisionGeometryResult(IReadOnlyList<TerrainVisionCamera> Cameras, Pix4dPoint3 Offset,
    TerrainVisionGeometryAudit Audit);

/// <summary>Converts OpenSfM's metric camera frame to Terrain Vision's projected Brown camera model.</summary>
internal static class OpenSfmTerrainVisionGeometry
{
    internal const double MaximumPixelError = 0.5;
    internal const double MaximumHorizontalErrorMetres = 0.020;
    internal const double MaximumVerticalErrorMetres = 0.025;
    internal const int MinimumPairSamples = 10;
    internal const double MinimumPairAngleDegrees = 10;
    private const int SampleBinsAcrossImage = 3;
    private const int MaximumObserversPerSample = 16;

    internal static async Task<TerrainVisionGeometryResult> BuildAsync(OpenSfmCalibrationReview.Review review,
        string reconstructionPath, string tracksPath, int epsg, LinearUnit unit, CancellationToken token)
    {
        var groups = review.CameraModels.ToDictionary(model => model.Id, StringComparer.Ordinal);
        var nativeCameras = review.Images.Select(shot => NativeCamera(shot, groups[shot.CameraModel])).ToArray();
        if (nativeCameras.Length < 2)
            throw new InvalidDataException("Terrain Vision needs at least two registered original photos.");

        var samples = await ReadSamplesAsync(nativeCameras, reconstructionPath, tracksPath, token).ConfigureAwait(false);
        // Use a 1 m central difference for the local differential of the exact grid transform.
        Pix4dPoint3[] stencil = [default, new(.5, 0, 0), new(-.5, 0, 0), new(0, .5, 0), new(0, -.5, 0), new(0, 0, .5), new(0, 0, -.5)];
        var local = nativeCameras.SelectMany(shot => stencil.Select(delta => shot.Camera.Center + delta))
            .Concat(samples.Select(sample => sample.Point)).ToArray();
        var geographics = local.Select(point => OpenSfmCalibrationReview.ToGeographic(review, point)).ToArray();
        int sourceEpsg = review.CoordinateReferenceSystem switch
        {
            RtkIntakeCriteria.Nad83Crs => 6318,
            RtkIntakeCriteria.Wgs84Crs => 4326,
            _ => throw new InvalidDataException("Terrain Vision export requires a recognized geographic reconstruction datum.")
        };
        var xy = await ProjectCoordinateTools.TransformAsync(sourceEpsg, epsg,
            geographics.Select(point => ((decimal)point.Longitude, (decimal)point.Latitude)).ToArray(), token).ConfigureAwait(false);
        double metresPerUnit = (double)CoordinateUnits.Convert(1, unit, LinearUnit.Meter);
        var grid = xy.Select((point, i) => new Pix4dPoint3((double)point.East, (double)point.North,
            geographics[i].EllipsoidMetres / metresPerUnit)).ToArray();

        var offset = grid[0];
        var output = new TerrainVisionCamera[nativeCameras.Length];
        for (int i = 0; i < nativeCameras.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int start = i * stencil.Length;
            var camera = nativeCameras[i];
            var projected = ProjectCamera(camera.Camera, grid[start] - offset,
                grid[start + 1] - grid[start + 2], grid[start + 3] - grid[start + 4], grid[start + 5] - grid[start + 6]);
            output[i] = camera with { Camera = projected };
        }

        var audit = Audit(nativeCameras, output, samples, grid.AsSpan(stencil.Length * nativeCameras.Length), offset, metresPerUnit, token);
        if (audit.PairSamples < MinimumPairSamples || audit.MaximumPixelError > MaximumPixelError ||
            audit.MaximumHorizontalErrorMetres > MaximumHorizontalErrorMetres || audit.MaximumVerticalErrorMetres > MaximumVerticalErrorMetres)
            throw new InvalidDataException(FormattableString.Invariant(
                $"Terrain Vision grid camera validation did not pass. {audit.ImageSamples} observations, {audit.PairSamples} good-angle intersections, maximum {audit.MaximumPixelError:F3} px, {audit.MaximumHorizontalErrorMetres:F4} m horizontal and {audit.MaximumVerticalErrorMetres:F4} m Up."));
        return new(Array.AsReadOnly(output), offset, audit);
    }

    private static TerrainVisionCamera NativeCamera(OpenSfmCalibrationReview.PoseResidual shot, OpenSfmCalibrationReview.CameraModel model)
    {
        if (model.AdjustedOriginalImagePixels is not { Fx: > 0, Fy: > 0 } lens)
            throw new InvalidDataException($"Terrain Vision cannot represent the calibrated projection of '{shot.Image}'.");

        var x = Rotate(shot.WorldToCameraRotationRadians, new(1, 0, 0));
        var y = Rotate(shot.WorldToCameraRotationRadians, new(0, 1, 0));
        var z = Rotate(shot.WorldToCameraRotationRadians, new(0, 0, 1));
        return new(shot.Image, new(model.Width, model.Height, new(lens.Fx, 0, lens.Cx), new(0, lens.Fy, lens.Cy),
            new(lens.K1, lens.K2, lens.K3), lens.P1, lens.P2, shot.AdjustedEnuMetres,
            new(x.X, y.X, z.X), new(x.Y, y.Y, z.Y), new(x.Z, y.Z, z.Z)));
    }

    private static Pix4dPoint3 Rotate(Pix4dPoint3 rotation, Pix4dPoint3 point)
    {
        double angle = rotation.Length;
        if (angle == 0)
            return point;
        var axis = rotation * (1 / angle);
        var cross = axis.Cross(point);
        var (sine, cosine) = Math.SinCos(angle);
        return point + cross * sine + axis.Cross(cross) * (1 - cosine);
    }

    private static Pix4dCalibration.Camera ProjectCamera(Pix4dCalibration.Camera camera, Pix4dPoint3 center,
        Pix4dPoint3 east, Pix4dPoint3 north, Pix4dPoint3 up)
    {
        var inverse1 = north.Cross(up);
        double determinant = east.Dot(inverse1);
        if (!double.IsFinite(determinant) || determinant <= 1e-12)
            throw new InvalidDataException("The grid differential is singular or reverses the camera coordinate axes.");
        var inverse2 = up.Cross(east);
        var inverse3 = east.Cross(north);
        Pix4dPoint3 ToGridRow(Pix4dPoint3 row) => (inverse1 * row.X + inverse2 * row.Y + inverse3 * row.Z) * (1 / determinant);

        // RQ decomposition: decompose K R J^-1 bottom row first. R stays a proper rotation.
        var row3 = ToGridRow(camera.R3);
        var row2 = ToGridRow(camera.R2 * camera.K2.Y + camera.R3 * camera.K2.Z);
        var row1 = ToGridRow(camera.R1 * camera.K1.X + camera.R3 * camera.K1.Z);
        double scale = row3.Length;
        var rotation3 = row3 * (1 / scale);
        var perpendicular = row2 - rotation3 * row2.Dot(rotation3);
        var rotation2 = perpendicular * (1 / perpendicular.Length);
        var rotation1 = rotation2.Cross(rotation3);
        var k1 = new Pix4dPoint3(row1.Dot(rotation1), row1.Dot(rotation2), row1.Dot(rotation3)) * (1 / scale);
        var k2 = new Pix4dPoint3(0, perpendicular.Length, row2.Dot(rotation3)) * (1 / scale);
        if (!k1.Finite || !k2.Finite || k1.X <= 0 || k2.Y <= 0)
            throw new InvalidDataException("The local grid mapping cannot produce finite calibrated intrinsics.");

        // This exactly preserves Brown distortion under an isotropic change of normalized image scale.
        // Differential shear and higher-order map terms are audited against the original camera rays.
        double radialScale2 = (camera.K1.X / k1.X) * (camera.K2.Y / k2.Y);
        double tangentialScale = Math.Sqrt(radialScale2);
        var radial = new Pix4dPoint3(camera.Radial.X / radialScale2, camera.Radial.Y / (radialScale2 * radialScale2),
            camera.Radial.Z / (radialScale2 * radialScale2 * radialScale2));
        return camera with
        {
            Center = center, K1 = k1, K2 = k2, R1 = rotation1, R2 = rotation2, R3 = rotation3,
            Radial = radial, P1 = camera.P1 / tangentialScale, P2 = camera.P2 / tangentialScale
        };
    }

    private sealed record Sample(Pix4dPoint3 Point, List<int> Observers);

    private static async Task<Sample[]> ReadSamplesAsync(TerrainVisionCamera[] cameras, string reconstructionPath,
        string tracksPath, CancellationToken token)
    {
        using var file = File.OpenRead(reconstructionPath);
        using var doc = await JsonDocument.ParseAsync(file, cancellationToken: token).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != 1)
            throw new InvalidDataException("Terrain Vision export needs one connected sparse reconstruction.");
        var points = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var point in doc.RootElement[0].GetProperty("points").EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            points.Add(point.Name, point.Value.GetProperty("coordinates"));
        }
        var indices = cameras.Select((camera, index) => (camera.Name, index)).ToDictionary(row => row.Name, row => row.index, StringComparer.Ordinal);
        var bins = new (string? Track, double Priority)[cameras.Length, SampleBinsAcrossImage * SampleBinsAcrossImage];
        using (var reader = File.OpenText(tracksPath))
        {
            if (await reader.ReadLineAsync(token).ConfigureAwait(false) != "OPENSFM_TRACKS_VERSION_v2")
                throw new InvalidDataException("Terrain Vision validation needs the OpenSfM v2 original-image track list.");
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is string line)
            {
                var fields = line.Split('\t', 6);
                if (fields.Length != 6 || !indices.TryGetValue(fields[0], out int index) || !points.ContainsKey(fields[1]))
                    continue;
                if (!double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                    !double.TryParse(fields[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) || !double.IsFinite(x) || !double.IsFinite(y))
                    throw new InvalidDataException("A reconstructed Terrain Vision track contains an invalid original-image coordinate.");
                var camera = cameras[index].Camera;
                double size = Math.Max(camera.Width, camera.Height);
                double binX = SampleBinsAcrossImage * (0.5 + x * size / camera.Width);
                double binY = SampleBinsAcrossImage * (0.5 + y * size / camera.Height);
                int column = Math.Clamp((int)binX, 0, SampleBinsAcrossImage - 1);
                int row = Math.Clamp((int)binY, 0, SampleBinsAcrossImage - 1);
                int cell = row * SampleBinsAcrossImage + column;
                double targetX = column == 0 ? 0.15 : column == SampleBinsAcrossImage - 1 ? 0.85 : 0.5;
                double targetY = row == 0 ? 0.15 : row == SampleBinsAcrossImage - 1 ? 0.85 : 0.5;
                double priority = double.Hypot(binX - column - targetX, binY - row - targetY);
                if (bins[index, cell].Track is null || priority < bins[index, cell].Priority)
                    bins[index, cell] = (fields[1], priority);
            }
        }

        var selected = new Dictionary<string, Sample>(StringComparer.Ordinal);
        for (int i = 0; i < cameras.Length; i++)
        {
            bool any = false;
            for (int k = 0; k < SampleBinsAcrossImage * SampleBinsAcrossImage; k++)
            {
                if (bins[i, k].Track is not string track)
                    continue;
                any = true;
                if (!selected.TryGetValue(track, out var sample))
                {
                    var point = points[track];
                    if (point.GetArrayLength() != 3)
                        throw new InvalidDataException("A Terrain Vision sparse sample lacks three coordinates.");
                    var position = new Pix4dPoint3(point[0].GetDouble(), point[1].GetDouble(), point[2].GetDouble());
                    if (!position.Finite)
                        throw new InvalidDataException("A Terrain Vision sparse sample has non-finite coordinates.");
                    selected.Add(track, sample = new(position, []));
                }
                if (!sample.Observers.Contains(i))
                    sample.Observers.Add(i);
            }
            if (!any)
                throw new InvalidDataException($"No reconstructed original-image sample is available for '{cameras[i].Name}'.");
        }

        using (var reader = File.OpenText(tracksPath))
        {
            _ = await reader.ReadLineAsync(token).ConfigureAwait(false);
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is string line)
            {
                var fields = line.Split('\t', 3);
                if (fields.Length < 3 || !selected.TryGetValue(fields[1], out var sample) || sample.Observers.Count >= MaximumObserversPerSample ||
                    !indices.TryGetValue(fields[0], out int index) || sample.Observers.Contains(index))
                    continue;
                sample.Observers.Add(index);
            }
        }
        return selected.Values.ToArray();
    }

    private static TerrainVisionGeometryAudit Audit(TerrainVisionCamera[] native, TerrainVisionCamera[] output,
        Sample[] samples, ReadOnlySpan<Pix4dPoint3> projected, Pix4dPoint3 offset, double metresPerUnit, CancellationToken token)
    {
        int observations = 0, pairs = 0, outsideImage = 0;
        double pixelError = 0, horizontalError = 0, verticalError = 0;
        var verified = new bool[native.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var sample = samples[i];
            var target = projected[i] - offset;
            var rays = new List<(Pix4dPoint3 Center, Pix4dPoint3 Direction)>(sample.Observers.Count);
            foreach (int index in sample.Observers)
            {
                var nativeCamera = native[index].Camera;
                var exportedCamera = output[index].Camera;
                if (nativeCamera.Project(sample.Point) is not { } original)
                {
                    outsideImage++;
                    continue;
                }
                if (exportedCamera.ProjectUnbounded(target) is not { } replay || !double.IsFinite(replay.X) || !double.IsFinite(replay.Y))
                    throw new InvalidDataException($"The Terrain Vision camera could not reproject a visible sample for '{native[index].Name}'.");
                verified[index] = true;
                observations++;
                pixelError = Math.Max(pixelError, double.Hypot(replay.X - original.X, replay.Y - original.Y));
                var direction = exportedCamera.Unproject(original);
                rays.Add((exportedCamera.Center, direction * (1 / direction.Length)));
            }

            double best = Math.Pow(Math.Sin(MinimumPairAngleDegrees * Math.PI / 180), 2);
            Pix4dPoint3? intersection = null;
            for (int a = 0; a < rays.Count; a++)
                for (int b = a + 1; b < rays.Count; b++)
                {
                    var first = rays[a];
                    var second = rays[b];
                    var cross = first.Direction.Cross(second.Direction);
                    double sineSquared = cross.Dot(cross);
                    if (sineSquared < best)
                        continue;
                    double cosine = first.Direction.Dot(second.Direction);
                    var separation = second.Center - first.Center;
                    double s = separation.Dot(first.Direction), t = separation.Dot(second.Direction);
                    double distance1 = (s - cosine * t) / sineSquared;
                    double distance2 = (cosine * s - t) / sineSquared;
                    if (distance1 <= 0 || distance2 <= 0)
                        continue;
                    best = sineSquared;
                    intersection = (first.Center + first.Direction * distance1 + second.Center + second.Direction * distance2) * .5;
                }

            if (intersection is not { } point)
                continue;
            pairs++;
            var residual = (point - target) * metresPerUnit;
            horizontalError = Math.Max(horizontalError, double.Hypot(residual.X, residual.Y));
            verticalError = Math.Max(verticalError, Math.Abs(residual.Z));
        }
        int missing = Array.IndexOf(verified, false);
        if (missing >= 0)
            throw new InvalidDataException($"No visible original-image geometry was verified for '{native[missing].Name}'.");
        return new(observations, pixelError, pairs, horizontalError, verticalError, outsideImage);
    }
}
