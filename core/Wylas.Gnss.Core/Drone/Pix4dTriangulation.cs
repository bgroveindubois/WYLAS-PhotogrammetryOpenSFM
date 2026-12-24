namespace Wylas.Gnss.Core.Drone;

public sealed record Pix4dPhotoMark(string ImageName, Pix4dPixel Pixel, string? PhotoSha256 = null);

/// <summary>Least-squares intersection of marked photo rays. Fit diagnostics describe precision within the calibration.</summary>
public sealed record Pix4dFeatureFit(Pix4dPoint3 OutputPoint, double ReprojectionPixels, double RayAngleDegrees,
    double RayGap, IReadOnlyList<Pix4dPhotoMark> Marks, string CalibrationSha256);

public static class Pix4dTriangulation
{
    public const double MinimumRayAngleDegrees = 1;
    public const double MaximumReprojectionPixels = 10;

    /// <param name="calibration">Selected flight's optimized PIX4Dmapper calibration.</param>
    /// <param name="marks">Pixels in two or more distinct full-resolution original photos.</param>
    /// <param name="horizontalScale">Common length units per native horizontal unit.</param>
    /// <param name="verticalScale">Common length units per native vertical unit.</param>
    public static Pix4dFeatureFit Solve(Pix4dCalibration calibration, IReadOnlyList<Pix4dPhotoMark> marks,
        double horizontalScale = 1, double verticalScale = 1) => Solve(calibration.GetCamera, calibration.OutputOffset,
            calibration.Sha256, marks, horizontalScale, verticalScale);

    internal static Pix4dFeatureFit Solve(Func<string, Pix4dCalibration.Camera> getCamera, Pix4dPoint3 outputOffset,
        string calibrationSha256, IReadOnlyList<Pix4dPhotoMark> marks, double horizontalScale = 1, double verticalScale = 1)
    {
        if (marks.Count < 2 || marks.Select(mark => mark.ImageName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != marks.Count)
            throw new InvalidDataException("Mark the same feature in two or more different calibrated photos.");
        if (!double.IsFinite(horizontalScale) || horizontalScale <= 0 || !double.IsFinite(verticalScale) || verticalScale <= 0)
            throw new InvalidDataException("Photo ray geometry requires positive finite coordinate scales.");

        var rays = marks.Select(mark =>
        {
            var camera = getCamera(mark.ImageName);
            var direction = Scale(camera.Unproject(mark.Pixel));
            if (!direction.Finite || !(direction.Length > 0) || !double.IsFinite(direction.Length))
                throw new InvalidDataException($"Photo '{mark.ImageName}' has an invalid ray direction.");
            return (Center: Scale(camera.Center), Direction: direction * (1 / direction.Length));
        }).ToArray();
        double largestAngle = 0;
        for (int i = 0; i < rays.Length; i++)
            for (int j = i + 1; j < rays.Length; j++)
            {
                var first = rays[i].Direction;
                var second = rays[j].Direction;
                largestAngle = Math.Max(largestAngle, Math.Atan2(first.Cross(second).Length, Math.Abs(first.Dot(second))) * 180 / Math.PI);
            }
        if (largestAngle < MinimumRayAngleDegrees)
            throw new InvalidDataException($"The photo rays intersect at less than {MinimumRayAngleDegrees}°. Choose views farther apart.");

        // Sum the orthogonal projectors to minimize squared distances to every marked ray.
        var equations = new double[3, 4];
        Pix4dPoint3 origin = rays[0].Center;
        foreach (var (center, direction) in rays)
        {
            Pix4dPoint3 difference = center - origin;
            Pix4dPoint3 right = difference - direction * direction.Dot(difference);
            double[] values = [direction.X, direction.Y, direction.Z];
            double[] targets = [right.X, right.Y, right.Z];
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++)
                    equations[i, j] += (i == j ? 1 : 0) - values[i] * values[j];
                equations[i, 3] += targets[i];
            }
        }
        Pix4dPoint3 local = origin + Solve3By3(equations);
        var centered = new Pix4dPoint3(local.X / horizontalScale, local.Y / horizontalScale, local.Z / verticalScale);
        Pix4dPoint3 output = centered + outputOffset;
        if (!output.Finite)
            throw new InvalidDataException("The marked rays do not produce a finite coordinate.");

        double maximumMiss = 0, maximumReprojection = 0;
        for (int i = 0; i < marks.Count; i++)
        {
            var ray = rays[i];
            var delta = local - ray.Center;
            double distance = delta.Dot(ray.Direction);
            if (!(distance > 0))
                throw new InvalidDataException("The marked rays meet behind a camera. Check the feature in every marked photo.");
            maximumMiss = Math.Max(maximumMiss, (delta - ray.Direction * distance).Length);
            var mark = marks[i];
            var projected = getCamera(mark.ImageName).Project(centered) ??
                throw new InvalidDataException($"The fitted point falls outside marked photo '{mark.ImageName}'. Review the marks.");
            double dx = projected.X - mark.Pixel.X, dy = projected.Y - mark.Pixel.Y;
            maximumReprojection = Math.Max(maximumReprojection, Math.Sqrt(dx * dx + dy * dy));
        }
        if (maximumReprojection > MaximumReprojectionPixels)
            throw new InvalidDataException(FormattableString.Invariant(
                $"The worst mark disagrees by {maximumReprojection:F1} pixels. Re-pick the same feature in the marked photos."));
        return new(output, maximumReprojection, largestAngle, maximumMiss, Array.AsReadOnly(marks.ToArray()), calibrationSha256);

        Pix4dPoint3 Scale(Pix4dPoint3 point) => new(point.X * horizontalScale, point.Y * horizontalScale, point.Z * verticalScale);
    }

    private static Pix4dPoint3 Solve3By3(double[,] matrix)
    {
        for (int column = 0; column < 3; column++)
        {
            int pivot = column;
            for (int row = column + 1; row < 3; row++)
                if (Math.Abs(matrix[row, column]) > Math.Abs(matrix[pivot, column]))
                    pivot = row;
            double scale = matrix[pivot, column];
            if (!double.IsFinite(scale) || Math.Abs(scale) < 1e-12)
                throw new InvalidDataException("The marked photo rays do not provide a unique three-dimensional intersection.");
            for (int index = column; index < 4; index++)
                (matrix[column, index], matrix[pivot, index]) = (matrix[pivot, index], matrix[column, index]);
            for (int index = column; index < 4; index++)
                matrix[column, index] /= scale;
            for (int row = 0; row < 3; row++)
            {
                if (row == column)
                    continue;
                double multiplier = matrix[row, column];
                for (int index = column; index < 4; index++)
                    matrix[row, index] -= multiplier * matrix[column, index];
            }
        }
        return new(matrix[0, 3], matrix[1, 3], matrix[2, 3]);
    }
}
